// SPDX-License-Identifier: MIT
using System.Globalization;
using System.IO.Compression;
using Plakette.Core.Data;
using Plakette.Core.Data.Databases;
using Plakette.Core.Export;
using Plakette.Core.Extensibility;
using Plakette.Core.Model;
using Plakette.Core.Platform;
using Plakette.Core.Printing;
using Plakette.Core.Printing.Languages;
using Plakette.Core.Production;
using Plakette.Core.Settings;
using Plakette.Core.Zpl;
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Variables;

namespace Setzerei.Core.Printing;

/// <summary>Eingaben eines Auftrags, wie sie für Anzeige und neu erzeugten Nachdruck aufgehoben werden.</summary>
internal sealed record PrintInput
{
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, long> CounterStarts { get; init; } = new Dictionary<string, long>();
    public IReadOnlyList<IReadOnlyDictionary<string, string>>? Records { get; init; }
    public int Quantity { get; init; } = 1;
    public int Copies { get; init; } = 1;

    /// <summary>Alle Werte des ersten Etiketts, auch berechnete und Zähler.</summary>
    public IReadOnlyDictionary<string, string>? First { get; init; }

    /// <summary>Werte der globalen Variablen vor dem Auftrag, damit die Vorschau später dieselben Nummern zeigt.</summary>
    public IReadOnlyDictionary<string, string>? Globals { get; init; }

    /// <summary>Gemerkte Werte der Vorlage vor dem Auftrag, aus demselben Grund.</summary>
    public IReadOnlyDictionary<string, RememberedValue>? Remembered { get; init; }

    /// <summary>Die Menge kam aus einer Datenverbindung.</summary>
    public bool DrivenByData { get; init; }

    /// <summary>Freie Angaben des Aufrufers für den Verlauf.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>Gemerkter Wert einer Vorlage in <c>print_remembered.items</c>.</summary>
/// <param name="Value">Letzte Eingabe bzw. nächster Wert eines Zählers.</param>
/// <param name="Repeat">Stand der Wiederholung.</param>
/// <param name="ResetTime">Zeitpunkt des letzten Auftrags, für das Zurücksetzen mit Datum und Uhrzeit.</param>
/// <param name="Exhausted">Der Zähler hat seine letzte Nummer vergeben: <paramref name="Value"/> ist diese letzte, nicht die nächste.</param>
/// <param name="ResetSource">Kennzeichen des Werts, bei dessen Änderung der Zähler neu beginnt; fehlt in Ständen, die mit Plakette bis 1.6 entstanden.</param>
internal sealed record RememberedState(string Value, int Repeat = 0, DateTimeOffset? ResetTime = null, bool Exhausted = false, string? ResetSource = null)
{
    /// <summary>Wiederholung, mit der Plakette einen verbrauchten Wert meldet: größer als jede Einstellung einer Vorlage.</summary>
    private const int Used = int.MaxValue;

    public static RememberedState Of(RememberedValue value) => value.Repeat == Used
        ? new(value.Value, 0, value.ResetTime, true, value.ResetSource)
        : new(value.Value, value.Repeat, value.ResetTime, false, value.ResetSource);

    public RememberedValue ToValue() => new(Value, Exhausted ? Used : Repeat, ResetTime, ResetSource);
}

/// <summary>Auftrag an <see cref="PrintDataBuilder"/>.</summary>
internal sealed record BuildRequest
{
    public required Actor Actor { get; init; }
    public required GuardedTemplate Template { get; init; }
    public required PrinterInfo Printer { get; init; }
    public required PrintInput Input { get; init; }

    /// <summary>Name für das Etikett.</summary>
    public required string User { get; init; }

    public string? Computer { get; init; }
    public PrintOriginRef? Origin { get; init; }

    /// <summary>
    /// Der Auftrag setzt einen Lauf über Daten fort (Datensätze, Druck-API, Automatik): Hat die Rücksetz-Datenquelle eines Zählers seit dem
    /// letzten Auftrag einen anderen Wert, beginnt er neu. Wer am Bildschirm einzeln druckt, zählt weiter – wie in Plakette.
    /// </summary>
    public bool Follows => Input.Records is not null || Source is PrintSource.Api or PrintSource.Automation;

    /// <summary>
    /// Jemand druckt am Bildschirm: Eine eingegebene Nummer gilt nur für diesen Auftrag. War sie ein Nachdruck früherer Nummern, geht es danach
    /// mit der nächsten unbenutzten weiter. Über Druck-API und Automatik beginnt mit ihr eine neue Reihe – beides wie in Plakette.
    /// </summary>
    public bool StartsOnce => Source is PrintSource.Web or PrintSource.WebApp or PrintSource.Client;

    /// <summary>Weg, auf dem der Auftrag kam.</summary>
    public PrintSource Source { get; init; }

    /// <summary>Nummern verbrauchen. Ohne wird mit den aktuellen Ständen gerechnet und nichts gespeichert.</summary>
    public bool Reserve { get; init; }

    /// <summary>Nur prüfen, keine Druckdaten erzeugen.</summary>
    public bool CheckOnly { get; init; }

    /// <summary>Werte jedes Etiketts für den Verlauf mitschreiben.</summary>
    public bool Record { get; init; }
}

/// <summary>Fertige Druckdaten.</summary>
internal sealed record BuiltData(byte[] Bytes, PrinterLanguage Language, PrinterLanguage LabelLanguage, int Quantity, int Labels, IReadOnlyList<string> Warnings, PrintInput Input)
{
    /// <summary>Verschiedene Etiketten mit ihren Werten, wenn <see cref="BuildRequest.Record"/> gesetzt war.</summary>
    public IReadOnlyList<PrintedLabel> Printed { get; init; } = [];

    /// <summary>Material laut Vorlage.</summary>
    public PrintMaterial? Material { get; init; }
}

/// <summary>Dateien, die statt eines Drucks entstehen.</summary>
internal enum PrintFileKind
{
    /// <summary>Ein PDF, je Etikett eine Seite.</summary>
    Pdf,

    /// <summary>Ein PNG, bei mehreren Etiketten je Etikett eines in einem ZIP.</summary>
    Png,
}

/// <summary>Gezeichnete Etiketten.</summary>
/// <param name="Bytes">Inhalt der Datei.</param>
/// <param name="Labels">Etiketten mit Kopien.</param>
internal sealed record BuiltFile(byte[] Bytes, int Labels);

/// <summary>
/// Macht aus Vorlage und Werten Druckdaten über Plakette. Benutzer, Rechner, Uhr und Einstellungen gelten je Auftrag, nie für den Prozess.
/// Die Rechenarbeit ist auf die Zahl der Kerne begrenzt und hat eine Frist; Nummern werden erst reserviert, wenn alles geprüft ist.
/// </summary>
internal sealed class PrintDataBuilder(Db db, ISettings settings, Clock clock, IGlobalVariables? globals = null)
{
    /// <summary>So viele Fehler werden höchstens gemeldet.</summary>
    public const int MaxErrors = 50;

    /// <summary>Bis zu so vielen Etiketten je Datensatz liegen Fehlermeldungen in allen Sprachen vor.</summary>
    private const int MaxTranslatedLabels = 1000;

    /// <summary>So viele Etiketten passen höchstens in ein PDF.</summary>
    public const int MaxPdfLabels = 1000;

    /// <summary>So viele Etiketten gibt es höchstens auf einmal als Bild.</summary>
    public const int MaxPngLabels = 500;

    /// <summary>Bildpunkte eines Etiketts als Bild: Beim Zeichnen belegt jeder vier Byte.</summary>
    public const long MaxPngPixels = 60_000_000;

    /// <summary>Bildpunkte aller Etiketten eines Vorgangs zusammen; begrenzt die Rechenzeit.</summary>
    public const long MaxPngPixelsTotal = 1_500_000_000;

    /// <summary>Größe aller Bilder eines Vorgangs in Byte.</summary>
    public const long MaxPngBytes = 64L * 1024 * 1024;

    private static readonly IReadOnlyDictionary<string, long> NoStarts = new Dictionary<string, long>();
    private static readonly IReadOnlyDictionary<string, GlobalVariable> NoGlobals = new Dictionary<string, GlobalVariable>(StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlyDictionary<string, RememberedState> NothingRemembered = new Dictionary<string, RememberedState>(StringComparer.OrdinalIgnoreCase);

    private readonly AccountSlots _gate = new(Math.Max(2, Environment.ProcessorCount));

    /// <summary>Prüft, reserviert und erzeugt.</summary>
    public async Task<BuiltData> BuildAsync(BuildRequest request, CancellationToken ct)
    {
        var document = request.Template.Document;
        // Einstellungen des Druckers ersetzen die der Vorlage; das Dokument ist die eigene Kopie dieses Vorgangs.
        if (request.Printer.Settings is { } own) foreach (var label in document.Labels.Where(l => l.Setup is not null)) own.ApplyTo(label.Setup);
        if (PrinterLanguages.Conflict(document, request.Printer.Definition) is { } conflict) throw Invalid("printer", conflict);
        var (run, zone, known, remembered) = await OpenAsync(request, ct);

        // Erst alles mit den aktuellen Ständen durchrechnen: Was scheitern kann, scheitert, bevor eine Nummer verbraucht ist.
        var check = await ComputeAsync(request.Actor, request.Template.Limits, token =>
        {
            run.Load(token);
            var pass = run.Pass(known, Localize(remembered, zone), validate: true, render: false, token);
            pass.ThrowIfInvalid();
            return Task.FromResult(pass);
        }, ct);
        if (!request.CheckOnly && request.Reserve && (check.Globals.Count > 0 || check.Remembered.Count > 0))
        {
            (known, remembered) = await ReserveAsync(request, run, [.. check.Globals.Keys], known, zone, ct);
        }
        if (request.CheckOnly) return run.Result([], check);
        var printed = request.Record ? new List<PrintedLabel>() : null;
        var final = await ComputeAsync(request.Actor, request.Template.Limits, token => Task.FromResult(run.Pass(known, Localize(remembered, zone), validate: false, render: true, token, printed: printed)), ct);
        var built = run.Result(final.Bytes!, final) with { Printed = printed ?? [], Material = MaterialOf(document) };
        return built with
        {
            Input = built.Input with
            {
                Globals = known.Count == 0 ? null : known.ToDictionary(k => k.Key, k => k.Value.Value),
                Remembered = remembered.Count == 0 ? null : run.Before(remembered),
            },
        };
    }

    /// <summary>
    /// Zeichnet alle Etiketten in eine Datei: als PDF je Etikett eine Seite in Etikettengröße, als PNG das Druckraster, bei mehreren Etiketten
    /// je Etikett ein Bild in einem ZIP. Gerechnet wird mit den aktuellen Ständen, keine Nummer wird verbraucht.
    /// </summary>
    /// <param name="request">Vorlage und Werte.</param>
    /// <param name="kind">PDF oder PNG.</param>
    /// <param name="dpi">Auflösung der Bilder; ohne Angabe die der Vorlage.</param>
    /// <param name="name">Name der Bilder im ZIP, ohne Nummer und Endung.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<BuiltFile> BuildFileAsync(BuildRequest request, PrintFileKind kind, int? dpi, string name, CancellationToken ct)
    {
        var (run, zone, known, remembered) = await OpenAsync(request, ct);
        var limits = request.Template.Limits;
        var view = LabelExport.View(request.Template.Document, 0, kind == PrintFileKind.Png ? dpi : null);
        return await ComputeAsync(request.Actor, limits, token =>
        {
            run.Load(token);
            CheckSize(run, view, kind, request.Input.Copies);
            var labels = new List<ExportLabel>();
            run.Pass(known, Localize(remembered, zone), validate: true, render: false, token, labels).ThrowIfInvalid();
            return Task.FromResult(new BuiltFile(Draw(view, kind, name, labels, limits, token), labels.Count));
        }, ct);
    }

    /// <summary>Lehnt zu viele oder zu große Etiketten ab, bevor etwas gezeichnet ist.</summary>
    private static void CheckSize(Run run, LabelDocument view, PrintFileKind kind, int copies)
    {
        var count = (long)run.Quantity * copies;
        if (kind == PrintFileKind.Pdf)
        {
            if (count > MaxPdfLabels) throw new Validation().Add("quantity", "printing.tooManyPdfLabels", ("max", MaxPdfLabels)).ToException();
            return;
        }
        if (count > MaxPngLabels) throw new Validation().Add("quantity", "printing.tooManyPngLabels", ("max", MaxPngLabels)).ToException();
        var setup = view.Setup;
        var height = Math.Max(setup.HeightMm, setup.VariableLength is { } variable ? variable.MaxHeightMm ?? LabelSetup.MaxHeightMm : 0);
        var pixels = Units.ToDots(setup.WidthMm, setup.Dpi) * Units.ToDots(height, setup.Dpi);
        if (pixels > MaxPngPixels) throw new Validation().Add("dpi", "printing.pngTooLarge", ("max", MaxPngPixels / 1_000_000)).ToException();
        if (pixels * run.Quantity > MaxPngPixelsTotal) throw new Validation().Add("quantity", "printing.pngTooLargeTotal", ("max", MaxPngPixelsTotal / 1_000_000)).ToException();
    }

    /// <summary>Zeichnet die Etiketten; nur innerhalb von <see cref="ComputeAsync"/> aufrufen.</summary>
    private static byte[] Draw(LabelDocument view, PrintFileKind kind, string name, IReadOnlyList<ExportLabel> labels, TemplateLimits limits, CancellationToken ct)
    {
        using var local = PrintGate.UseSettings(() => new PlaketteSettings(), local: true);
        var max = kind == PrintFileKind.Png ? Math.Min(MaxPngBytes, limits.MaxOutputBytes) : limits.MaxOutputBytes;
        using var output = new MemoryStream();
        try
        {
            if (kind == PrintFileKind.Pdf) new PdfExporter().Export(view, output, new ExportOptions { Labels = labels }, ct);
            else if (labels.Count == 1) output.Write(Picture(labels[0]));
            else
            {
                using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
                byte[] picture = [];
                for (var i = 0; i < labels.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (i == 0 || !ReferenceEquals(labels[i], labels[i - 1])) picture = Picture(labels[i]); // Kopien sehen gleich aus
                    // PNG ist schon gepackt
                    using var entry = zip.CreateEntry($"{name}-{(i + 1).ToString("D4", CultureInfo.InvariantCulture)}.png", CompressionLevel.NoCompression).Open();
                    entry.Write(picture);
                    CheckLength();
                }
            }
        }
        catch (LabelExportException e)
        {
            throw Invalid("template", e.Message);
        }
        CheckLength();
        return output.ToArray();

        byte[] Picture(ExportLabel label)
        {
            using var picture = new MemoryStream();
            new PngExporter().Export(view, picture, new ExportOptions { Labels = [label] }, ct);
            return picture.ToArray();
        }

        void CheckLength()
        {
            if (output.Length > max) throw PrintingErrors.TooLarge.With(("megabytes", max / (1024 * 1024)));
        }
    }

    /// <summary>Uhr, Sprache und die aktuellen Stände für einen Auftrag.</summary>
    private async Task<(Run Run, TimeZoneInfo Zone, IReadOnlyDictionary<string, GlobalVariable> Globals, IReadOnlyDictionary<string, RememberedState> Remembered)> OpenAsync(BuildRequest request, CancellationToken ct)
    {
        var general = await settings.GetAsync<GeneralSettings>(ct);
        var zone = general.Zone();
        var run = new Run(request, new FixedClock(TimeZoneInfo.ConvertTime(clock.Now, zone)), general.LabelCulture());
        var names = request.Template.Document.Variables.OfType<GlobalVariableReference>()
            .Select(Run.GlobalName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var known = names.Count == 0 || globals is null ? NoGlobals : await globals.ReadAsync(names, ct);
        var remembered = run.Remembers ? await RememberedAsync(request.Template.Source.File.Id, ct) : NothingRemembered;
        return (run, zone, known, remembered);
    }

    /// <summary>Größe und Lagernummer aus der Vorlage; bei Endlosmaterial und wechselnder Länge ohne Höhe.</summary>
    private static PrintMaterial? MaterialOf(LabelDocument document) => document.PrimaryLabel is { Setup: { } setup } label
        ? new PrintMaterial(setup.WidthMm, setup.Media == MediaType.Continuous || setup.VariableLength is not null ? null : setup.HeightMm, string.IsNullOrWhiteSpace(label.StockName) ? null : label.StockName.Trim())
        : null;

    /// <summary>
    /// Gemerkte Werte einer Vorlage für Vorgaben und Vorschau, Zeiten in der Zeitzone des Servers. Mit <paramref name="follows"/> beginnt ein
    /// Zähler neu, dessen Rücksetz-Datenquelle seit dem letzten Auftrag einen anderen Wert hat (siehe <see cref="BuildRequest.Follows"/>).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, RememberedValue>> RememberedValuesAsync(string fileId, CancellationToken ct, bool follows = false)
    {
        var zone = (await settings.GetAsync<GeneralSettings>(ct)).Zone();
        return Values(Localize(await RememberedAsync(fileId, ct), zone), follows);
    }

    private static Dictionary<string, RememberedValue> Values(IReadOnlyDictionary<string, RememberedState> states, bool follows) =>
        states.ToDictionary(v => v.Key, v => (follows ? v.Value : v.Value with { ResetSource = null }).ToValue(), StringComparer.OrdinalIgnoreCase);

    private async Task<IReadOnlyDictionary<string, RememberedState>> RememberedAsync(string fileId, CancellationToken ct) =>
        ReadItems(await db.ReadAsync(r => r.ScalarAsync<string>("SELECT items FROM print_remembered WHERE file_id = @fileId", new { fileId }), ct));

    /// <summary>
    /// Reserviert globale Zähler und schreibt gemerkte Werte in einer Transaktion fort. Danach sind die Nummern verbraucht, auch wenn der
    /// Auftrag noch scheitert: Lücken sind erlaubt, Doppelte nicht.
    /// </summary>
    private async Task<(IReadOnlyDictionary<string, GlobalVariable> Globals, IReadOnlyDictionary<string, RememberedState> Remembered)> ReserveAsync(
        BuildRequest request, Run run, IReadOnlyList<string> counters, IReadOnlyDictionary<string, GlobalVariable> known, TimeZoneInfo zone, CancellationToken ct)
    {
        var fileId = request.Template.Source.File.Id;
        return await db.WriteAsync(async tx =>
        {
            var remembered = NothingRemembered;
            if (run.Remembers)
            {
                // Die Zeile sperrt gleichzeitige Aufträge derselben Vorlage, auch wenn es sie noch nicht gab.
                await tx.ExecuteAsync(
                    "INSERT INTO print_remembered (file_id, items, updated_at) VALUES (@fileId, '{}', @now) ON CONFLICT (file_id) DO UPDATE SET updated_at = excluded.updated_at",
                    new { fileId, now = clock.UnixMs });
                remembered = ReadItems(await tx.ScalarAsync<string>("SELECT items FROM print_remembered WHERE file_id = @fileId", new { fileId }));
            }
            var local = Localize(remembered, zone);
            var before = known;
            if (counters.Count > 0 && globals is not null)
            {
                var reservation = await globals.ReserveAsync(tx, request.Actor, counters, current => run.Pass(Merge(known, current), local, validate: false, render: false, tx.Ct).Globals);
                before = Merge(known, reservation.Before);
            }
            if (run.Remembers)
            {
                var after = run.Pass(before, local, validate: false, render: false, tx.Ct).Remembered;
                await tx.ExecuteAsync("UPDATE print_remembered SET items = @items WHERE file_id = @fileId", new { fileId, items = SetzereiJson.Write(Merge(remembered, after)) });
            }
            return (before, remembered);
        }, ct);
    }

    /// <summary>Rechenarbeit auf einem eigenen Faden, begrenzt in Zahl (auch je Konto) und Dauer.</summary>
    private async Task<T> ComputeAsync<T>(Actor actor, TemplateLimits limits, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        var slot = await _gate.EnterAsync(actor, Timeout.InfiniteTimeSpan, ct);
        var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(limits.MaxDuration);
        // Der Platz wird erst frei, wenn die Arbeit wirklich endet – auch wenn der Aufrufer schon nicht mehr wartet.
        var task = Task.Run(async () =>
        {
            try
            {
                return await work(limit.Token);
            }
            finally
            {
                slot!.Dispose();
            }
        }, CancellationToken.None);
        try
        {
            return await task.WaitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw PrintingErrors.TooSlow.With(("seconds", (int)limits.MaxDuration.TotalSeconds));
        }
        finally
        {
            _ = task.ContinueWith(t =>
            {
                _ = t.Exception; // beobachtet; gemeldet hat ihn schon der Aufrufer
                limit.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>422 mit einem Text aus Plakette an einem Feld.</summary>
    internal static ApiException Invalid(string field, string message) => new Validation().Add(field, "printing.data", ("message", message)).ToException();

    private static IReadOnlyDictionary<string, RememberedState> ReadItems(string? json) =>
        new Dictionary<string, RememberedState>(SetzereiJson.Read<Dictionary<string, RememberedState>>(json) ?? [], StringComparer.OrdinalIgnoreCase);

    /// <summary>Zeiten stehen in UTC in der Datenbank; Rücksetzen „bei neuem Tag“ rechnet mit dem Tag des Servers.</summary>
    private static IReadOnlyDictionary<string, RememberedState> Localize(IReadOnlyDictionary<string, RememberedState> values, TimeZoneInfo zone) =>
        values.Count == 0 ? values : values.ToDictionary(v => v.Key, v => v.Value.ResetTime is { } time ? v.Value with { ResetTime = TimeZoneInfo.ConvertTime(time, zone) } : v.Value, StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyDictionary<string, T> Merge<T>(IReadOnlyDictionary<string, T> old, IReadOnlyDictionary<string, T> current)
    {
        if (current.Count == 0) return old;
        var merged = new Dictionary<string, T>(old, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in current) merged[name] = value;
        return merged;
    }

    /// <summary>Ergebnis eines Durchgangs.</summary>
    private sealed class PassResult
    {
        public Validation Errors { get; } = new();
        public int ErrorCount { get; set; }
        public IReadOnlyDictionary<string, GlobalVariable> Globals { get; set; } = NoGlobals;
        public IReadOnlyDictionary<string, RememberedState> Remembered { get; set; } = NothingRemembered;
        public IReadOnlyDictionary<string, string> First { get; set; } = new Dictionary<string, string>();
        public byte[]? Bytes { get; set; }
        public PrinterLanguage Language { get; set; }

        public void ThrowIfInvalid() => Errors.ThrowIfInvalid();
    }

    /// <summary>Ein Datensatz des Auftrags mit eigener Menge.</summary>
    private sealed record Segment(int Index, Dictionary<string, string> Prompts, Dictionary<string, long> Starts, DatabaseJob? Databases, int Quantity);

    /// <summary>Ein Auftrag über mehrere Durchgänge; hält das Dokument und die geladenen Datensätze.</summary>
    private sealed class Run
    {
        private readonly BuildRequest _request;
        private readonly IClock _clock;
        private readonly LabelDocument _document;
        private readonly DataContext _context;
        private readonly HashSet<string> _remembered;
        private readonly HashSet<string> _counters;
        private List<Segment> _segments = [];

        public Run(BuildRequest request, IClock clock, CultureInfo culture)
        {
            _request = request;
            _clock = clock;
            _document = request.Template.Document;
            var variables = _document.Variables.Where(v => v is not null).ToList();
            _remembered = variables.Where(v => v.RememberLastValue).Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _counters = variables.OfType<CounterVariable>().Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Mehrere Datensätze sind ein Auftrag: Zähler laufen über sie weiter. Der Stand wandert als „gemerkter Wert“ von Satz zu Satz.
            if (request.Input.Records is { Count: > 1 }) foreach (var counter in variables.OfType<CounterVariable>()) counter.RememberLastValue = true;
            _context = new DataContext
            {
                LabelFilePath = "/" + request.Template.Source.File.Path,
                PrinterName = request.Printer.Name,
                UserName = request.User,
                SystemUserName = request.User,
                ComputerName = request.Computer ?? "",
                Culture = culture,
                ReadFile = request.Template.ReadFile,
                Values = new Dictionary<SpecialValue, string>
                {
                    [SpecialValue.RemoteIp] = request.Actor.Address ?? "",
                    [SpecialValue.TriggerName] = request.Origin is { Kind: "trigger" } trigger ? trigger.Name : "",
                },
            };
        }

        /// <summary>Die Vorlage merkt sich Werte von Auftrag zu Auftrag.</summary>
        public bool Remembers => _remembered.Count > 0;

        /// <summary>Stände vor dem Auftrag, wie er sie gelesen hat.</summary>
        public IReadOnlyDictionary<string, RememberedValue> Before(IReadOnlyDictionary<string, RememberedState> remembered) => Values(remembered, _request.Follows);

        public int Quantity => _segments.Sum(s => s.Quantity);

        /// <summary>Ordnet Eingaben zu und lädt Datensätze aus Datenverbindungen.</summary>
        public void Load(CancellationToken ct)
        {
            var errors = new Validation();
            var input = _request.Input;
            var records = input.Records;
            var segments = new List<Segment>(records?.Count ?? 1);
            var databases = DatabaseJob.HasDatabases(_document);
            for (var i = 0; i < (records?.Count ?? 1) && errors.Fields.Count < MaxErrors; i++)
            {
                ct.ThrowIfCancellationRequested();
                var prompts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var starts = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                Assign(input.Values, "values.", prompts, starts, errors);
                foreach (var (name, start) in input.CounterStarts)
                {
                    if (Find(name) is CounterVariable { PromptForStart: true }) starts[name] = start;
                    else errors.Add($"counterStarts.{name}", "printing.unknownValue", ("name", name));
                }
                if (records is not null) Assign(records[i], $"records[{i}].", prompts, starts, errors);
                if (!errors.Ok) continue;
                DatabaseJob? data = null;
                var quantity = input.Quantity;
                if (databases)
                {
                    if (_request.Template.Databases is not { } context) throw new Validation().Add("template", "printing.databaseUnavailable").ToException();
                    (data, var timedOut) = LabelDatabases.Load(_document, context, prompts, starts, _clock, ct);
                    ct.ThrowIfCancellationRequested();
                    if (timedOut) throw new Validation().Add("template", "printing.databaseTooSlow").ToException();
                    foreach (var error in data.Errors.Take(MaxErrors)) errors.Add(Field(error, i), "printing.data", ("message", error.Message));
                    if (data.DrivesQuantity) quantity = data.LabelCount;
                    if (data.DrivesQuantity && quantity == 0 && errors.Ok) errors.Add("template", "printing.noRecords");
                }
                segments.Add(new Segment(i, prompts, starts, data, quantity));
            }
            var labels = segments.Sum(s => (long)s.Quantity * input.Copies);
            if (labels > _request.Template.Limits.MaxLabels) errors.Add("quantity", "printing.tooManyLabels", ("max", _request.Template.Limits.MaxLabels));
            errors.ThrowIfInvalid();
            _segments = segments;
        }

        /// <summary>
        /// Rechnet alle Datensätze der Reihe nach durch; Zähler laufen dabei weiter. <paramref name="labels"/> nimmt die Werte jedes Etiketts zum
        /// Zeichnen auf, <paramref name="printed"/> für den Verlauf; dort stehen gleiche, die aufeinander folgen, nur einmal.
        /// </summary>
        public PassResult Pass(IReadOnlyDictionary<string, GlobalVariable> globals, IReadOnlyDictionary<string, RememberedState> remembered, bool validate, bool render, CancellationToken ct,
            List<ExportLabel>? labels = null, List<PrintedLabel>? printed = null)
        {
            var result = new PassResult();
            // Was die Vorlage sich früher merkte und heute nicht mehr, gilt nirgends, auch nicht als Stand zwischen zwei Datensätzen.
            remembered = remembered.Where(v => _remembered.Contains(v.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);
            var changedGlobals = new Dictionary<string, GlobalVariable>(StringComparer.OrdinalIgnoreCase);
            var changedValues = new Dictionary<string, RememberedState>(StringComparer.OrdinalIgnoreCase);
            var parts = new List<byte[]>();
            var size = 0L;
            foreach (var segment in _segments)
            {
                ct.ThrowIfCancellationRequested();
                var first = segment.Index == 0;
                var (prompts, starts) = first ? (segment.Prompts, segment.Starts) : (WithoutCounters(segment.Prompts), NoStarts);
                var state = Merge(globals, changedGlobals);
                var job = new PrintJob(_document, segment.Quantity, _request.Input.Copies, prompts, starts)
                {
                    // Innerhalb des Auftrags gilt der Wechsel der Rücksetz-Datenquelle immer, vom vorigen Auftrag her nur, wenn dieser ihm folgt.
                    Data = _context with { Globals = state, Remembered = Merge(Values(remembered, _request.Follows), changedValues.ToDictionary(v => v.Key, v => v.Value.ToValue(), StringComparer.OrdinalIgnoreCase)) },
                    Databases = segment.Databases,
                };
                var engine = LabelDataEngine.ForJob(job, _clock);
                ThrowIfExhausted(job, engine, state, Merge(remembered, changedValues));
                if (validate)
                {
                    var found = engine.Validate(segment.Quantity);
                    var inOther = found.Count == 0 ? [] : Translations(engine, segment.Quantity, found, ct);
                    for (var i = 0; i < found.Count; i++)
                    {
                        if (result.ErrorCount++ >= MaxErrors) break;
                        var at = i;
                        (string, object?)[] args = inOther.Count == 0 ? [("message", found[i].Message)]
                            : [("message", found[i].Message), (LocalizedText.ByLanguage, inOther.ToDictionary(l => l.Key, l => new Dictionary<string, string> { ["message"] = l.Value[at] }))];
                        result.Errors.Add(Field(found[i], segment.Index), "printing.data", args);
                    }
                    if (result.ErrorCount >= MaxErrors) break;
                }
                if (first) result.First = Named(engine.Resolve(0));
                for (var i = 0; labels is not null && result.ErrorCount == 0 && i < segment.Quantity; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    labels.AddRange(Enumerable.Repeat(new ExportLabel(0, engine.Resolve(i)), _request.Input.Copies));
                }
                for (var i = 0; printed is not null && i < segment.Quantity; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var values = Named(engine.Resolve(i));
                    int? record = _request.Input.Records is null ? null : segment.Index + 1;
                    if (printed is [.., var last] && last.Record == record && Same(last.Values, values)) printed[^1] = last with { Quantity = last.Quantity + _request.Input.Copies };
                    else printed.Add(new PrintedLabel { Quantity = _request.Input.Copies, Record = record, Values = values });
                }
                if (result.ErrorCount > 0) continue; // was danach käme, folgt nur aus dem Fehler
                // Nur Zähler, die auf dem Etikett stehen, haben Nummern vergeben; andere fehlen hier.
                var after = engine.Finish(segment.Quantity);
                foreach (var name in after.Remembered.Keys.Where(_counters.Contains).Concat(References(after.Globals)))
                {
                    if (engine.Preview(name, segment.Quantity - 1, out _) is null) throw VariablesErrors.CounterTooShort.With(("name", name), ("count", segment.Quantity));
                }
                foreach (var (name, value) in after.Globals) changedGlobals[name] = value;
                foreach (var (name, value) in after.Remembered) changedValues[name] = RememberedState.Of(value);
                if (!render) continue;
                var (bytes, language) = Render(job, ct);
                size += bytes.LongLength;
                if (size > _request.Template.Limits.MaxOutputBytes) throw PrintingErrors.TooLarge.With(("megabytes", _request.Template.Limits.MaxOutputBytes / (1024 * 1024)));
                parts.Add(bytes);
                result.Language = language;
            }
            result.Globals = changedGlobals;
            result.Remembered = changedValues.Where(v => _remembered.Contains(v.Key) && !IsReprint(v.Key, v.Value, globals, remembered)).ToDictionary(StringComparer.OrdinalIgnoreCase);
            if (render) result.Bytes = parts is [var single] ? single : Join(parts, size);
            return result;
        }

        /// <summary>
        /// Hat der Auftrag mit einer eingegebenen Nummer nur frühere noch einmal gedruckt? Dann bleibt der gemerkte Stand, sonst bekämen die
        /// nächsten Etiketten Nummern, die es schon gibt. Dieselbe Regel wie in Plakette (<c>LabelDataEngine.IsReprint</c>, dort nicht öffentlich).
        /// </summary>
        /// <param name="name">Gemerkter Zähler.</param>
        /// <param name="after">Stand nach dem Auftrag.</param>
        /// <param name="globals">Globale Variablen vor dem Auftrag.</param>
        /// <param name="remembered">Stände vor dem Auftrag.</param>
        private bool IsReprint(string name, RememberedState after, IReadOnlyDictionary<string, GlobalVariable> globals, IReadOnlyDictionary<string, RememberedState> remembered)
        {
            if (!_request.StartsOnce || _segments is not [var first, ..] || !(first.Starts.ContainsKey(name) || first.Prompts.ContainsKey(name))) return false;
            if (Find(name) is not CounterVariable counter || !remembered.TryGetValue(name, out var before)) return false;
            // Womit es ohne die Eingabe weiterginge, und womit der Auftrag begann: beides sagt die Daten-Engine, samt Überlauf und neuen Grenzen.
            if (At(WithoutCounters(first.Prompts), NoStarts) is not { } next || At(first.Prompts, first.Starts) is not { } entered) return false;
            // Ein angefangener Stand, der nicht mehr gilt: Datum oder Uhrzeit haben den Zähler neu beginnen lassen, die Eingabe ist der Anfang der neuen Reihe.
            if (!before.Exhausted && before.Repeat < Math.Max(1, counter.RepeatEach) && Order(before.Value, next.Value) is not 0) return false;
            return IsBehind(after.ToValue(), next) && !IsBehind(after.ToValue(), entered);

            RememberedValue? At(IReadOnlyDictionary<string, string> prompts, IReadOnlyDictionary<string, long> starts) => LabelDataEngine.ForJob(new PrintJob(_document, 1, 1, prompts, starts)
            {
                Data = _context with { Globals = globals, Remembered = Values(remembered, _request.Follows) }, Databases = first.Databases,
            }, _clock).Finish(0).Remembered.GetValueOrDefault(name);

            bool IsBehind(RememberedValue value, RememberedValue other) =>
                Order(value.Value, other.Value) is { } order && (order == 0 ? value.Repeat < other.Repeat : order < 0 == counter.Step > 0);

            int? Order(string a, string b) => counter.Mode != CounterMode.Numeric
                ? CounterArithmetic.Compare(a, b, counter.Mode, counter.Mode == CounterMode.CharacterSet ? CharacterSets.Alphabet(counter.Allowed, counter.CustomCharacters) : null)
                : long.TryParse(a, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var x) && long.TryParse(b, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var y) ? x.CompareTo(y) : null;
        }

        /// <summary>
        /// Ein aufgebrauchter Zähler geht hinter seiner letzten Nummer weiter, falls die Vorlage inzwischen mehr zulässt, ein Startwert eingegeben
        /// ist oder er neu beginnt. Sonst ist hier Schluss, statt dieselbe Nummer noch einmal zu vergeben.
        /// </summary>
        private void ThrowIfExhausted(PrintJob job, LabelDataEngine engine, IReadOnlyDictionary<string, GlobalVariable> globals, IReadOnlyDictionary<string, RememberedState> remembered)
        {
            var spent = _counters.Where(c => remembered.TryGetValue(c, out var last) && last.Exhausted)
                .Concat(References(globals.Where(g => g.Value.Kind == GlobalVariableKind.Counter && GlobalCounters.IsExhausted(g.Value)).ToDictionary(StringComparer.OrdinalIgnoreCase))).ToList();
            if (spent.Count == 0) return;
            var counting = engine.Finish(0);
            foreach (var name in spent)
            {
                var global = GlobalName(name);
                if (!(global is null ? counting.Remembered.ContainsKey(name) : counting.Globals.ContainsKey(global))) continue;
                if (engine.Preview(name, 0, out _) is null || (Find(name) is CounterVariable counter && EndedForSameSource(job, engine, counter, remembered[name])))
                    throw VariablesErrors.CounterExhausted.With(("name", global ?? name));
            }
        }

        /// <summary>
        /// Zählt ein Zähler je Wert einer anderen Datenquelle (Kartons je Auftrag), beginnt er in Plakette nach seinem Ende immer von vorn, auch
        /// für denselben Wert. Dann kämen Nummern doppelt; hier beginnt er erst mit einem neuen Wert. Ist der letzte Wert nicht bekannt (Stände
        /// aus der Zeit vor Plakette 1.7), bleibt es beim Ende, wie vorher.
        /// </summary>
        private bool EndedForSameSource(PrintJob job, LabelDataEngine engine, CounterVariable counter, RememberedState last)
        {
            if (string.IsNullOrWhiteSpace(counter.ResetOnChangeOf)) return false;
            if (last.ResetSource is not null && engine.Finish(1).Remembered.TryGetValue(counter.Name, out var now) && now.ResetSource != last.ResetSource) return false;
            var source = counter.ResetOnChangeOf;
            counter.ResetOnChangeOf = null; // eigene Kopie des Dokuments
            try
            {
                return LabelDataEngine.ForJob(job, _clock).Preview(counter.Name, 0, out _) is null;
            }
            finally
            {
                counter.ResetOnChangeOf = source;
            }
        }

        /// <summary>Namen, unter denen die Vorlage globale Variablen benutzt.</summary>
        private IEnumerable<string> References(IReadOnlyDictionary<string, GlobalVariable> globals) => globals.Count == 0 ? []
            : _document.Variables.OfType<GlobalVariableReference>().Where(v => v is { Enabled: true, ValueFrom: null } && globals.ContainsKey(GlobalName(v))).Select(v => v.Name);

        private string? GlobalName(string name) => Find(name) is GlobalVariableReference reference ? GlobalName(reference) : null;

        internal static string GlobalName(GlobalVariableReference reference) => string.IsNullOrWhiteSpace(reference.GlobalName) ? reference.Name : reference.GlobalName.Trim();

        /// <summary>Werte eines Etiketts ohne die Hilfsquellen der Vorlagenprüfung.</summary>
        private IReadOnlyDictionary<string, string> Named(ResolvedLabel label) =>
            _request.Template.HelperNames.Count == 0 ? label.Values : label.Values.Where(v => !_request.Template.HelperNames.Contains(v.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);

        private static bool Same(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b) =>
            a.Count == b.Count && a.All(v => b.TryGetValue(v.Key, out var other) && other == v.Value);

        public BuiltData Result(byte[] bytes, PassResult pass) => new(bytes, bytes.Length > 0 ? pass.Language : PrinterLanguages.Resolve(_document, _request.Printer.Definition), PrinterLanguages.Bound(_document),
            Quantity, Quantity * _request.Input.Copies,
            // Das eingelegte Material vergleicht der Server selbst (MediaFit): mit seinen Toleranzen und nur für den, der den Drucker sehen darf.
            [.. PrinterLanguages.ExpectedWarnings(_document, _request.Printer.Definition with { LoadedMedia = null }).Select(w => w.Message).Distinct()],
            _request.Input with
            {
                Values = Named(_request.Input.Values),
                CounterStarts = Named(_request.Input.CounterStarts),
                Records = _request.Input.Records is { } records ? [.. records.Select(Named)] : null,
                First = pass.First,
                DrivenByData = _segments.Any(s => s.Databases?.DrivesQuantity == true),
            });

        /// <summary>Schreibt Namen wie in der Vorlage, damit Verlauf und Nachdruck sie wiederfinden, gleich wie der Aufrufer sie schrieb.</summary>
        private IReadOnlyDictionary<string, T> Named<T>(IReadOnlyDictionary<string, T> values)
        {
            var result = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in values) result[Find(name)?.Name ?? name] = value;
            return result;
        }

        /// <summary>
        /// Druckdaten mit dem Profil des Druckers, ohne zu senden: Die Sitzung von Plakette bekommt eine Plattform, die nur mitschreibt.
        /// </summary>
        private (byte[] Bytes, PrinterLanguage Language) Render(PrintJob job, CancellationToken ct)
        {
            using var local = PrintGate.UseSettings(() => new PlaketteSettings(), local: true);
            var capture = new Capture();
            var session = new PrintSession(_request.Printer.Definition with { Kind = PrinterKind.System, Address = "capture", CertificateSha256 = null, Members = [] }, _clock, () => capture);
            if (session.Add(job, ct) is { } error) throw Invalid("template", error);
            var language = session.Language ?? PrinterLanguage.Zpl;
            var sent = session.EndAsync(ct).GetAwaiter().GetResult(); // schreibt nur in den Speicher
            return sent.Success && capture.Data is { } data ? (data, language) : throw Invalid("template", sent.Message);
        }

        private void Assign(IReadOnlyDictionary<string, string> values, string prefix, Dictionary<string, string> prompts, Dictionary<string, long> starts, Validation errors)
        {
            foreach (var (name, value) in values)
            {
                switch (Find(name))
                {
                    case PromptVariable:
                        prompts[name] = value;
                        starts.Remove(name);
                        break;
                    case CounterVariable { PromptForStart: true, Mode: CounterMode.Numeric }:
                        if (string.IsNullOrWhiteSpace(value)) break; // ohne Angabe gilt der Startwert der Vorlage
                        if (long.TryParse(value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var start)) starts[name] = start;
                        else errors.Add(prefix + name, "printing.startNotNumeric");
                        break;
                    case CounterVariable { PromptForStart: true }:
                        if (value.Length > TemplateLimits.MaxCounterLength) errors.Add(prefix + name, "common.tooLong", ("max", TemplateLimits.MaxCounterLength));
                        prompts[name] = value;
                        break;
                    default:
                        errors.Add(prefix + name, "printing.unknownValue", ("name", name));
                        break;
                }
            }
        }

        private Variable? Find(string name) => _document.Variables.FirstOrDefault(v => v is not null && string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));

        private Dictionary<string, string> WithoutCounters(Dictionary<string, string> prompts) =>
            _counters.Count == 0 ? prompts : prompts.Where(p => !_counters.Contains(p.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Fehler eines Auftrags, den niemand am Bildschirm abgeschickt hat, liest später jemand in seiner eigenen Sprache. Die Engine liefert nur
        /// fertige Sätze; geprüft wird deshalb noch einmal je Sprache. Sehr große Aufträge behalten den Satz in der Sprache des Servers.
        /// </summary>
        private Dictionary<string, IReadOnlyList<string>> Translations(LabelDataEngine engine, int quantity, IReadOnlyList<DataError> found, CancellationToken ct)
        {
            var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            if (_request.Origin is not { Kind: "trigger" } || quantity > MaxTranslatedLabels) return result;
            var before = CultureInfo.CurrentUICulture;
            try
            {
                foreach (var language in ProductInfo.Languages)
                {
                    ct.ThrowIfCancellationRequested();
                    CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
                    var same = engine.Validate(quantity);
                    if (same.Count == found.Count && same.Zip(found).All(e => e.First.VariableName == e.Second.VariableName)) result[language] = [.. same.Select(e => e.Message)];
                }
            }
            finally
            {
                CultureInfo.CurrentUICulture = before;
            }
            return result;
        }

        private string Field(DataError error, int index)
        {
            if (error.VariableName is not { Length: > 0 } name || Find(name) is not (PromptVariable or CounterVariable { PromptForStart: true })) return "template";
            return _request.Input.Records is { } records && records[index].Keys.Any(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) ? $"records[{index}].{name}" : $"values.{name}";
        }

        private static byte[] Join(List<byte[]> parts, long size)
        {
            var all = new byte[size];
            var offset = 0;
            foreach (var part in parts)
            {
                part.CopyTo(all, offset);
                offset += part.Length;
            }
            return all;
        }
    }

    /// <summary>Plattform, die Druckdaten auffängt statt sendet.</summary>
    private sealed class Capture : IPlatform, IPrinterProvider
    {
        public byte[]? Data { get; private set; }

        public string Name => ProductInfo.Name;

        public IPrinterProvider Printers => this;

        public bool IsSupported => true;

        public string? UnsupportedReason => null;

        public string? DefaultPrinterName => null;

        public IReadOnlyList<SystemPrinter> List() => [];

        public Task SendRawAsync(string queueName, byte[] data, string jobName, CancellationToken ct)
        {
            Data = data;
            return Task.CompletedTask;
        }
    }
}
