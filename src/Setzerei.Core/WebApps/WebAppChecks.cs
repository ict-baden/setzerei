// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;

namespace Setzerei.Core.WebApps;

/// <summary>Eingabefeld, das in den Vorlagen einer Anwendung vorkommt.</summary>
/// <param name="Name">Name der Variablen.</param>
/// <param name="Label">Beschriftung in der Vorlage.</param>
/// <param name="Type">Art wie in <c>GET /print/form</c>.</param>
/// <param name="Required">Pflicht in mindestens einer Vorlage.</param>
/// <param name="Default">Vorgabe der Vorlage.</param>
/// <param name="Choices">Auswahl der Vorlage.</param>
/// <param name="Templates">Zahl der Vorlagen mit diesem Feld.</param>
public sealed record WebAppVariable(string Name, string Label, string Type, bool Required, string Default, IReadOnlyList<string> Choices, int Templates)
{
    /// <summary>Nur Werte aus <see cref="Choices"/> sind erlaubt.</summary>
    public bool ChoicesOnly { get; init; }

    /// <summary>Höchstens so viele Zeichen.</summary>
    public int? MaxLength { get; init; }

    /// <summary>Gelesene Vorlagen ohne dieses Feld, höchstens zehn.</summary>
    public IReadOnlyList<string> MissingIn { get; init; } = [];

    /// <summary>Fügt das gleichnamige Feld einer weiteren Vorlage hinzu; übrig bleibt, was alle annehmen.</summary>
    internal WebAppVariable With(PrintField field) => this with
    {
        Templates = Templates + 1, Required = Required || field.Required, ChoicesOnly = ChoicesOnly || field.ChoicesOnly,
        Choices = (ChoicesOnly, field.ChoicesOnly) switch { (true, true) => [.. Choices.Intersect(field.Choices, StringComparer.Ordinal)], (false, true) => field.Choices, _ => Choices },
        MaxLength = MaxLength is null || field.MaxLength is null ? MaxLength ?? field.MaxLength : Math.Min(MaxLength.Value, field.MaxLength.Value),
    };

    /// <summary>Die Vorlage nimmt diesen Wert an, soweit sich das ohne Druck sagen lässt.</summary>
    internal bool Accepts(string value) => value.Length == 0 || ((!ChoicesOnly || Choices.Contains(value, StringComparer.Ordinal)) && value.Length <= (MaxLength ?? int.MaxValue));
}

/// <summary>Felder aller Vorlagen einer Anwendung.</summary>
/// <param name="Items">Felder in der Reihenfolge ihres ersten Auftretens.</param>
/// <param name="Templates">Zahl der gelesenen Vorlagen.</param>
/// <param name="Unreadable">Vorlagen, die sich nicht drucken lassen.</param>
/// <param name="More">Es gibt mehr Vorlagen, als gelesen wurden.</param>
public sealed record WebAppVariables(IReadOnlyList<WebAppVariable> Items, int Templates, IReadOnlyList<string> Unreadable, bool More)
{
    /// <summary>Namen der ersten gelesenen Vorlagen.</summary>
    internal IReadOnlyList<string> Names { get; init; } = [];
}

/// <summary>Spalten, die auf mehrfache Werte geprüft werden sollen.</summary>
internal sealed record WebAppDataSource
{
    /// <summary>Datenverbindung.</summary>
    public string? ConnectionId { get; init; }

    /// <summary>Tabelle oder Arbeitsblatt.</summary>
    public string? Table { get; init; }

    /// <summary>Spalte mit dem Wert oder Schlüssel.</summary>
    public string? Column { get; init; }

    /// <summary>Spalten, die einen Eintrag ausmachen.</summary>
    public IReadOnlyList<string>? Columns { get; init; }

    /// <summary>Spalten, nach denen gefiltert wird; Doppeltes zählt nur innerhalb gleicher Werte.</summary>
    public IReadOnlyList<string>? Within { get; init; }
}

/// <summary>Ergebnis der Prüfung.</summary>
/// <param name="Ambiguous">Beispiele für Werte, zu denen es mehrere verschiedene Zeilen gibt.</param>
/// <param name="More">Es wurde nicht alles gelesen.</param>
internal sealed record WebAppDataCheck(IReadOnlyList<string> Ambiguous, bool More);

/// <summary>Prüft Beschreibungen gegen Ablage, Drucker und Datenverbindungen.</summary>
internal sealed class WebAppChecks(Db db, LibraryService library, ILibrary files, PrintFormService forms, WebAppGate gate, IAccessFactory factory, IPrinterDirectory? directory = null, IDataConnections? connections = null)
{
    /// <summary>So viele Vorlagen werden höchstens gelesen, um ihre Felder zu zeigen.</summary>
    private const int MaxRead = 40;

    /// <summary>
    /// Der Handelnde darf alles selbst benutzen, was er neu freigibt. Was schon freigegeben war, bleibt unbeanstandet: Sonst könnte niemand eine
    /// Beschriftung ändern, der nicht auch jeden Drucker der Anwendung benutzen darf.
    /// </summary>
    /// <param name="access">Handelnder.</param>
    /// <param name="known">Schon freigegebene Stände, jeder für sich: Entwurf und veröffentlichter Stand. Vermischt ergäben sie mehr, als je erlaubt war.</param>
    /// <param name="after">Neuer Stand.</param>
    /// <param name="members">Eigene Werte der Berechtigten.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task RequireShareableAsync(IAccess access, IReadOnlyList<WebAppDefinition> known, WebAppDefinition after, IReadOnlyList<IReadOnlyList<WebAppMemberValue>> members, CancellationToken ct)
    {
        if (access.IsAdministrator) return;
        var folderRight = after.Drafts ? FolderRight.ReadDrafts : FolderRight.Print;
        var refused = new List<string>();
        // Eine Quelle ist nur mit dem Recht an Entwürfen bekannt, mit dem sie freigegeben war.
        IReadOnlyList<WebAppSource> sources = [.. after.Sources.Where(s => !known.Any(k => (k.Drafts || !after.Drafts) && k.Sources.Any(b => b.Kind == s.Kind && b.Id == s.Id && (b.Subfolders || !s.Subfolders))))];
        var single = await files.GetAsync([.. sources.Where(s => s.Kind == WebAppSourceKind.File).Select(s => s.Id)], ct);
        refused.AddRange(single.Values.Where(f => !Shares(f.FolderId)).Select(f => access.HasFolder(f.FolderId, FolderRight.See) ? f.Path : f.Id));
        foreach (var source in sources.Where(s => s.Kind == WebAppSourceKind.Folder))
        {
            var below = source.Subfolders ? await library.FoldersBelowAsync(source.Id, ct) : [source.Id];
            if (!below.All(Shares)) refused.Add((await library.FolderPathsAsync([source.Id], ct)).GetValueOrDefault(source.Id, source.Id));
        }
        if (refused.Count > 0) throw WebAppsErrors.CannotShare.ForField("draft.sources", null, ("names", refused));
        foreach (var groupId in after.Printers.GroupIds.Except(known.SelectMany(k => k.Printers.GroupIds))) if (!access.HasPrinterGroup(groupId, PrinterRight.Print)) refused.Add(groupId);
        if (refused.Count > 0) throw WebAppsErrors.CannotShare.ForField("draft.printers", null, ("names", refused));
        await RequirePrintersAsync(access, after.Printers.PrinterIds.Except(known.SelectMany(k => k.Printers.PrinterIds)), "draft.printers", ct);
        if (!access.Has(Permissions.VariablesConnections) && !DataScope.Within(known, after, DataScope.Locked(members))) throw WebAppsErrors.CannotWidenData.With(("permission", Permissions.VariablesConnections));

        bool Shares(string? folderId) => access.HasFolder(folderId, FolderRight.Print) && access.HasFolder(folderId, folderRight);
    }

    /// <summary>Eigene Werte der Berechtigten geben niemandem Daten frei, die an dieser Anwendung noch niemand sehen darf.</summary>
    public static void RequireValuesShareable(IAccess access, IReadOnlyList<WebAppDefinition> definitions, IReadOnlyList<IReadOnlyList<WebAppMemberValue>> before, IReadOnlyList<IReadOnlyList<WebAppMemberValue>> after)
    {
        if (!access.Has(Permissions.VariablesConnections) && !DataScope.Within(definitions, before, after)) throw WebAppsErrors.CannotWidenData.With(("permission", Permissions.VariablesConnections));
    }

    /// <summary>Der Handelnde darf auf diesen Druckern selbst drucken, im Verbund auf jedem Gerät.</summary>
    public async Task RequirePrintersAsync(IAccess access, IEnumerable<string> ids, string field, CancellationToken ct)
    {
        var wanted = ids.Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count == 0 || directory is null) return;
        var (printers, members) = await db.ReadAsync(async r =>
        {
            var found = await directory.GetAsync(r, wanted);
            return (found, await directory.GetAsync(r, [.. found.Values.SelectMany(p => p.MemberIds).Distinct()]));
        }, ct);
        var missing = wanted.Where(id => !printers.ContainsKey(id)).ToList();
        if (missing.Count > 0) throw new Validation().Add(field, "common.unknownReference", ("ids", missing)).ToException();
        var refused = printers.Values.Where(p => !access.HasPrinterGroup(p.GroupId, PrinterRight.Print) || p.MemberIds.Any(m => members.TryGetValue(m, out var device) && !access.HasPrinterGroup(device.GroupId, PrinterRight.Print)))
            .Select(p => access.HasPrinterGroup(p.GroupId, PrinterRight.See) ? p.Name : p.Id).ToList();
        if (refused.Count > 0) throw WebAppsErrors.CannotShare.ForField(field, null, ("names", refused));
    }

    /// <summary>Alle Quellen liegen da, wo der Handelnde etwas sehen darf; sonst 404.</summary>
    public async Task RequireVisibleAsync(IAccess access, WebAppDefinition definition, CancellationToken ct)
    {
        foreach (var source in definition.Sources.Where(s => s.Kind == WebAppSourceKind.Folder)) access.RequireFolder(source.Id, FolderRight.See);
        foreach (var file in (await files.GetAsync([.. definition.Sources.Where(s => s.Kind == WebAppSourceKind.File).Select(s => s.Id)], ct)).Values) access.RequireFolder(file.FolderId, FolderRight.See);
    }

    /// <summary>Welche dieser Ordner es noch gibt.</summary>
    public async Task<IReadOnlySet<string>> FoldersAsync(IReadOnlyCollection<string> ids, CancellationToken ct) => (await library.FolderPathsAsync(ids, ct)).Keys.ToHashSet(StringComparer.Ordinal);


    /// <summary>Namen zu allen Kennungen; was der Betrachter nicht sehen darf, bleibt ohne Namen.</summary>
    public async Task<IReadOnlyDictionary<string, WebAppReference>> ReferencesAsync(IAccess access, WebAppDefinition definition, IEnumerable<string> morePrinters, CancellationToken ct)
    {
        var result = new Dictionary<string, WebAppReference>(StringComparer.Ordinal);
        foreach (var file in (await files.GetAsync([.. definition.Sources.Where(s => s.Kind == WebAppSourceKind.File).Select(s => s.Id)], ct)).Values)
        {
            result[file.Id] = new WebAppReference("file", access.HasFolder(file.FolderId, FolderRight.See) ? file.Path : "", file is { Kind: LibraryFileKind.Template, Retired: false } && (definition.Drafts || file.PublishedRevision is not null));
        }
        foreach (var (id, path) in await library.FolderPathsAsync([.. definition.Sources.Where(s => s.Kind == WebAppSourceKind.Folder).Select(s => s.Id)], ct))
        {
            result[id] = new WebAppReference("folder", access.HasFolder(id, FolderRight.See) || access.IsPassage(id) ? path : "", true);
        }
        var printers = directory is null ? new Dictionary<string, PrinterInfo>() : await db.ReadAsync(r => directory.GetAsync(r, WebAppRules.Ids(definition.Printers.PrinterIds.Append(definition.Printers.DefaultId ?? "").Concat(morePrinters))), ct);
        foreach (var printer in printers.Values) result[printer.Id] = new WebAppReference("printer", access.HasPrinterGroup(printer.GroupId, PrinterRight.See) ? printer.Name : "", printer.Enabled);
        if (definition.Printers.GroupIds.Count > 0)
        {
            foreach (var group in await gate.PrinterGroupsAsync(definition.Printers.GroupIds, ct)) result[group.Id] = new WebAppReference("printerGroup", access.HasPrinterGroup(group.Id, PrinterRight.See) ? group.Name : "", true);
        }
        var used = Connections(definition).Distinct(StringComparer.Ordinal).ToList();
        if (used.Count > 0 && connections is not null) foreach (var found in (await connections.FindAsync(used, ct)).Values) result[found.Id] = new WebAppReference("connection", found.Name, true);
        return result;
    }

    private static IEnumerable<string> Connections(WebAppDefinition definition) => definition.Fields.Select(f => f.Lookup?.ConnectionId).Append(definition.Records?.ConnectionId).OfType<string>();

    /// <summary>Was am Entwurf nicht stimmt oder überraschen könnte.</summary>
    public static IReadOnlyList<WebAppHint> Hints(WebAppDefinition definition, IReadOnlyDictionary<string, WebAppReference> references, WebAppVariables variables)
    {
        var hints = new List<WebAppHint>();
        if (definition.Sources.Count == 0) Error("sources", "webapps.hint.noSource");
        for (var i = 0; i < definition.Sources.Count; i++)
        {
            var source = definition.Sources[i];
            if (!references.TryGetValue(source.Id, out var found)) Error($"sources[{i}]", source.Kind == WebAppSourceKind.File ? "webapps.hint.fileMissing" : "webapps.hint.folderMissing");
            else if (!found.Usable) Warn($"sources[{i}]", "webapps.hint.fileUnusable", ("name", found.Name));
        }
        if (definition.Sources.Count > 0 && definition.Sources.All(s => references.ContainsKey(s.Id)) && variables.Templates == 0 && variables.Unreadable.Count == 0) Warn("sources", "webapps.hint.noTemplate");
        foreach (var name in variables.Unreadable) Warn("sources", "webapps.hint.templateBroken", ("name", name));

        var printers = definition.Printers;
        if (printers.Mode != WebAppPrinterMode.Own && printers.PrinterIds.Count + printers.GroupIds.Count == 0) Warn("printers", printers.Mode == WebAppPrinterMode.List ? "webapps.hint.noPrinter" : "webapps.hint.stationOnly");
        foreach (var id in printers.PrinterIds.Concat(printers.GroupIds).Where(id => !references.ContainsKey(id))) Warn("printers", "webapps.hint.printerMissing", ("id", id));
        foreach (var id in printers.PrinterIds) if (references.TryGetValue(id, out var found) && !found.Usable) Warn("printers", "webapps.hint.printerOff", ("name", found.Name));

        if (!variables.More)
        {
            var known = variables.Items.Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < definition.Fields.Count; i++)
            {
                var field = definition.Fields[i];
                if (variables.Templates > 0 && !known.Contains(field.Name)) Warn($"fields[{i}].name", "webapps.hint.fieldUnknown", ("name", field.Name));
                foreach (var other in field.Lookup?.Fill.Select(c => c.Field) ?? [])
                {
                    if (variables.Templates > 0 && !known.Contains(other)) Warn($"fields[{i}].lookup", "webapps.hint.fieldUnknown", ("name", other));
                }
                foreach (var filter in field.Lookup?.Filters ?? []) Filter($"fields[{i}].lookup", filter);
                var variable = variables.Items.FirstOrDefault(v => string.Equals(v.Name, field.Name, StringComparison.OrdinalIgnoreCase));
                // Einen Wert, den die Vorlage ablehnt, kann der Bediener nicht richtigstellen: Jeder Auftrag scheitert
                foreach (var value in field.Choices.Append(field.Value ?? "").Distinct().Where(v => variable?.Accepts(v) == false)) Warn($"fields[{i}].value", "webapps.hint.valueRefused", ("name", field.Name), ("value", value));
                // Ohne Wert scheitert jeder Auftrag, und der Bediener sieht das Feld nicht einmal
                if (field.Mode != WebAppFieldMode.Ask && field.Value is null && variable is { Required: true, Default.Length: 0 } && !Filled(definition, field.Name))
                    Warn($"fields[{i}].value", "webapps.hint.requiredWithoutValue", ("name", field.Name));
            }
            foreach (var column in definition.Records?.Fields ?? []) if (variables.Templates > 0 && !known.Contains(column.Field)) Warn("records", "webapps.hint.fieldUnknown", ("name", column.Field));
            foreach (var filter in definition.Records?.Filters ?? []) Filter("records", filter);
        }
        foreach (var id in Connections(definition).Distinct(StringComparer.Ordinal).Where(id => !references.ContainsKey(id))) Error("connections", "webapps.hint.connectionMissing", ("id", id));
        return hints;

        // Fehlt der Wert, nach dem gefiltert wird, bleibt die Liste leer. Das hängt an der einzelnen Vorlage, nicht an allen zusammen.
        void Filter(string place, WebAppFilter filter)
        {
            if (filter.Field is not { } name || variables.Templates == 0) return;
            var setup = definition.Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
            var asked = (setup?.Mode ?? (definition.Options.ShowOtherFields ? WebAppFieldMode.Ask : WebAppFieldMode.Hidden)) == WebAppFieldMode.Ask;
            if (!asked && setup?.Value is not null) return;
            var variable = variables.Items.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
            if (variable is null || variable.Templates < variables.Templates)
                Warn(place, "webapps.hint.filterFieldMissing", ("name", name), ("count", variables.Templates - (variable?.Templates ?? 0)), ("templates", string.Join(", ", variable?.MissingIn ?? variables.Names)));
            else if (!asked && variable.Default.Length == 0 && !Filled(definition, name)) Warn(place, "webapps.hint.filterWithoutValue", ("name", name));
        }
        void Error(string field, string key, params (string Name, object? Value)[] args) => hints.Add(new WebAppHint("error", field, new LocalizedText(key, args.ToDictionary(a => a.Name, a => a.Value))));
        void Warn(string field, string key, params (string Name, object? Value)[] args) => hints.Add(new WebAppHint("warning", field, new LocalizedText(key, args.ToDictionary(a => a.Name, a => a.Value))));
    }

    private static bool Filled(WebAppDefinition definition, string name) =>
        definition.Fields.Any(f => f.Lookup?.Fill.Any(c => string.Equals(c.Field, name, StringComparison.OrdinalIgnoreCase)) == true)
        || definition.Records?.Fields.Any(c => string.Equals(c.Field, name, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>Felder der Vorlagen, aus denen die Maske entsteht.</summary>
    public async Task<WebAppVariables> VariablesAsync(WebAppDefinition definition, CancellationToken ct)
    {
        var templates = await TemplatesAsync(definition, ct);
        var system = factory.System();
        var fields = new Dictionary<string, WebAppVariable>(StringComparer.OrdinalIgnoreCase);
        var unreadable = new List<string>();
        var names = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var template in templates.Take(MaxRead))
        {
            try
            {
                var form = await forms.GetAsync(system, template.Id, definition.Drafts ? "latest" : null, ct);
                names[template.Path] = form.Fields.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var field in form.Fields)
                {
                    fields[field.Name] = fields.TryGetValue(field.Name, out var known)
                        ? known.With(field)
                        : new WebAppVariable(field.Name, field.Label, field.Type, field.Required, field.Default, field.Choices, 1) { ChoicesOnly = field.ChoicesOnly, MaxLength = field.MaxLength };
                }
            }
            catch (ApiException)
            {
                unreadable.Add(template.Name);
            }
        }
        return new WebAppVariables([.. fields.Values.Select(f => f with { MissingIn = Short(names.Where(n => !n.Value.Contains(f.Name)).Select(n => n.Key)) })], names.Count, unreadable, templates.Count > MaxRead) { Names = Short(names.Keys) };

        static IReadOnlyList<string> Short(IEnumerable<string> paths) => [.. paths.Take(10).Select(p => Path.GetFileNameWithoutExtension(p))];
    }

    /// <summary>
    /// Sucht Werte, zu denen es mehrere verschiedene Zeilen gibt: Beim Drucken muss der Bediener dann die richtige wählen, und bei Datensätzen ist der
    /// Schlüssel keiner. Liest höchstens die ersten tausend verschiedenen Zeilen.
    /// </summary>
    public async Task<WebAppDataCheck> DuplicatesAsync(IAccess access, WebAppDataSource input, CancellationToken ct)
    {
        access.Require(Permissions.VariablesConnections);
        var v = new Validation();
        var id = v.Required("connectionId", input.ConnectionId);
        var column = v.Required("column", input.Column, 300);
        v.ThrowIfInvalid();
        if (connections is null) return new WebAppDataCheck([], false);
        IReadOnlyList<string> within = [.. (input.Within ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Take(100)];
        IReadOnlyList<string> columns = [.. (input.Columns ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Take(100)];
        var rows = await connections.ReadAsync(id, new DataQuery { Table = input.Table, Columns = [column, .. within, .. columns], Distinct = true, Limit = DataQuery.MaxLimit }, ct);
        var twice = rows.Rows.Where(r => !string.IsNullOrEmpty(r[0])).GroupBy(r => string.Join('\u001f', r.Take(within.Count + 1))).Where(g => g.Count() > 1).Select(g => g.First()[0]!).Distinct(StringComparer.Ordinal).ToList();
        return new WebAppDataCheck([.. twice.Take(5)], rows.More);
    }

    /// <summary>
    /// Ordner außerhalb der Quellen, aus denen die Vorlagen Bilder, Schriften und Daten nehmen und die der Veröffentlichende lesen darf. Sie werden
    /// mit veröffentlicht: Ein Bediener ohne eigene Rechte soll dasselbe Etikett bekommen, aber eine Vorlage darf niemandem Dateien verschaffen, die
    /// ihr Gestalter selbst nicht lesen darf.
    /// </summary>
    public async Task<IReadOnlyList<string>> AssetFoldersAsync(IAccess access, WebAppDefinition definition, CancellationToken ct)
    {
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var template in await TemplatesAsync(definition, ct))
        {
            try
            {
                folders.UnionWith((await gate.AssetsAsync(template.Id, definition.Drafts ? "latest" : null, ct)).Folders);
            }
            catch (ApiException)
            {
                // Unbrauchbare Vorlagen nennt schon die Prüfung des Entwurfs.
            }
        }
        return [.. folders.Where(id => access.HasFolder(id, FolderRight.Read)).Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Ordner, die mit der Anwendung freigegeben würden, obwohl der Verfasser der Vorlage sie selbst nicht lesen darf. Wer veröffentlicht, soll das wissen;
    /// was er selbst nicht lesen darf, wird ohnehin nicht freigegeben.
    /// </summary>
    public async Task<IReadOnlyList<WebAppHint>> AssetHintsAsync(IAccess access, WebAppDefinition definition, CancellationToken ct)
    {
        var found = new List<(string Template, string Folder)>();
        foreach (var template in (await TemplatesAsync(definition, ct)).Take(MaxRead))
        {
            try
            {
                var assets = await gate.AssetsAsync(template.Id, definition.Drafts ? "latest" : null, ct);
                found.AddRange(assets.Unvouched.Where(id => id != template.FolderId && access.HasFolder(id, FolderRight.Read)).Select(id => (template.Name, id)));
            }
            catch (ApiException)
            {
                // Unbrauchbare Vorlagen nennt schon die Prüfung des Entwurfs.
            }
        }
        if (found.Count == 0) return [];
        var paths = await library.FolderPathsAsync([.. found.Select(f => f.Folder).Distinct(StringComparer.Ordinal)], ct);
        return [.. found.Where(f => paths.ContainsKey(f.Folder)).Select(f => new WebAppHint("warning", "sources", new LocalizedText("webapps.hint.assetFolder", new Dictionary<string, object?> { ["name"] = f.Template, ["folder"] = paths[f.Folder] })))];
    }

    private async Task<IReadOnlyList<LibraryFileRef>> TemplatesAsync(WebAppDefinition definition, CancellationToken ct)
    {
        var templates = await library.InPlacesAsync([.. definition.Sources.Where(s => s.Kind == WebAppSourceKind.File).Select(s => s.Id)],
            [.. definition.Sources.Where(s => s.Kind == WebAppSourceKind.Folder).Select(s => (s.Id, s.Subfolders))], ct);
        return [.. templates.Where(t => OpenWebApp.IsOffered(definition, t))];
    }
}
