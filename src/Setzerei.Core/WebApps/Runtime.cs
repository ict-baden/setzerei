// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;

namespace Setzerei.Core.WebApps;

/// <summary>Start der Bedienseite: wer da ist, wo und womit gedruckt werden kann.</summary>
internal sealed record RunStart(IReadOnlyList<RunApp> Apps)
{
    /// <summary>Arbeitsplatz; <c>null</c> an anderen Geräten.</summary>
    public RunStation? Station { get; init; }
}

/// <summary>Anwendung in der Auswahl.</summary>
internal sealed record RunApp(string Id, string Name, string? Description);

/// <summary>Regeln des Arbeitsplatzes, soweit die Seite sie kennen muss.</summary>
internal sealed record RunStation(string Name, int IdleSeconds, bool SignOutAfterPrint);

/// <summary>Geöffnete Anwendung.</summary>
internal sealed record RunAppDetail(string Id, string Name, string? Description)
{
    public required WebAppOptions Options { get; init; }

    /// <summary>Druckt auch Entwürfe.</summary>
    public required bool Drafts { get; init; }

    /// <summary>Beim Nachdruck muss ein Grund stehen.</summary>
    public required bool ReasonRequired { get; init; }

    /// <summary>Zuerst die zuletzt benutzten, dann nach Ordner und Name.</summary>
    public required IReadOnlyList<RunTemplate> Templates { get; init; }

    /// <summary>Es gibt weitere; nur die Suche findet sie.</summary>
    public required bool More { get; init; }

    /// <summary>Einzeln eingetragene Vorlagen, die zurzeit niemand drucken kann.</summary>
    public required IReadOnlyList<RunBlocked> Blocked { get; init; }
}

/// <summary>Vorlage, die der Bediener erwartet und die sich gerade nicht drucken lässt.</summary>
/// <param name="Name">Name ohne Endung.</param>
/// <param name="Reason">Grund: stillgelegt, nicht freigegeben oder zurückgenommen.</param>
internal sealed record RunBlocked(string Name, ErrorInfo Reason);

/// <summary>Vorlage in der Auswahl.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name ohne Endung.</param>
/// <param name="Folder">Ordner; leer, wenn alle im selben liegen.</param>
/// <param name="Draft">Der gedruckte Stand ist nicht veröffentlicht.</param>
/// <param name="Recent">Rang unter den zuletzt benutzten ab 1.</param>
/// <param name="Revision">Stand, für den Zwischenspeicher des Vorschaubilds.</param>
internal sealed record RunTemplate(string Id, string Name, string Folder, bool Draft, int? Recent, string Revision);

/// <summary>Eingabemaske zu einer Vorlage.</summary>
internal sealed record RunForm
{
    public required NamedRef Template { get; init; }
    public required bool Draft { get; init; }
    public required double WidthMm { get; init; }
    public required double HeightMm { get; init; }

    /// <summary>Sichtbare Felder in ihrer Reihenfolge.</summary>
    public required IReadOnlyList<RunField> Fields { get; init; }

    /// <summary>Spalten der Datensätze; <c>null</c> = keine Auswahl.</summary>
    public RunRecordColumns? Records { get; init; }
    public required IReadOnlyList<PrintTarget> Printers { get; init; }

    /// <summary>Vorausgewählter Drucker.</summary>
    public string? PrinterId { get; init; }
}

/// <summary>Feld der Maske.</summary>
internal sealed record RunField
{
    /// <summary>Angaben der Vorlage, mit Beschriftung, Vorgabe und Auswahl der Anwendung.</summary>
    public required PrintField Field { get; init; }

    /// <summary>Hilfetext.</summary>
    public string? Help { get; init; }

    /// <summary>Nur zur Ansicht.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>Werte kommen aus einer Liste.</summary>
    public RunLookup? Lookup { get; init; }
}

/// <summary>Nachschlagen aus Sicht der Seite.</summary>
/// <param name="Strict">Nur Werte aus der Liste.</param>
/// <param name="DependsOn">Sichtbare Felder, von denen die Liste abhängt.</param>
/// <param name="Fills">Sichtbare Felder, die ein Eintrag ausfüllt.</param>
internal sealed record RunLookup(bool Strict, IReadOnlyList<string> DependsOn, IReadOnlyList<string> Fills);

/// <summary>Datensätze aus Sicht der Seite.</summary>
internal sealed record RunRecordColumns(IReadOnlyList<string> Columns, bool HasQuantity)
{
    /// <summary>Sichtbare Felder, von denen die Liste abhängt.</summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];
}

/// <summary>Eintrag einer Auswahlliste.</summary>
/// <param name="Value">Wert.</param>
/// <param name="Label">Erklärung daneben.</param>
/// <param name="Fill">Was der Eintrag in sichtbare Felder einträgt.</param>
/// <param name="Row">
/// Merkmal der Zeile; beim Drucken unter <see cref="RunInput.Rows"/> mitzuschicken. <c>null</c>, wenn sich mehrere Zeilen nur in Verborgenem
/// unterscheiden: Dann kann niemand wissen, welche gemeint ist, und der Druck wird abgelehnt.
/// </param>
internal sealed record RunChoice(string Value, string? Label, IReadOnlyDictionary<string, string> Fill, string? Row);

/// <summary>Gefundene Einträge.</summary>
internal sealed record RunChoices(IReadOnlyList<RunChoice> Items, bool More)
{
    /// <summary>Ein Wert, nach dem die Liste gefiltert wird, fehlt und lässt sich hier nicht eingeben; deshalb ist sie leer.</summary>
    public bool FilterMissing { get; init; }
}

/// <summary>Datensatz zur Auswahl.</summary>
internal sealed record RunRecord(string Key, IReadOnlyList<string> Cells, int Quantity);

/// <summary>Gefundene Datensätze.</summary>
internal sealed record RunRecords(IReadOnlyList<string> Columns, IReadOnlyList<RunRecord> Items, bool More)
{
    /// <summary>Wie <see cref="RunChoices.FilterMissing"/>.</summary>
    public bool FilterMissing { get; init; }
}

/// <summary>Gewählter Datensatz. Die Stückzahl zählt nur, wenn die Anwendung danach fragt.</summary>
internal sealed record RunPick(string? Key, int? Quantity);

/// <summary>Eingaben des Bedieners. Was davon gilt, entscheidet der Server nach der Beschreibung der Anwendung.</summary>
internal sealed record RunInput
{
    public string? Template { get; init; }
    public string? Printer { get; init; }
    public IReadOnlyDictionary<string, string>? Values { get; init; }

    /// <summary>Gewählte Zeilen der Auswahllisten, je Feld das <see cref="RunChoice.Row"/>; entscheidet, wenn ein Wert mehrmals vorkommt.</summary>
    public IReadOnlyDictionary<string, string>? Rows { get; init; }
    public IReadOnlyList<RunPick>? Records { get; init; }
    public int? Quantity { get; init; }
    public int? Copies { get; init; }

    /// <summary>Feld, dessen Liste gesucht wird.</summary>
    public string? Field { get; init; }

    /// <summary>Suchwort.</summary>
    public string? Search { get; init; }

    /// <summary>Nur Einträge, deren Wert genau das Suchwort ist, bzw. Datensätze, bei denen es genau in einer Spalte steht: für gescannte Werte.</summary>
    public bool Exact { get; init; }
}

/// <summary>Eigener letzter Auftrag.</summary>
internal sealed record RunJob
{
    public required string Id { get; init; }
    public required PrintJobState State { get; init; }
    public string? Template { get; init; }
    public string? TemplateId { get; init; }
    public required string Printer { get; init; }
    public required int Labels { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public ErrorInfo? Error { get; init; }

    /// <summary>Lässt sich hier noch einmal drucken.</summary>
    public required bool CanReprint { get; init; }
}

/// <summary>Anwendungen benutzen. Jede Anfrage prüft neu, was erlaubt ist; die Seite zeigt nur an.</summary>
internal sealed class WebAppRuntime(
    Db db, WebAppGate gate, PrintFormService forms, PrintDataBuilder builder, IPrintService printing, LibraryService library, IPreviewRenderer renderer, ISettings settings, MasterKey master, Clock clock,
    IDataConnections? connections = null)
{
    private readonly byte[] _rowKey = master.Derive("webapps.rows");
    private const string OriginKind = "webapp";
    private const int MaxTemplates = 500;
    private const int MaxBlocked = 10;
    private const int MaxChoices = 50;
    private const int MaxRecords = 200;
    private const int MaxPicks = 1000;

    /// <summary>Aufträge dieser Zeit zeigt die Bedienseite und druckt sie nach.</summary>
    private static readonly TimeSpan JobAge = TimeSpan.FromHours(24);

    public async Task<RunStart> StartAsync(IAccess access, SessionLimit? limit, CancellationToken ct = default)
    {
        var apps = await gate.ListAsync(access, limit, ct);
        var station = limit?.DeviceId is not { } id ? null : await db.ReadAsync(r => r.FirstAsync<StationRow>("SELECT * FROM webapps_stations WHERE id = @id", new { id }), ct);
        return new RunStart([.. apps.Select(a => new RunApp(a.Id, a.Name, a.Description))]) { Station = station is null ? null : new RunStation(station.Name, station.IdleSeconds, station.SignOutAfterPrint) };
    }

    public async Task<RunAppDetail> GetAsync(IAccess access, SessionLimit? limit, string id, string? search, CancellationToken ct = default)
    {
        var app = await gate.OpenAsync(access, id, limit, ct);
        var recent = (await forms.OwnTemplatesAsync(app.Access, OriginKind, id, ct)).Take(6).ToList();
        var words = NameKey.Fold(search ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var found = app.Templates.Where(t => words.All(w => NameKey.Fold(t.Path).Contains(w, StringComparison.Ordinal))).ToList();
        var single = app.Templates.Select(FolderOf).Distinct(StringComparer.Ordinal).Take(2).Count() < 2;
        var ordered = found.Select(t => (Template: t, Rank: recent.IndexOf(t.Id))).OrderBy(t => t.Rank < 0 ? int.MaxValue : t.Rank).Take(MaxTemplates);
        var blocked = new List<RunBlocked>();
        // Ohne Hinweis suchte der Bediener eine Vorlage, die gestern noch da war. Aus Ordnern fehlt sie einfach: Dort liegt auch, was noch in Arbeit ist.
        foreach (var template in app.Blocked.Where(t => app.Definition.Sources.Any(s => s.Kind == WebAppSourceKind.File && s.Id == t.Id)).Take(MaxBlocked))
        {
            if (await library.ProblemAsync(template.Id, ct) is { } problem) blocked.Add(new RunBlocked(Path.GetFileNameWithoutExtension(template.Name), problem.ToInfo()));
        }
        return new RunAppDetail(app.App.Id, app.App.Name, app.App.Description)
        {
            Blocked = blocked,
            Options = app.Definition.Options, Drafts = app.Definition.Drafts, ReasonRequired = (await settings.GetAsync<ReprintSettings>(ct)).ReasonRequired, More = found.Count > MaxTemplates,
            Templates = [.. ordered.Select(t => new RunTemplate(t.Template.Id, Path.GetFileNameWithoutExtension(t.Template.Name), single ? "" : FolderOf(t.Template),
                app.Definition.Drafts && t.Template.Revision != t.Template.PublishedRevision, t.Rank < 0 ? null : t.Rank + 1, app.Definition.Drafts ? t.Template.Revision : t.Template.PublishedRevision ?? t.Template.Revision))],
        };
    }

    public async Task<RunForm> FormAsync(IAccess access, SessionLimit? limit, string id, string templateId, CancellationToken ct = default)
    {
        var app = await gate.OpenAsync(access, id, limit, ct);
        var mask = await MaskAsync(app, templateId, ct);
        var allowed = app.Printers.Select((p, i) => (p.Id, i)).ToDictionary(p => p.Id, p => p.i, StringComparer.Ordinal);
        var targets = (await forms.TargetsAsync(app.Access, mask.Form.Paper, ct)).Where(t => allowed.ContainsKey(t.Id)).OrderBy(t => allowed[t.Id]).ToList();
        return new RunForm
        {
            Template = mask.Form.Template, Draft = !mask.Form.Published, WidthMm = mask.Form.WidthMm, HeightMm = mask.Form.HeightMm, Printers = targets,
            Fields = [.. mask.Fields.Where(f => f is { Mode: not WebAppFieldMode.Hidden, FromRecord: false }).Select(f => new RunField
            {
                Field = f.Field with { Default = f.Initial, NextNumber = f.Field.NextNumber && f.Preset is null, Required = f.Required, Choices = f.Choices.Count > 0 ? f.Choices : f.Field.Choices, ChoicesOnly = f.Choices.Count > 0 || f.Field.ChoicesOnly },
                Help = f.Setup?.Help, ReadOnly = f.Mode == WebAppFieldMode.ReadOnly,
                Lookup = f.Setup?.Lookup is not { } lookup ? null : new RunLookup(lookup.Strict, mask.Visible(lookup.Filters.Select(c => c.Field)), mask.Visible(Fills(mask, lookup).Select(c => c.Target.Name))),
            })],
            Records = mask.Records is not { } records ? null : new RunRecordColumns(ShownColumns(records), records.QuantityColumn is not null) { DependsOn = mask.Visible(records.Filters.Select(c => c.Field)) },
            PrinterId = await PreferredAsync(app, targets, ct),
        };
    }

    /// <summary>Einträge der Liste eines Felds, passend zu den schon gewählten Werten.</summary>
    public async Task<RunChoices> LookupAsync(IAccess access, SessionLimit? limit, string id, RunInput input, CancellationToken ct = default)
    {
        var app = await gate.OpenAsync(access, id, limit, ct);
        var mask = await MaskAsync(app, TemplateOf(input), ct);
        if (mask.Find(input.Field) is not { Mode: WebAppFieldMode.Ask, FromRecord: false, Setup.Lookup: { } lookup }) throw WebAppsErrors.NotOffered.Error();
        if (Conditions(mask, lookup.Filters, (await ComposeAsync(mask, input, strict: false, ct)).Values) is not { } where) return new RunChoices([], false) { FilterMissing = true };
        var search = input.Search?.Trim() ?? "";
        var fills = Fills(mask, lookup);
        var visible = fills.Select((c, i) => (c.Column, c.Target, Place: i + 2)).Where(c => c.Target.Mode != WebAppFieldMode.Hidden).ToList();
        var query = new DataQuery
        {
            Table = lookup.Table, Columns = [lookup.Column, lookup.LabelColumn ?? lookup.Column, .. fills.Select(c => c.Column)], Where = where, Distinct = true, OrderBy = lookup.LabelColumn ?? lookup.Column, Limit = MaxChoices,
        };
        var rows = input.Exact ? new DataRows([], [], false)
            : await Connections.ReadAsync(lookup.ConnectionId, query with { Search = search, SearchColumns = [lookup.Column, .. lookup.LabelColumn is { } label ? new[] { label } : [], .. visible.Select(c => c.Column)] }, ct);
        // Zuerst der Wert selbst: In einer langen Liste stünde er sonst hinter fünfzig anderen, die ihn nur enthalten, und wäre nicht zu wählen.
        var exact = search.Length > 0 && (input.Exact || rows.More) ? await Connections.ReadAsync(lookup.ConnectionId, query with { Where = [.. where, new DataCondition(lookup.Column, search)] }, ct)
            : rows with { Rows = [.. rows.Rows.Where(r => string.Equals(r[0], search, StringComparison.OrdinalIgnoreCase))], More = false };
        if (input.Exact) exact = exact with { Rows = Spelled(exact.Rows, search) };
        var shown = exact.Rows.Concat(rows.Rows).Where(r => !string.IsNullOrEmpty(r[0])).GroupBy(r => Joined([r[0], r[1], .. visible.Select(c => r[c.Place])]), StringComparer.Ordinal).ToList();
        return new RunChoices([.. shown.Take(MaxChoices).Select(g => (Row: g.First(), Tokens: g.Select(r => Token(lookup, fills, r[0], r.Skip(2))).Distinct(StringComparer.Ordinal).ToList())).Select(g => new RunChoice(
            g.Row[0]!, lookup.LabelColumn is null || g.Row[1] == g.Row[0] ? null : g.Row[1], visible.DistinctBy(c => c.Target.Name).ToDictionary(c => c.Target.Name, c => g.Row[c.Place] ?? ""), g.Tokens.Count == 1 ? g.Tokens[0] : null))],
            exact.More || rows.More || shown.Count > MaxChoices);
    }

    /// <summary>Datensätze zur Auswahl.</summary>
    public async Task<RunRecords> RecordsAsync(IAccess access, SessionLimit? limit, string id, RunInput input, CancellationToken ct = default)
    {
        var app = await gate.OpenAsync(access, id, limit, ct);
        var mask = await MaskAsync(app, TemplateOf(input), ct);
        var records = mask.Records ?? throw WebAppsErrors.NotOffered.Error();
        var shown = ShownColumns(records);
        if (RecordConditions(mask, records, (await ComposeAsync(mask, input, strict: false, ct)).Values) is not { } where) return new RunRecords(shown, [], false) { FilterMissing = true };
        var search = input.Search?.Trim() ?? "";
        var rows = await Connections.ReadAsync(records.ConnectionId, new DataQuery
        {
            Table = records.Table, Columns = [records.KeyColumn, .. shown, .. records.QuantityColumn is { } q ? new[] { q } : []], Where = where, Search = search, SearchColumns = [records.KeyColumn, .. shown], Limit = MaxRecords,
        }, ct);
        // Ein gescannter Code meint genau einen Satz; ein Teiltreffer wäre ein fremdes Etikett.
        var found = rows.Rows.Where(r => !input.Exact || (search.Length > 0 && r.Take(shown.Count + 1).Any(c => string.Equals(c, search, StringComparison.OrdinalIgnoreCase))));
        if (input.Exact && rows.More && search.Length > 0)
        {
            var byKey = await Connections.ReadAsync(records.ConnectionId, new DataQuery { Table = records.Table, Columns = [.. rows.Columns.Select(c => c.Name)], Where = where, OneOf = new DataKeys(records.KeyColumn, [search]), Limit = MaxRecords }, ct);
            found = byKey.Rows.Concat(found);
        }
        return new RunRecords(shown, [.. found.Where(r => !string.IsNullOrEmpty(r[0])).DistinctBy(r => r[0])
            .Select(r => new RunRecord(r[0]!, [.. r.Skip(1).Take(shown.Count).Select(c => c ?? "")], QuantityOf(records.QuantityColumn is null ? null : r[^1], app.Definition.Options.Quantity)))], rows.More);
    }

    /// <summary>Vorschau mit denselben Werten, die der Druck bekäme.</summary>
    public async Task<PreviewImage> PreviewAsync(IAccess access, SessionLimit? limit, string id, RunInput input, int? maxSize, CancellationToken ct = default)
    {
        var app = await gate.OpenAsync(access, id, limit, ct);
        var mask = await MaskAsync(app, TemplateOf(input), ct);
        var composed = await ComposeAsync(mask, input, strict: false, ct);
        composed.Errors.ThrowIfInvalid(); // ein Bild mit Vorgaben neben einem Wert, zu dem sie nicht gehören, wäre das falsche Etikett
        var values = new Dictionary<string, string>(composed.Explicit, StringComparer.OrdinalIgnoreCase);
        if (mask.Records is { } records && input.Records is [{ Key: { Length: > 0 } key }, ..] && RecordConditions(mask, records, composed.Values) is { } where
            && (await RowsAsync(mask, records, where, [key], ct)).GetValueOrDefault(key) is [var row])
        {
            foreach (var (name, value) in row.Values) values[name] = value;
        }
        var template = await library.GetForPrintAsync(mask.App.Access, mask.Form.Template.Id, app.Revision, TemplateUse.Print, ct);
        return await renderer.RenderAsync(mask.App.Access, new PreviewRequest
        {
            Template = template, Values = values, Quantity = Math.Clamp(input.Quantity ?? 1, 1, 100_000), Remembered = await builder.RememberedValuesAsync(template.File.Id, ct, follows: mask.Records is not null), MaxSize = Math.Clamp(maxSize ?? 1200, 64, 4000),
            PrinterId = input.Printer is { } printer && app.Printer(printer) is not null ? printer : null,
        }, ct);
    }

    /// <summary>Prüft die Eingaben und druckt.</summary>
    public async Task<PrintJobInfo> PrintAsync(IAccess access, SessionLimit? limit, string id, RunInput input, string? key, CancellationToken ct = default)
    {
        var app = await gate.OpenAsync(access, id, limit, ct);
        var mask = await MaskAsync(app, TemplateOf(input), ct);
        var options = app.Definition.Options;
        var composed = await ComposeAsync(mask, input, strict: true, ct);
        var v = composed.Errors;
        var printer = PrinterOf(app, input.Printer, v);
        var quantity = options.AskQuantity ? input.Quantity ?? options.Quantity : options.Quantity;
        var copies = options.AskCopies ? input.Copies ?? 1 : 1;
        v.Range("quantity", quantity, 1, options.MaxLabels);
        v.Range("copies", copies, 1, options.MaxLabels);
        var picks = mask.Records is null ? null : Picks(input.Records, options, v);
        v.ThrowIfInvalid();
        var chosen = picks is null ? null : await ChosenAsync(mask, picks, composed.Values, options, ct);
        var labels = (chosen is null ? quantity : chosen.Sum(c => (long)c.Quantity)) * copies;
        if (labels > options.MaxLabels) throw new Validation().Add(chosen is null ? "quantity" : "records", "webapps.tooManyLabels", ("max", options.MaxLabels), ("count", labels)).ToException();

        return await printing.SubmitAsync(mask.App.Access, new PrintRequest
        {
            Template = mask.Form.Template.Id,
            Revision = app.Revision,
            Printer = printer,
            Quantity = chosen is null ? quantity : 1,
            Copies = copies,
            Values = composed.Explicit,
            Records = chosen is null ? null : [.. chosen.SelectMany(c => Enumerable.Repeat(c.Values, c.Quantity))],
            Source = PrintSource.WebApp,
            Origin = new PrintOriginRef(OriginKind, app.App.Id, app.App.Name),
            Computer = app.Station,
            OmitValues = !options.RecordValues,
            IdempotencyKey = key,
        }, ct);
    }

    /// <summary>Auftrag des Bedieners, auf Wunsch erst mit seinem Ergebnis.</summary>
    public async Task<RunJob> JobAsync(IAccess access, SessionLimit? limit, string id, string jobId, TimeSpan? wait, CancellationToken ct = default)
    {
        var app = await gate.OpenAsync(access, id, limit, ct);
        var (job, requested) = await OwnAsync(app, jobId, ct);
        return Map(app, wait is { } time ? await printing.WaitAsync(app.Access, job.Id, time, ct) : job, requested);
    }

    /// <summary>Eigene letzte Aufträge aus dieser Anwendung; mit <paramref name="key"/> nur der zu diesem Wiederholschlüssel, falls er angekommen ist.</summary>
    public async Task<IReadOnlyList<RunJob>> JobsAsync(IAccess access, SessionLimit? limit, string id, string? key, CancellationToken ct = default)
    {
        var app = await gate.OpenAsync(access, id, limit, ct);
        return [.. (await forms.OwnJobsAsync(app.Access, OriginKind, id, clock.Now - JobAge, 10, ct, key: key)).Select(j => Map(app, j.Job, j.RequestedPrinterId))];
    }

    /// <summary>Druckt einen eigenen Auftrag noch einmal, wenn die Anwendung das erlaubt und ihn heute noch so drucken würde.</summary>
    public async Task<PrintJobInfo> ReprintAsync(IAccess access, SessionLimit? limit, string id, string jobId, string? printer, string? reason, string? key, CancellationToken ct = default)
    {
        var app = await gate.OpenAsync(access, id, limit, ct);
        if (!app.Definition.Options.Reprint) throw WebAppsErrors.NotOffered.Error();
        var (job, requested) = await OwnAsync(app, jobId, ct);
        if (job.Template is not { } template) throw WebAppsErrors.NotOffered.Error();
        if (app.Blocked.Any(t => t.Id == template.Id)) await gate.TemplateAsync(app, template.Id, ct); // nennt den Grund
        if (app.Templates.All(t => t.Id != template.Id)) throw WebAppsErrors.NotOffered.Error();
        var v = new Validation();
        var target = PrinterOf(app, printer ?? requested, v);
        v.ThrowIfInvalid();
        return await printing.ReprintAsync(app.Access, jobId, new ReprintRequest
        {
            Printer = target, Reason = reason, IdempotencyKey = key, Computer = app.Station, Origin = new PrintOriginRef(OriginKind, app.App.Id, app.App.Name),
        }, ct);
    }

    // ---- Maske ----

    /// <summary>Feld mit allem, was für diese Person gilt.</summary>
    private sealed record MaskField(PrintField Field, WebAppField? Setup)
    {
        public required WebAppFieldMode Mode { get; init; }

        /// <summary>Vorgabe von Anwendung oder Berechtigtem; <c>null</c> = die der Vorlage.</summary>
        public string? Preset { get; init; }

        /// <summary>Fest für diese Person; auch Nachschlagen und Datensätze ändern den Wert nicht.</summary>
        public bool Locked { get; init; }

        /// <summary>Kommt aus dem gewählten Datensatz.</summary>
        public bool FromRecord { get; init; }

        public string Name => Field.Name;
        public string Initial => Preset ?? Field.Default;
        public IReadOnlyList<string> Choices => Setup?.Choices ?? [];
        public bool Required => Field.Required || Setup?.Required == true;
    }

    private sealed record Mask(OpenWebApp App, PrintForm Form, IReadOnlyList<MaskField> Fields, WebAppRecords? Records)
    {
        public MaskField? Find(string? name) => Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

        /// <summary>Namen in der Schreibweise der Vorlage, soweit der Bediener die Felder sieht.</summary>
        public IReadOnlyList<string> Visible(IEnumerable<string?> names) =>
            [.. names.Select(Find).OfType<MaskField>().Where(f => f is { Mode: not WebAppFieldMode.Hidden, FromRecord: false }).Select(f => f.Name).Distinct(StringComparer.Ordinal)];

        /// <summary>
        /// Wert, nach dem gefiltert wird. <c>null</c>: Der Bediener sieht das Feld und hat noch nichts eingegeben, die Liste bleibt vollständig. Leer: Der
        /// Wert müsste feststehen und fehlt; dann darf nichts erscheinen. Ob die gewählte Vorlage das Feld enthält, spielt für feste Werte keine Rolle.
        /// </summary>
        public string? FilterValue(string? name, IReadOnlyDictionary<string, string> values)
        {
            var own = App.Values.GetValueOrDefault(name ?? "");
            if (own?.Locked == true) return own.Value;
            if (Find(name) is not { } field)
            {
                // Ein Vorschlag für ein Eingabefeld, das es hier nicht gibt, steht nicht fest: Der Bediener konnte ihm nicht widersprechen.
                var setup = App.Definition.Fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
                return setup is null or { Mode: WebAppFieldMode.Ask } ? "" : own?.Value ?? setup.Value ?? "";
            }
            if (field.FromRecord) return "";
            return values[field.Name] is { Length: > 0 } value ? value : field.Mode == WebAppFieldMode.Ask ? null : "";
        }
    }

    /// <summary>Verbindet die Felder der Vorlage mit den Angaben der Anwendung und des Berechtigten.</summary>
    private async Task<Mask> MaskAsync(OpenWebApp app, string templateId, CancellationToken ct)
    {
        var template = await gate.TemplateAsync(app, templateId, ct);
        app = await gate.WithAssetsAsync(app, template, ct);
        var form = await forms.GetAsync(app.Access, template.Id, app.Revision, ct);
        var known = form.Fields.ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
        var mapped = (app.Definition.Records?.Fields ?? []).Select(c => c.Field).Where(known.ContainsKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fields = new List<MaskField>();
        foreach (var setup in app.Definition.Fields) if (known.Remove(setup.Name, out var field)) fields.Add(Combine(field, setup));
        fields.AddRange(form.Fields.Where(f => known.ContainsKey(f.Name)).Select(f => Combine(f, null)));
        return new Mask(app, form, fields, mapped.Count > 0 ? app.Definition.Records : null);

        MaskField Combine(PrintField field, WebAppField? setup)
        {
            var own = app.Values.GetValueOrDefault(field.Name);
            var mode = setup?.Mode ?? (app.Definition.Options.ShowOtherFields ? WebAppFieldMode.Ask : WebAppFieldMode.Hidden);
            return new MaskField(setup?.Label is { } label ? field with { Label = label } : field, setup)
            {
                Mode = own?.Locked == true && mode == WebAppFieldMode.Ask ? WebAppFieldMode.ReadOnly : mode, Preset = own?.Value ?? setup?.Value, Locked = own?.Locked == true,
                FromRecord = own?.Locked != true && mapped.Contains(field.Name),
            };
        }
    }

    /// <summary>
    /// Werte zu einer Eingabe. <paramref name="Values"/> enthält alle Felder, <paramref name="Explicit"/> nur, was von der Vorgabe der Vorlage abweichen
    /// kann: Gemerkte Werte und Zählerstände soll der Druck selbst bestimmen, wenn niemand sie geändert hat.
    /// </summary>
    private sealed record Composed(IReadOnlyDictionary<string, string> Values, IReadOnlyDictionary<string, string> Explicit, Validation Errors);

    /// <summary>
    /// Setzt die Werte aus Eingabe, Vorgaben und Nachschlagen zusammen. Eingegebenes zählt nur in offenen Feldern; alles andere bestimmt der Server.
    /// </summary>
    /// <param name="mask">Maske.</param>
    /// <param name="input">Eingaben.</param>
    /// <param name="strict">Vor dem Drucken: alle Fehler melden. Sonst (Vorschau, Listen) nur Werte, zu denen sich kein Eintrag bestimmen lässt.</param>
    /// <param name="ct">Abbruch.</param>
    private async Task<Composed> ComposeAsync(Mask mask, RunInput input, bool strict, CancellationToken ct)
    {
        var v = new Validation();
        var entered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, token) in input.Rows ?? new Dictionary<string, string>()) if (!string.IsNullOrEmpty(token)) tokens[name] = token;
        foreach (var (name, value) in input.Values ?? new Dictionary<string, string>())
        {
            var field = mask.Find(name);
            if (field is { Mode: WebAppFieldMode.Ask, FromRecord: false }) entered[field.Name] = value ?? "";
            else if (strict) v.Add($"values.{field?.Name ?? name}", "webapps.fieldNotOffered", ("name", name));
        }
        var values = mask.Fields.ToDictionary(f => f.Name, f => entered.GetValueOrDefault(f.Name, f.Initial), StringComparer.OrdinalIgnoreCase);
        var set = mask.Fields.Where(f => !f.FromRecord && (f.Preset is not null || (entered.TryGetValue(f.Name, out var value) && (f.Field is { Type: not "counter", NextNumber: false } || value != f.Field.Default)))).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var field in mask.Fields.Where(f => f is { FromRecord: false, Setup.Lookup: not null }))
        {
            var lookup = field.Setup!.Lookup!;
            var wanted = values[field.Name];
            if (wanted.Length == 0) continue;
            if (Conditions(mask, lookup.Filters, values) is not { } where)
            {
                v.Add($"values.{field.Name}", "webapps.filterMissing", ("name", field.Field.Label));
                continue;
            }
            var fills = Fills(mask, lookup);
            var read = await Connections.ReadAsync(lookup.ConnectionId, new DataQuery
            {
                Table = lookup.Table, Columns = [lookup.Column, .. fills.Select(c => c.Column)], Where = [new DataCondition(lookup.Column, wanted), .. where], Distinct = true, Limit = DataQuery.MaxLimit,
            }, ct);
            var rows = Spelled(read.Rows, wanted);
            if (rows.Count == 0)
            {
                if (lookup.Strict) v.Add($"values.{field.Name}", "webapps.valueUnknown", ("name", field.Field.Label));
                continue;
            }
            // Was der Bediener sieht und ändern darf, hat er selbst in der Hand; der Rest folgt dem gewählten Eintrag.
            var used = fills.Select((c, i) => (c.Target, Place: i + 1)).Where(c => c.Target.Mode != WebAppFieldMode.Ask || !entered.ContainsKey(c.Target.Name)).ToList();
            var chosen = tokens.GetValueOrDefault(field.Name) is { } token
                ? rows.Where(r => Token(lookup, fills, r[0], r.Skip(1)) == token).Take(1).ToList()
                : [.. rows.DistinctBy(r => Joined([r[0], .. used.Select(c => r[c.Place])]), StringComparer.Ordinal).Take(2)];
            if (chosen.Count != 1)
            {
                // Mehrere Zeilen mit diesem Wert und keine davon gewählt, oder die gewählte gibt es so nicht mehr: Raten hieße, das falsche Etikett zu drucken.
                v.Add($"values.{field.Name}", chosen.Count == 0 ? "webapps.choiceChanged" : "webapps.valueAmbiguous", ("name", field.Field.Label), ("value", wanted));
                continue;
            }
            // Es gilt die Schreibweise der Liste, nicht die der Anfrage.
            if (chosen[0][0] is { Length: > 0 } listed && listed != wanted)
            {
                values[field.Name] = listed;
                set.Add(field.Name);
            }
            foreach (var (target, place) in used)
            {
                values[target.Name] = chosen[0][place] ?? "";
                set.Add(target.Name);
            }
        }
        if (strict)
        {
            foreach (var field in mask.Fields.Where(f => !f.FromRecord))
            {
                var value = values[field.Name];
                if (value.Length == 0 && field.Required && field.Field.Type != "counter") v.Add($"values.{field.Name}", field.Mode == WebAppFieldMode.Ask ? "common.required" : "webapps.presetMissing", ("name", field.Field.Label));
                else if (value.Length > 0 && field.Mode == WebAppFieldMode.Ask && field.Choices.Count > 0 && !field.Choices.Contains(value, StringComparer.Ordinal)) v.Add($"values.{field.Name}", "webapps.valueNotInChoices");
            }
        }
        return new Composed(values, values.Where(p => set.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase), v);
    }

    /// <summary>Bedingungen aus festen Werten und Feldern; <c>null</c>, wenn einer fehlt, der feststehen müsste: Dann darf nichts gelesen werden.</summary>
    private static IReadOnlyList<DataCondition>? Conditions(Mask mask, IReadOnlyList<WebAppFilter> filters, IReadOnlyDictionary<string, string> values)
    {
        var result = new List<DataCondition>();
        foreach (var filter in filters)
        {
            var value = filter.Value ?? mask.FilterValue(filter.Field, values);
            if (value is null) continue;
            if (value.Length == 0) return null;
            result.Add(new DataCondition(filter.Column, value));
        }
        return result;
    }

    /// <summary>Spalten, die ein Eintrag in Felder dieser Vorlage einträgt; feste Felder und solche aus Datensätzen bleiben, wie sie sind.</summary>
    private static IReadOnlyList<(string Column, MaskField Target)> Fills(Mask mask, WebAppLookup lookup) =>
        [.. lookup.Fill.Select(c => (c.Column, Target: mask.Find(c.Field)!)).Where(c => c.Target is { Locked: false, FromRecord: false }).DistinctBy(c => c.Target.Name)];

    /// <summary>Zeilen mit genau dieser Schreibweise; gibt es keine, die Treffer ohne Rücksicht auf Groß- und Kleinschreibung.</summary>
    private static IReadOnlyList<IReadOnlyList<string?>> Spelled(IReadOnlyList<IReadOnlyList<string?>> rows, string value) => rows.Any(r => r[0] == value) ? [.. rows.Where(r => r[0] == value)] : rows;

    private static string Joined(IEnumerable<string?> cells) => string.Join('\u001f', cells.Select(c => c ?? "\u0000"));

    /// <summary>
    /// Merkmal einer Zeile, an dem der Server sie beim Drucken wiedererkennt. Mit einem Schlüssel gebildet: Aus einem gewöhnlichen Hash ließen sich kurze
    /// Werte verborgener Felder zurückrechnen.
    /// </summary>
    private string Token(WebAppLookup lookup, IReadOnlyList<(string Column, MaskField Target)> fills, string? value, IEnumerable<string?> cells) => Convert.ToHexStringLower(
        HMACSHA256.HashData(_rowKey, Encoding.UTF8.GetBytes(Joined([lookup.ConnectionId, lookup.Table, lookup.Column, .. fills.Select(f => f.Column), value, .. cells]))))[..32];

    // ---- Datensätze ----

    /// <summary>Bedingungen für Datensätze: die eingerichteten und jeder feste Wert, den ein Satz sonst überschreiben würde.</summary>
    private static IReadOnlyList<DataCondition>? RecordConditions(Mask mask, WebAppRecords records, IReadOnlyDictionary<string, string> values) =>
        Conditions(mask, [.. records.Filters, .. records.Fields.Where(c => mask.App.Values.GetValueOrDefault(c.Field)?.Locked == true).Select(c => new WebAppFilter(c.Column, c.Field))], values);

    /// <summary>Spalten, die der Bediener sieht; ohne Auswahl der Schlüssel und die ersten, die Felder füllen.</summary>
    public static IReadOnlyList<string> ShownColumns(WebAppRecords records) => records.Columns.Count > 0 ? records.Columns : [records.KeyColumn, .. records.Fields.Select(f => f.Column).Where(c => !string.Equals(c, records.KeyColumn, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).Take(5)];

    /// <summary>
    /// Stückzahl aus einer Spalte, abgerundet; ohne lesbare Zahl <paramref name="fallback"/>. Nicht auf die Höchstzahl gekürzt: Weniger Etiketten als
    /// verlangt fielen niemandem auf, die Meldung schon.
    /// </summary>
    private static int QuantityOf(string? text, int fallback) =>
        decimal.TryParse(text?.Replace(',', '.'), NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite | NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
            ? (int)Math.Clamp(Math.Floor(number), 0, 1_000_000) : fallback;

    private static IReadOnlyList<(string Key, int Quantity)> Picks(IReadOnlyList<RunPick>? records, WebAppOptions options, Validation v)
    {
        var picks = (records ?? []).Where(r => !string.IsNullOrEmpty(r.Key)).DistinctBy(r => r.Key).Select(r => (Key: r.Key!, Quantity: r.Quantity ?? 1)).ToList();
        if (picks.Count == 0) v.Add("records", "webapps.recordRequired");
        else if (picks.Count > MaxPicks) v.Add("records", "common.tooMany", ("max", MaxPicks));
        else if (options.AskQuantity && picks.Any(p => p.Quantity < 1 || p.Quantity > options.MaxLabels)) v.Add("records", "common.range", ("min", 1), ("max", options.MaxLabels));
        return picks;
    }

    /// <summary>Gewählter Satz mit seinen Werten und der Zahl seiner Etiketten.</summary>
    private sealed record Chosen(IReadOnlyDictionary<string, string> Values, int Quantity);

    /// <summary>
    /// Liest die gewählten Sätze neu: Gedruckt wird, was jetzt in der Datenquelle steht, nicht, was die Seite einmal gezeigt hat. Fragt die Anwendung nicht
    /// nach der Stückzahl, kommt auch sie von dort.
    /// </summary>
    private async Task<IReadOnlyList<Chosen>> ChosenAsync(Mask mask, IReadOnlyList<(string Key, int Quantity)> picks, IReadOnlyDictionary<string, string> values, WebAppOptions options, CancellationToken ct)
    {
        var records = mask.Records!;
        if (RecordConditions(mask, records, values) is not { } where) throw new Validation().Add("records", "webapps.recordsFilterMissing").ToException();
        var rows = await RowsAsync(mask, records, where, [.. picks.Select(p => p.Key)], ct);
        var gone = picks.Where(p => !rows.ContainsKey(p.Key)).Select(p => p.Key).ToList();
        if (gone.Count > 0) throw WebAppsErrors.RecordsGone.With(("keys", gone.Take(10).ToList()), ("count", gone.Count));
        if (picks.FirstOrDefault(p => rows[p.Key].Count > 1) is { Key: { } twice }) throw new Validation().Add("records", "webapps.recordAmbiguous", ("key", twice)).ToException();
        foreach (var field in mask.Fields.Where(f => f is { FromRecord: true, Required: true }))
        {
            if (picks.FirstOrDefault(p => string.IsNullOrEmpty(rows[p.Key][0].Values.GetValueOrDefault(field.Name))) is { Key: { } key }) throw new Validation().Add("records", "webapps.recordIncomplete", ("key", key), ("name", field.Field.Label)).ToException();
        }
        var chosen = picks.Select(p => rows[p.Key][0] with { Quantity = options.AskQuantity ? p.Quantity : rows[p.Key][0].Quantity }).ToList();
        if (chosen.FindIndex(c => c.Quantity == 0) is >= 0 and var none) throw new Validation().Add("records", "webapps.recordWithoutQuantity", ("key", picks[none].Key)).ToException();
        return chosen;
    }

    /// <summary>Sätze zu Schlüsseln; mehr als einer, wenn die Schlüsselspalte nicht eindeutig ist und die Zeilen Verschiedenes drucken würden.</summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<Chosen>>> RowsAsync(Mask mask, WebAppRecords records, IReadOnlyList<DataCondition> where, IReadOnlyList<string> keys, CancellationToken ct)
    {
        var columns = records.Fields.Select(c => (c.Column, Target: mask.Find(c.Field)!)).Where(c => c.Target is { FromRecord: true }).DistinctBy(c => c.Target.Name).ToList();
        var options = mask.App.Definition.Options;
        var quantity = options.AskQuantity ? null : records.QuantityColumn;
        var result = new Dictionary<string, IReadOnlyList<Chosen>>(StringComparer.Ordinal);
        foreach (var batch in keys.Chunk(200))
        {
            var rows = await Connections.ReadAsync(records.ConnectionId, new DataQuery
            {
                Table = records.Table, Columns = [records.KeyColumn, .. columns.Select(c => c.Column), .. quantity is null ? [] : new[] { quantity }], Where = where, OneOf = new DataKeys(records.KeyColumn, batch), Distinct = true,
                Limit = DataQuery.MaxLimit,
            }, ct);
            foreach (var group in rows.Rows.Where(r => !string.IsNullOrEmpty(r[0])).GroupBy(r => r[0]!, StringComparer.Ordinal))
            {
                result[group.Key] = [.. group.Select(row => new Chosen(columns.Select((c, i) => (c.Target.Name, Value: row[i + 1] ?? "")).ToDictionary(c => c.Name, c => c.Value, StringComparer.OrdinalIgnoreCase),
                    QuantityOf(quantity is null ? null : row[^1], options.Quantity)))];
            }
        }
        return result;
    }

    // ---- Drucker und Aufträge ----

    /// <summary>Drucker am Platz, zuletzt hier benutzter, Vorgabe der Anwendung, sonst der einzige.</summary>
    private async Task<string?> PreferredAsync(OpenWebApp app, IReadOnlyList<PrintTarget> targets, CancellationToken ct)
    {
        var ids = targets.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        if (app.StationPrinterIds.FirstOrDefault(ids.Contains) is { } here) return here;
        var last = (await forms.OwnJobsAsync(app.Access, OriginKind, app.App.Id, clock.Now.AddDays(-90), 1, ct)).Select(j => j.RequestedPrinterId).FirstOrDefault();
        if (last is not null && ids.Contains(last)) return last;
        return app.Definition.Printers.DefaultId is { } preset && ids.Contains(preset) ? preset : targets.Count == 1 ? targets[0].Id : null;
    }

    private static string? PrinterOf(OpenWebApp app, string? id, Validation v)
    {
        if (string.IsNullOrEmpty(id))
        {
            if (app.Printers.Count == 1) return app.Printers[0].Id;
            v.Add("printer", app.Printers.Count == 0 ? "webapps.noPrinter" : "common.required");
        }
        else if (app.Printer(id) is null)
        {
            v.Add("printer", "webapps.printerNotOffered");
        }
        return id;
    }

    private async Task<(PrintJobInfo Job, string RequestedPrinterId)> OwnAsync(OpenWebApp app, string jobId, CancellationToken ct)
    {
        var found = (await forms.OwnJobsAsync(app.Access, OriginKind, app.App.Id, clock.Now - JobAge, 1, ct, jobId)).FirstOrDefault();
        return found.Job is null ? throw CommonErrors.NotFound.Error() : found;
    }

    private static RunJob Map(OpenWebApp app, PrintJobInfo job, string requested) => new()
    {
        Id = job.Id, State = job.State, Template = job.Template is null ? job.Name : Path.GetFileNameWithoutExtension(job.Template.Name), TemplateId = job.Template?.Id, Printer = app.Printer(requested)?.Name ?? job.Printer.Name,
        Labels = job.Labels, CreatedAt = job.CreatedAt, Error = job.Error,
        CanReprint = app.Definition.Options.Reprint && !PrintJobStates.IsOpen(job.State) && job.Template is { } template && app.Printer(requested) is not null && app.Templates.Any(t => t.Id == template.Id),
    };

    private IDataConnections Connections => connections ?? throw WebAppsErrors.NotOffered.Error();

    private static string TemplateOf(RunInput input) => string.IsNullOrWhiteSpace(input.Template) ? throw new Validation().Add("template", "common.required").ToException() : input.Template;

    private static string FolderOf(LibraryFileRef file) => file.Path.LastIndexOf('/') is > 0 and var end ? file.Path[..end].Trim('/') : "";
}
