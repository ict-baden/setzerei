// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core.Library;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Variables;

/// <summary>Wofür eine Ersetzungstabelle gilt.</summary>
public enum ReplacementPurpose
{
    /// <summary>Eingangswerte der Automatik, z. B. Druckernamen fremder Programme.</summary>
    Values,

    /// <summary>Angaben der Datenverbindungen unmittelbar vor dem Verbinden; Such- und Ersatztext sind geheim.</summary>
    Connections,
}

/// <summary>Was ein Eintrag treffen muss.</summary>
public enum ReplacementMatch
{
    /// <summary>Den ganzen Wert; der erste passende Eintrag gilt.</summary>
    Whole,

    /// <summary>Jedes Vorkommen im Wert; alle Einträge nacheinander.</summary>
    Part,
}

/// <summary>Ein Eintrag. Bei Verbindungsangaben fehlen beide Texte in jeder Antwort.</summary>
public sealed record ReplacementEntry
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Bezeichnung.</summary>
    public string? Label { get; init; }

    /// <summary>Suchtext.</summary>
    public string? Search { get; init; }

    /// <summary>Ersatztext.</summary>
    public string? Replacement { get; init; }
}

/// <summary>Eintrag beim Speichern. Fehlen bei einem vorhandenen geheimen Eintrag die Texte, bleiben sie.</summary>
public sealed record ReplacementEntryInput
{
    /// <summary>Kennung eines vorhandenen Eintrags; fehlt sie, ist es ein neuer.</summary>
    public string? Id { get; init; }

    /// <summary>Bezeichnung.</summary>
    public string? Label { get; init; }

    /// <summary>Suchtext.</summary>
    public string? Search { get; init; }

    /// <summary>Ersatztext.</summary>
    public string? Replacement { get; init; }
}

/// <summary>Ersetzungstabelle.</summary>
public sealed record ReplacementItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Beschreibung.</summary>
    public string? Description { get; init; }

    /// <summary>Zweck; nach dem Anlegen fest.</summary>
    public required ReplacementPurpose Purpose { get; init; }

    /// <summary>Ganzer Wert oder Teil.</summary>
    public required ReplacementMatch Match { get; init; }

    /// <summary>Groß- und Kleinschreibung ist egal.</summary>
    public required bool IgnoreCase { get; init; }

    /// <summary>Eingeschaltet.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Anzahl der Einträge.</summary>
    public required int EntryCount { get; init; }

    /// <summary>Einträge in ihrer Reihenfolge; nur in der Einzelansicht und nur mit dem Recht für Ersetzungen.</summary>
    public IReadOnlyList<ReplacementEntry>? Entries { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Zuletzt geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Zuletzt geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Angaben beim Anlegen und Ändern einer Ersetzungstabelle.</summary>
public sealed record ReplacementInput
{
    /// <summary>Name.</summary>
    public Optional<string?> Name { get; init; }

    /// <summary>Beschreibung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Zweck; nur beim Anlegen.</summary>
    public Optional<ReplacementPurpose> Purpose { get; init; }

    /// <summary>Ganzer Wert oder Teil.</summary>
    public Optional<ReplacementMatch> Match { get; init; }

    /// <summary>Groß- und Kleinschreibung ist egal.</summary>
    public Optional<bool> IgnoreCase { get; init; }

    /// <summary>Eingeschaltet.</summary>
    public Optional<bool> Enabled { get; init; }

    /// <summary>Alle Einträge in ihrer Reihenfolge; ersetzt die bisherigen.</summary>
    public Optional<IReadOnlyList<ReplacementEntryInput>> Entries { get; init; }

    /// <summary>Fassung, auf der die Änderung beruht.</summary>
    public int? Version { get; init; }
}

/// <summary>Ergebnis eines Versuchs.</summary>
public sealed record ReplacementTest(string Input, string Output, bool Changed);

/// <summary>Ersetzungen: Pflege und Anwendung.</summary>
internal sealed class ReplacementService(Db db, ISecretProtector secrets, IAuditLog audit, IEventHub events, Clock clock, IServiceProvider services) : IReplacements
{
    private const string Purpose = "variables.replacement";
    private const int MaxEntries = 2000;
    private const int MaxText = 1000;

    private static readonly ListDefinition Tables = new ListDefinition(
            "t.*, (SELECT COUNT(*) FROM variables_replacement_entries e WHERE e.replacement_id = t.id) AS entry_count", "variables_replacements t", "t.id")
        .Text("name", "t.name", "t.name_key").Token("purpose", "t.purpose", sortable: true).Flag("enabled", "t.enabled").Time("updatedAt", "t.updated_at")
        .Search("t.name", "COALESCE(t.description, '')").DefaultSort("name");

    public async Task<string> ApplyAsync(string table, string value, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        var (row, entries) = await db.ReadAsync(async r =>
        {
            var found = await r.FirstAsync<Row>("SELECT * FROM variables_replacements WHERE (id = @table OR name_key = @key) AND enabled = 1 AND purpose = 'values'", new { table, key = NameKey.Of(table) })
                ?? throw VariablesErrors.ReplacementsUnknown.With(("name", table));
            return (found, await EntriesAsync(r, found.Id));
        }, ct);
        return Apply(row, Texts(row, entries), value);
    }

    /// <summary>Alle eingeschalteten Ersetzungen für Verbindungsangaben, nach Tabellenname und Reihenfolge.</summary>
    internal async Task<ConnectionReplacements> ForConnectionsAsync(DbSession session)
    {
        var rows = await session.QueryAsync<Row>("SELECT * FROM variables_replacements WHERE enabled = 1 AND purpose = 'connections' ORDER BY name_key");
        var tables = new List<(Row, IReadOnlyList<(string, string)>)>();
        foreach (var row in rows) tables.Add((row, Texts(row, await EntriesAsync(session, row.Id))));
        return new ConnectionReplacements(text => tables.Aggregate(text, (current, t) => Apply(t.Item1, t.Item2, current)), [.. tables.SelectMany(t => t.Item2).Select(e => e.Item2).Where(t => t.Length > 0).Distinct()]);
    }

    public async Task<Page<ReplacementItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesView);
        return (await db.ReadAsync(r => Tables.PageAsync<Row>(r, query), ct)).Select(r => Item(r, null));
    }

    public async Task<ReplacementItem> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesView);
        return await db.ReadAsync(r => DetailAsync(r, id, access), ct);
    }

    /// <summary>Automatiken, die eine der Tabellen benutzen.</summary>
    public async Task<UsageInfo> UsageAsync(IAccess access, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesView);
        var known = await db.ReadAsync(r => r.QueryAsync<NamedRef>("SELECT id, name FROM variables_replacements WHERE id {IN ids}", new { ids = JsonList.Of(ids) }), ct);
        return await services.GetRequiredService<UsageService>().OfAsync(access, [.. known.Select(t => new UsageSubject(UsageKind.Replacement, t.Id, t.Name))], null, [], ct);
    }

    public async Task<ReplacementItem> CreateAsync(IAccess access, ReplacementInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesReplacements);
        var purpose = input.Purpose.Or(ReplacementPurpose.Values);
        var row = Apply(new Row
        {
            Id = Ids.New(), Purpose = EnumText.Of(purpose), MatchMode = EnumText.Of(purpose == ReplacementPurpose.Values ? ReplacementMatch.Whole : ReplacementMatch.Part), IgnoreCase = purpose == ReplacementPurpose.Values, Enabled = true,
        }, input);
        var entries = Entries(row, [], input.Entries.Value ?? []);
        return await db.WriteAsync(async tx =>
        {
            await RequireFreeNameAsync(tx, row);
            var now = clock.UnixMs;
            var by = access.Actor.ToRef().ToColumn();
            await tx.ExecuteAsync(
                """
                INSERT INTO variables_replacements (id, name, name_key, description, purpose, match_mode, ignore_case, enabled, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @nameKey, @Description, @Purpose, @MatchMode, @IgnoreCase, @Enabled, @now, @by, @now, @by, 1)
                """, new { row.Id, row.Name, nameKey = NameKey.Of(row.Name), row.Description, row.Purpose, row.MatchMode, row.IgnoreCase, row.Enabled, now, by });
            await StoreEntriesAsync(tx, row, entries);
            await RecordAsync(tx, access, "replacements.created", row, Difference(new Row { Purpose = row.Purpose }, [], row, entries).Add("purpose", null, row.Purpose), "created");
            return await DetailAsync(tx, row.Id, access);
        }, ct);
    }

    public async Task<ReplacementItem> UpdateAsync(IAccess access, string id, ReplacementInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesReplacements);
        return await db.WriteAsync(async tx =>
        {
            var old = await LoadAsync(tx, id, version);
            if (input.Purpose.HasValue && EnumText.Of(input.Purpose.Value) != old.Purpose) throw new Validation().Add("purpose", "variables.purposeFixed").ToException();
            var row = Apply(old, input);
            if (NameKey.Of(row.Name) != NameKey.Of(old.Name)) await RequireFreeNameAsync(tx, row);
            var before = await EntriesAsync(tx, id);
            var after = input.Entries.HasValue ? Entries(row, before, input.Entries.Value ?? []) : before;
            var changes = Difference(old, before, row, after);
            if (!changes.Any) return await DetailAsync(tx, id, access);
            await tx.ExecuteOneAsync(
                """
                UPDATE variables_replacements SET name = @Name, name_key = @nameKey, description = @Description, match_mode = @MatchMode, ignore_case = @IgnoreCase, enabled = @Enabled,
                    updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id AND version = @Version
                """, new { row.Id, row.Name, nameKey = NameKey.Of(row.Name), row.Description, row.MatchMode, row.IgnoreCase, row.Enabled, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), old.Version });
            if (input.Entries.HasValue) await StoreEntriesAsync(tx, row, after);
            await RecordAsync(tx, access, "replacements.updated", row, changes, "updated");
            return await DetailAsync(tx, id, access);
        }, ct);
    }

    public Task DeleteAsync(IAccess access, string id, int? version, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesReplacements);
        return db.WriteAsync(async tx =>
        {
            var row = await LoadAsync(tx, id, version);
            await tx.ExecuteOneAsync("DELETE FROM variables_replacements WHERE id = @id", new { id });
            await RecordAsync(tx, access, "replacements.deleted", row, new AuditChanges(), "deleted");
        }, ct);
    }

    public Task<BulkResult> BulkAsync(IAccess access, string action, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesReplacements);
        return action == "delete" ? BulkResult.RunAsync(ids, id => DeleteAsync(access, id, null, ct)) : throw BulkInput.UnknownAction();
    }

    /// <summary>Probiert eine Tabelle an einem Wert aus, auch eine ausgeschaltete.</summary>
    public async Task<ReplacementTest> TestAsync(IAccess access, string id, string? value, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesReplacements);
        var text = value ?? "";
        if (text.Length > 4000) throw new Validation().Add("value", "common.tooLong", ("max", 4000)).ToException();
        var (row, entries) = await db.ReadAsync(async r => (await LoadAsync(r, id, null), await EntriesAsync(r, id)), ct);
        if (row.IsSecret) throw VariablesErrors.ReplacementsSecret.Error();
        var output = Apply(row, Texts(row, entries), text);
        return new ReplacementTest(text, output, output != text);
    }

    private static string Apply(Row row, IReadOnlyList<(string Search, string Replacement)> entries, string value)
    {
        var comparison = row.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (row.MatchMode == EnumText.Of(ReplacementMatch.Whole))
        {
            foreach (var (search, replacement) in entries)
            {
                if (string.Equals(search, value, comparison)) return replacement;
            }
            return value;
        }
        return entries.Aggregate(value, (current, entry) => current.Replace(entry.Search, entry.Replacement, comparison));
    }

    private static Row Apply(Row old, ReplacementInput input)
    {
        var validation = new Validation();
        var row = old with
        {
            Name = input.Name.HasValue || old.Name.Length == 0 ? validation.Required("name", input.Name.Value, 100) : old.Name,
            Description = input.Description.HasValue ? validation.Text("description", input.Description.Value, 1000, multiline: true) : old.Description,
            MatchMode = input.Match.HasValue ? EnumText.Of(input.Match.Value) : old.MatchMode,
            IgnoreCase = input.IgnoreCase.Or(old.IgnoreCase),
            Enabled = input.Enabled.Or(old.Enabled),
        };
        validation.ThrowIfInvalid();
        return row;
    }

    private List<EntryRow> Entries(Row row, IReadOnlyList<EntryRow> old, IReadOnlyList<ReplacementEntryInput> input)
    {
        var validation = new Validation();
        if (input.Count > MaxEntries) validation.Add("entries", "common.tooMany", ("max", MaxEntries));
        validation.ThrowIfInvalid();
        var known = old.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var searches = new HashSet<string>(row.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var entries = new List<EntryRow>();
        for (var i = 0; i < input.Count; i++)
        {
            var item = input[i];
            var field = $"entries[{i}]";
            EntryRow? before = null;
            if (item.Id is not null && (!known.TryGetValue(item.Id, out before) || !used.Add(item.Id)))
            {
                validation.Add($"{field}.id", "common.unknownReference");
                continue;
            }
            var label = validation.Text($"{field}.label", item.Label, 200);
            if (row.IsSecret && label is null) validation.Add($"{field}.label", "common.required");
            var kept = row.IsSecret && before is not null ? Open(before) : null;
            var search = item.Search ?? kept?.Search;
            var replacement = item.Replacement ?? kept?.Replacement ?? "";
            if (string.IsNullOrEmpty(search)) validation.Add($"{field}.search", "common.required");
            else if (search.Length > MaxText) validation.Add($"{field}.search", "common.tooLong", ("max", MaxText));
            else if (!searches.Add(search)) validation.Add($"{field}.search", "variables.duplicateSearch");
            if (replacement.Length > MaxText) validation.Add($"{field}.replacement", "common.tooLong", ("max", MaxText));
            if (!validation.Ok) continue;
            var entry = new EntryRow { Id = before?.Id ?? Ids.New(), Position = i, Label = label };
            // Unveränderte Geheimnisse behalten ihren Schlüsseltext, damit der Verlauf keine Änderung meldet, wo keine war.
            if (row.IsSecret) entry.Secret = kept is not null && kept.Search == search && kept.Replacement == replacement ? before!.Secret : secrets.Protect(Purpose, SetzereiJson.Write(new SecretTexts(search!, replacement)));
            else (entry.SearchText, entry.NewText) = (search, replacement);
            entries.Add(entry);
        }
        validation.ThrowIfInvalid();
        return entries;
    }

    private static AuditChanges Difference(Row old, IReadOnlyList<EntryRow> before, Row current, IReadOnlyList<EntryRow> after)
    {
        var changes = new AuditChanges().Add("name", old.Name, current.Name).Add("description", old.Description, current.Description).Add("match", old.MatchMode, current.MatchMode)
            .Add("ignoreCase", old.IgnoreCase, current.IgnoreCase).Add("enabled", old.Enabled, current.Enabled);
        if (!current.IsSecret) return changes.Add("entries", before.Select(Text).ToList(), after.Select(Text).ToList());
        return changes.Add("entries", before.Select(e => e.Label).ToList(), after.Select(e => e.Label).ToList())
            .Secret("replacements", !before.Select(e => e.Secret).SequenceEqual(after.Select(e => e.Secret)));

        static string Text(EntryRow entry) => $"{entry.SearchText} → {entry.NewText}";
    }

    private static async Task StoreEntriesAsync(DbTx tx, Row row, IReadOnlyList<EntryRow> entries)
    {
        await tx.ExecuteAsync("DELETE FROM variables_replacement_entries WHERE replacement_id = @Id", new { row.Id });
        foreach (var entry in entries)
        {
            await tx.ExecuteAsync(
                "INSERT INTO variables_replacement_entries (id, replacement_id, position, label, search_text, new_text, secret) VALUES (@Id, @table, @Position, @Label, @SearchText, @NewText, @Secret)",
                new { entry.Id, table = row.Id, entry.Position, entry.Label, entry.SearchText, entry.NewText, entry.Secret });
        }
    }

    private SecretTexts Open(EntryRow entry) => SetzereiJson.Read<SecretTexts>(secrets.Unprotect(Purpose, entry.Secret!))!;

    private IReadOnlyList<(string Search, string Replacement)> Texts(Row row, IReadOnlyList<EntryRow> entries) =>
    [
        .. entries.Select(e =>
        {
            if (!row.IsSecret) return (e.SearchText ?? "", e.NewText ?? "");
            var texts = Open(e);
            return (texts.Search, texts.Replacement);
        }),
    ];

    private static Task<IReadOnlyList<EntryRow>> EntriesAsync(DbSession session, string id) =>
        session.QueryAsync<EntryRow>("SELECT * FROM variables_replacement_entries WHERE replacement_id = @id ORDER BY position, id", new { id });

    private static async Task<Row> LoadAsync(DbSession session, string id, int? version)
    {
        var row = await session.FirstAsync<Row>("SELECT * FROM variables_replacements WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || row.Version == version ? row : throw CommonErrors.Changed.With(("version", row.Version));
    }

    private static async Task RequireFreeNameAsync(DbTx tx, Row row)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM variables_replacements WHERE name_key = @key AND id <> @Id", new { key = NameKey.Of(row.Name), row.Id }) > 0) throw CommonErrors.NameTaken.ForField("name");
    }

    private async Task RecordAsync(DbTx tx, IAccess access, string action, Row row, AuditChanges changes, string change)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("variables", action) { Target = new AuditTarget("replacements", row.Id, row.Name), Changes = changes.Items });
        events.PublishAfter(tx, VariablesTopics.Replacements, new { id = row.Id, change });
    }

    private static async Task<ReplacementItem> DetailAsync(DbSession session, string id, IAccess access)
    {
        var row = await LoadAsync(session, id, null);
        var entries = await EntriesAsync(session, id);
        return Item(row with { EntryCount = entries.Count }, access.Has(Permissions.VariablesReplacements) ? entries : null);
    }

    private static ReplacementItem Item(Row row, IReadOnlyList<EntryRow>? entries) => new()
    {
        Id = row.Id, Name = row.Name, Description = row.Description, Purpose = EnumText.Parse<ReplacementPurpose>(row.Purpose), Match = EnumText.Parse<ReplacementMatch>(row.MatchMode), IgnoreCase = row.IgnoreCase,
        Enabled = row.Enabled, EntryCount = row.EntryCount, Entries = entries is null ? null : [.. entries.Select(e => new ReplacementEntry { Id = e.Id, Label = e.Label, Search = e.SearchText, Replacement = e.NewText })],
        CreatedAt = row.CreatedAt, CreatedBy = PrincipalRef.FromColumn(row.CreatedBy), UpdatedAt = row.UpdatedAt, UpdatedBy = PrincipalRef.FromColumn(row.UpdatedBy), Version = row.Version,
    };

    private sealed record SecretTexts(string Search, string Replacement);

    private sealed record Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string Purpose { get; set; } = "";
        public string MatchMode { get; set; } = "";
        public bool IgnoreCase { get; set; }
        public bool Enabled { get; set; }
        public int EntryCount { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public string CreatedBy { get; set; } = "";
        public DateTimeOffset UpdatedAt { get; set; }
        public string UpdatedBy { get; set; } = "";
        public int Version { get; set; }

        public bool IsSecret => Purpose == "connections";
    }

    private sealed class EntryRow
    {
        public string Id { get; set; } = "";
        public int Position { get; set; }
        public string? Label { get; set; }
        public string? SearchText { get; set; }
        public string? NewText { get; set; }
        public string? Secret { get; set; }
    }
}

/// <summary>Ersetzungen für Verbindungsangaben samt der Ersatztexte, die in keiner Meldung stehen dürfen.</summary>
internal sealed class ConnectionReplacements(Func<string, string> apply, IReadOnlyList<string> secretTexts)
{
    /// <summary>Wendet alle Ersetzungen an; <c>null</c> bleibt <c>null</c>.</summary>
    public string? Apply(string? text) => text is null ? null : apply(text);

    /// <summary>Entfernt Ersatztexte aus einer Meldung des Treibers.</summary>
    public string Mask(string message) => secretTexts.Where(t => t.Length >= 3).OrderByDescending(t => t.Length).Aggregate(message, (current, text) => current.Replace(text, "•••", StringComparison.OrdinalIgnoreCase));
}
