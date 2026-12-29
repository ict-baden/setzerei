// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Core.WebApps;

/// <summary>Zeile einer Berechtigungsliste.</summary>
public sealed record WebAppMemberLine(string App, WebAppMemberKind Kind, string Member, IReadOnlyList<string> Printers);

/// <summary>Einzulesende Liste von Berechtigungen.</summary>
public sealed record WebAppMemberImport
{
    /// <summary>Inhalt der CSV-Datei.</summary>
    public string? Text { get; init; }

    /// <summary>Auch wenn viele Personen auf einmal Zugang bekommen.</summary>
    public bool Confirmed { get; init; }
}

/// <summary>Was mit einer Zeile geschieht.</summary>
public enum WebAppMemberAction
{
    /// <summary>Bekommt Zugang.</summary>
    Add,

    /// <summary>Hat Zugang; die Drucker ändern sich.</summary>
    Update,

    /// <summary>Schon so eingetragen.</summary>
    Same,

    /// <summary>Wird übergangen.</summary>
    Error,
}

/// <summary>Geprüfte Zeile.</summary>
public sealed record WebAppMemberRow(int Line, WebAppMemberAction Action, IReadOnlyDictionary<string, string> Values, IReadOnlyDictionary<string, IReadOnlyList<FieldError>> Errors);

/// <summary>Geprüfte Liste.</summary>
public sealed record WebAppMemberPreview(IReadOnlyList<WebAppMemberRow> Rows);

/// <summary>
/// Berechtigungen als Tabelle: zum Prüfen, Weitergeben und Einlesen. Das Einlesen fügt hinzu und ändert, nimmt aber niemandem etwas weg: Eine
/// halbe Liste soll nicht die andere Hälfte aussperren.
/// </summary>
internal sealed class WebAppMemberLists(Db db, WebAppService apps, WebAppChecks checks, ITexts texts, IPrinterDirectory? directory = null)
{
    private const int MaxRows = 5000;

    /// <summary>Spalten in der Reihenfolge der Ausfuhr.</summary>
    public static IReadOnlyList<string> Columns { get; } = ["app", "kind", "member", "printers"];

    public async Task<IReadOnlyList<WebAppMemberLine>> ExportAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsView);
        return await db.ReadAsync(async r =>
        {
            var all = (await r.QueryAsync<AppRow>("SELECT a.* FROM webapps_apps a ORDER BY a.name_key, a.id")).ToDictionary(a => a.Id);
            var members = await r.QueryAsync<MemberRow>("SELECT * FROM webapps_members ORDER BY position, member_id");
            var names = await NamesAsync(r);
            var printers = directory is null ? new Dictionary<string, PrinterInfo>() : await directory.GetAsync(r, [.. members.SelectMany(m => m.Printers).Distinct()]);
            return (IReadOnlyList<WebAppMemberLine>)
            [
                .. all.Values.SelectMany(a => MemberRow.Ranked(members.Where(m => m.AppId == a.Id)).Where(m => names.ById.ContainsKey((m.MemberKind, m.MemberId)))
                    .Select(m => new WebAppMemberLine(a.Name, m.MemberKind, names.ById[(m.MemberKind, m.MemberId)],
                        [.. m.Printers.Select(printers.GetValueOrDefault).OfType<PrinterInfo>().Where(p => access.HasPrinterGroup(p.GroupId, PrinterRight.See)).Select(p => p.Name)]))),
            ];
        }, ct);
    }

    public async Task<WebAppMemberPreview> PreviewAsync(IAccess access, WebAppMemberImport input, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsManage);
        return new WebAppMemberPreview([.. (await CheckAsync(access, input, ct)).Select(r => new WebAppMemberRow(r.Line, r.Action, r.Values, r.Errors.Fields))]);
    }

    /// <summary>Übernimmt alle fehlerfreien Zeilen auf einmal; scheitert eine Anwendung, bleibt alles beim Alten.</summary>
    public async Task<WebAppMemberPreview> RunAsync(IAccess access, WebAppMemberImport input, CancellationToken ct = default)
    {
        access.Require(Permissions.WebAppsManage);
        var rows = await CheckAsync(access, input, ct);
        await db.WriteAsync(async tx =>
        {
            foreach (var group in rows.Where(r => r.Action is WebAppMemberAction.Add or WebAppMemberAction.Update).GroupBy(r => r.AppId!))
            {
                var app = await AppRow.LoadAsync(tx, group.Key);
                var members = (await WebAppService.MembersAsync(tx, app.Id)).Select(WebAppService.Member).ToList();
                foreach (var row in group)
                {
                    var at = members.FindIndex(m => m.Kind == row.Kind && m.Id == row.MemberId);
                    if (at < 0) members.Add(new WebAppMember { Kind = row.Kind, Id = row.MemberId!, PrinterIds = row.PrinterIds ?? [] });
                    else members[at] = members[at] with { PrinterIds = row.PrinterIds ?? members[at].PrinterIds };
                }
                await apps.ReplaceAsync(tx, access, app, members, input.Confirmed, notify: false);
            }
        }, ct);
        return new WebAppMemberPreview([.. rows.Select(r => new WebAppMemberRow(r.Line, r.Action, r.Values, r.Errors.Fields))]);
    }

    private sealed record Checked(int Line, IReadOnlyDictionary<string, string> Values, Validation Errors)
    {
        public string? AppId { get; init; }
        public WebAppMemberKind Kind { get; init; }
        public string? MemberId { get; init; }

        /// <summary><c>null</c>, wenn die Datei nichts über Drucker sagt.</summary>
        public IReadOnlyList<string>? PrinterIds { get; init; }
        public WebAppMemberAction Action { get; init; }
    }

    private async Task<IReadOnlyList<Checked>> CheckAsync(IAccess access, WebAppMemberImport input, CancellationToken ct)
    {
        var (columns, lines) = Read(input);
        var printers = directory is null ? [] : await directory.ListAsync(access, PrinterRight.See, ct);
        var (all, members, names) = await db.ReadAsync(async r => (
            (await r.QueryAsync<AppRow>("SELECT a.* FROM webapps_apps a")).ToDictionary(a => NameKey.Of(a.Name), StringComparer.Ordinal), await r.QueryAsync<MemberRow>("SELECT * FROM webapps_members"), await NamesAsync(r)), ct);
        var seen = new Dictionary<(string, WebAppMemberKind, string), int>();
        var result = new List<Checked>();
        foreach (var (line, values) in lines)
        {
            var v = new Validation();
            var app = all.GetValueOrDefault(NameKey.Of(v.Required("app", values.GetValueOrDefault("app"))));
            if (app is null && v.Ok) v.Add("app", "webapps.importAppUnknown");
            var kind = KindOf(values.GetValueOrDefault("kind"));
            if (kind is null) v.Add("kind", string.IsNullOrEmpty(values.GetValueOrDefault("kind")) ? "common.required" : "common.unknownValue");
            var name = v.Required("member", values.GetValueOrDefault("member"));
            string? memberId = null;
            if (kind is { } k && name.Length > 0 && !names.ByName.TryGetValue((k, NameKey.Of(name)), out memberId)) v.Add("member", "webapps.importMemberUnknown");
            IReadOnlyList<string>? printerIds = null;
            if (columns.Contains("printers"))
            {
                var wanted = values.GetValueOrDefault("printers", "").Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                var found = wanted.Select(w => (Name: w, printers.FirstOrDefault(p => NameKey.Of(p.Name) == NameKey.Of(w))?.Id)).ToList();
                foreach (var missing in found.Where(f => f.Id is null)) v.Add("printers", "webapps.importPrinterUnknown", ("name", missing.Name));
                printerIds = WebAppRules.Ids(found.Select(f => f.Id).OfType<string>());
            }
            var old = app is null || memberId is null ? null : members.FirstOrDefault(m => m.AppId == app.Id && m.MemberKind == kind && m.MemberId == memberId);
            if (app is not null && memberId is not null && !seen.TryAdd((app.Id, kind!.Value, memberId), line)) v.Add("member", "webapps.importDuplicate", ("line", seen[(app.Id, kind.Value, memberId)]));
            if (v.Ok && printerIds is { Count: > 0 })
            {
                try
                {
                    await checks.RequirePrintersAsync(access, printerIds.Except(old?.Printers ?? []), "printers", ct);
                }
                catch (ApiException ex)
                {
                    v.Add("printers", ex.Key, [.. ex.Args.Select(a => (a.Key, a.Value))]);
                }
            }
            result.Add(new Checked(line, values, v)
            {
                AppId = app?.Id, Kind = kind ?? default, MemberId = memberId, PrinterIds = printerIds,
                Action = !v.Ok ? WebAppMemberAction.Error : old is null ? WebAppMemberAction.Add : printerIds is null || printerIds.SequenceEqual(old.Printers) ? WebAppMemberAction.Same : WebAppMemberAction.Update,
            });
        }
        return result;
    }

    private (IReadOnlySet<string> Columns, IReadOnlyList<(int Line, IReadOnlyDictionary<string, string> Values)> Rows) Read(WebAppMemberImport input)
    {
        if (string.IsNullOrWhiteSpace(input.Text)) throw new Validation().Add("text", "common.required").ToException();
        IReadOnlyList<CsvRow> rows;
        try
        {
            rows = Csv.Parse(input.Text);
        }
        catch (FormatException)
        {
            throw WebAppsErrors.FileInvalid.ForField("text", "webapps.importQuotes");
        }
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var column in Columns)
        {
            names.TryAdd(NameKey.Of(column), column);
            foreach (var language in ProductInfo.Languages) names.TryAdd(NameKey.Of(texts.Get(language, $"webapps.column.{column}")), column);
        }
        var columns = rows.Count == 0 ? [] : rows[0].Values.Select(h => names.GetValueOrDefault(NameKey.Of(h))).ToList();
        if (!columns.Contains("app") || !columns.Contains("kind") || !columns.Contains("member")) throw WebAppsErrors.FileInvalid.ForField("text", "webapps.importColumns");
        if (rows.Count - 1 > MaxRows) throw WebAppsErrors.FileInvalid.ForField("text", "common.tooMany", ("max", MaxRows));
        return (columns.OfType<string>().ToHashSet(StringComparer.Ordinal),
            [.. rows.Skip(1).Select(r => (r.Number, (IReadOnlyDictionary<string, string>)columns.Zip(r.Values).Where(c => c.First is not null).DistinctBy(c => c.First).ToDictionary(c => c.First!, c => c.Second.Trim(), StringComparer.Ordinal)))]);
    }

    private WebAppMemberKind? KindOf(string? text)
    {
        var key = NameKey.Of(text);
        return Enum.GetValues<WebAppMemberKind>().Cast<WebAppMemberKind?>().FirstOrDefault(k => key == EnumText.Of(k!.Value) || ProductInfo.Languages.Any(l => key == NameKey.Of(texts.Get(l, $"webapps.member.{EnumText.Of(k.Value)}"))));
    }

    /// <summary>Personen stehen mit ihrem Anmeldenamen in der Liste: Anzeigenamen gibt es doppelt.</summary>
    private static async Task<(IReadOnlyDictionary<(WebAppMemberKind, string), string> ById, IReadOnlyDictionary<(WebAppMemberKind, string), string> ByName)> NamesAsync(DbSession session)
    {
        var rows = await session.QueryAsync<NameRow>(
            "SELECT 'user' AS kind, id, user_name AS name FROM security_users UNION ALL SELECT 'group', id, name FROM security_groups UNION ALL SELECT 'role', id, name FROM security_roles");
        var list = rows.Select(r => (Kind: EnumText.Parse<WebAppMemberKind>(r.Kind), r.Id, r.Name)).ToList();
        return (list.ToDictionary(r => (r.Kind, r.Id), r => r.Name), list.DistinctBy(r => (r.Kind, NameKey.Of(r.Name))).ToDictionary(r => (r.Kind, NameKey.Of(r.Name)), r => r.Id));
    }

    private sealed class NameRow
    {
        public string Kind { get; set; } = "";
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }
}
