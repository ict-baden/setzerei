// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Plakette.Core.Data;
using Plakette.Core.Data.Databases;
using Plakette.Core.Export;
using Plakette.Core.Extensibility;
using Plakette.Core.Model;
using Plakette.Core.Printing;
using Plakette.Core.Rendering;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;
using SkiaSharp;

namespace Setzerei.Core.Library;

/// <summary>Die Uhr des Servers in der eingestellten Zeitzone; ein Vorgang rechnet mit einem Zeitpunkt.</summary>
internal sealed class FixedTime(DateTimeOffset now) : IClock
{
    public DateTimeOffset Now => now;
}

/// <summary>Zeichnet Vorlagen: nur geprüft, mit den Rechten des Handelnden, begrenzt in Zahl und Zeit.</summary>
internal sealed class PreviewRenderer(
    ITemplateGuard guard, ISettings settings, WorkAttempts attempts, Clock clock, ILogger<PreviewRenderer> log, IGlobalVariables? globals = null, IPrinterDirectory? printers = null) : IPreviewRenderer, IMetricSource
{
    /// <summary>Ab dieser Kantenlänge zeigt die Vorschau Fehlerstellen; kleinere Bilder in Listen bleiben ohne Marken.</summary>
    private const int ErrorsFrom = 512;

    private const int MaxValues = 2000;
    private const int MaxValueLength = 100_000;
    private static readonly TimeSpan MaxTime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ShortLife = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LongLife = TimeSpan.FromMinutes(10);

    private readonly ByteCache<PreviewImage> _cache = new(64L * 1024 * 1024);
    private readonly AccountSlots _slots = new(Math.Clamp(Environment.ProcessorCount - 1, 2, 8));
    private long _rendered;
    private long _hits;

    /// <inheritdoc/>
    public Task<PreviewImage> RenderAsync(IAccess access, PreviewRequest request, CancellationToken ct = default) => RenderAsync(access, request, request.Values.Count > 0 && request.Printed is null, ct);

    /// <summary>Wie der Vertrag; ohne <paramref name="strict"/> zeichnet sie auch bei fehlenden oder falschen Werten, was geht.</summary>
    public async Task<PreviewImage> RenderAsync(IAccess access, PreviewRequest request, bool strict, CancellationToken ct)
    {
        CheckValues(request.Values);
        CheckValues(request.Globals ?? new Dictionary<string, string>());
        CheckValues(request.Printed ?? new Dictionary<string, string>());
        var printer = request.PrinterId is null || printers is null ? null : await printers.FindAsync(access, request.PrinterId, PrinterRight.See, ct);
        // Was auch von Rechten abhängt, liegt je Handelndem im Zwischenspeicher.
        var language = (await settings.GetAsync<GeneralSettings>(ct)).DefaultLanguage;
        var shared = KeyOf(request, strict, printer, language, "");
        var own = KeyOf(request, strict, printer, language, access.Actor.Kind + ":" + access.Actor.Id);
        if ((_cache.Get(shared, clock.Now) ?? _cache.Get(own, clock.Now)) is { } known)
        {
            Interlocked.Increment(ref _hits);
            return known;
        }
        var options = new DrawOptions
        {
            Quantity = request.Quantity, Globals = request.Globals, Remembered = request.Remembered, Printed = request.Printed,
            Values = request.Values, LabelIndex = request.LabelIndex, Copy = request.Copy, MaxSize = request.MaxSize, Printer = printer, ShowErrors = request.MaxSize is null or >= ErrorsFrom, Strict = strict,
        };
        var (image, lasting) = await RunAsync(access.Actor, async cancel =>
        {
            using var drawing = await DrawAsync(access, request.Template, options, cancel);
            var png = Encode(drawing.Bitmap);
            return (new PreviewImage(png, drawing.Bitmap.Width, drawing.Bitmap.Height, Convert.ToHexStringLower(SHA256.HashData(png))[..32]), drawing.Lasting);
        }, ct);
        _cache.Set(lasting ? shared : own, image, image.Png.Length + 256, clock.Now + (lasting ? LongLife : ShortLife));
        return image;
    }

    /// <summary>
    /// Rechnet abseits der Anfrage mit begrenzter Gleichzeitigkeit, auch je Konto. Abfragen enden mit der Frist, Zeichnen lässt sich nicht
    /// unterbrechen: Dauert es zu lange, bekommt die Anfrage einen Fehler, der Platz wird aber erst frei, wenn die Rechnung wirklich zu Ende ist.
    /// So bleibt die Last begrenzt.
    /// </summary>
    public async Task<T> RunAsync<T>(Actor actor, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        var slot = await _slots.EnterAsync(actor, MaxTime, ct) ?? throw LibraryErrors.TimedOut.Error();
        var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = Task.Run(async () =>
        {
            try
            {
                return await work(limit.Token);
            }
            finally
            {
                slot.Dispose();
                Interlocked.Increment(ref _rendered);
                limit.Dispose();
            }
        }, CancellationToken.None);
        try
        {
            return await running.WaitAsync(MaxTime, ct);
        }
        catch (TimeoutException)
        {
            Abandon(running, limit);
            log.LogWarning("Eine Vorschau dauerte länger als {Seconds} Sekunden und wurde aufgegeben.", MaxTime.TotalSeconds);
            throw LibraryErrors.TimedOut.Error();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Abandon(running, limit);
            throw;
        }

        static void Abandon(Task task, CancellationTokenSource limit)
        {
            try
            {
                limit.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // gerade fertig geworden
            }
            _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }

    /// <summary>Zeichnet ein Etikett; nur innerhalb von <see cref="RunAsync"/> aufrufen.</summary>
    public Task<Drawing> DrawAsync(IAccess access, TemplateFile template, DrawOptions options, CancellationToken ct) =>
        // Nach einem Neustart fragen offene Seiten dieselben Bilder gleich wieder an.
        attempts.RunSharedAsync($"library.draw:{template.ContentSha256}", () => DrawingAsync(access, template, options, ct), ct);

    private async Task<Drawing> DrawingAsync(IAccess access, TemplateFile template, DrawOptions options, CancellationToken ct)
    {
        using var guarded = await guard.OpenAsync(access, template, TemplateUse.Preview, ct);
        try
        {
            if (options.LabelIndex < 0 || options.LabelIndex >= guarded.Document.Labels.Count) throw CommonErrors.BadRequest.With(("name", "label"));
            if (options.Copy is < 0 or > 1_000_000) throw CommonErrors.BadRequest.With(("name", "copy"));
            var view = LabelExport.View(guarded.Document, options.LabelIndex, options.Printer?.Dpi is { } dpi && Units.SupportedDpi.Contains(dpi) ? dpi : null);
            var quantity = Math.Max(options.Copy + 1, options.Quantity ?? 1);
            var (prompts, counters) = Inputs(view, options);
            var general = await settings.GetAsync<GeneralSettings>(ct);
            // Zahlen, Beträge und Daten im Etikett folgen wie beim Drucken der Sprache des Servers, nicht der des Betrachters.
            var culture = CultureInfo.CurrentCulture = general.LabelCulture();
            var time = options.Time ?? new FixedTime(TimeZoneInfo.ConvertTime(clock.Now, general.Zone()));
            var context = new DataContext
            {
                PrinterName = options.Printer?.Name ?? "", UserName = access.Actor.DisplayName, Globals = await GlobalsAsync(view, options.Globals, ct), Remembered = options.Remembered, ReadFile = guarded.ReadFile, Culture = culture,
                Databases = Databases(guarded, view, prompts, counters, time, options.Strict, ct),
            };
            // Wie beim Drucken: Aus einem Auftrag kennt die Daten-Engine auch die Menge.
            var engine = LabelDataEngine.ForJob(new PrintJob(view, quantity, 1, prompts, counters) { Data = context, Databases = context.Databases }, time);
            if (options.Strict) ThrowIfInvalid(guarded, engine.Validate(options.Copy + 1));
            var label = engine.Resolve(options.Copy);
            if (options.Printed is { } printed) label = Overlay(label, printed);
            ct.ThrowIfCancellationRequested();
            double width = Units.ToDots(view.Setup.WidthMm, view.Setup.Dpi), height = Units.ToDots(view.Setup.HeightMm, view.Setup.Dpi);
            var scale = options.MaxSize is { } size ? Math.Min(1, Math.Clamp(size, 16, 8192) / Math.Max(1, Math.Max(width, height))) : 1;
            if (width * height * scale * scale > options.MaxPixels) throw TemplateGuard.Refusal([new TemplateIssue(TemplateIssueSeverity.Error, "library.issue.tooLarge", new Dictionary<string, object?> { ["label"] = view.PrimaryLabel.Name })]);
            var bitmap = LabelRenderer.Render(view, label, new RenderOptions { Scale = scale, ShowErrors = options.ShowErrors, MonochromeThreshold = scale >= 1 ? LabelExport.PrintThreshold : null });
            return new Drawing(bitmap, !guarded.ReadsOutside && !guarded.Issues.Any(i => TemplateGuard.Environmental.Contains(i.Key)) && IsLasting(view));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InsufficientMemoryException or NotSupportedException or FormatException or IOException or DatabaseException or LabelExportException or OverflowException)
        {
            throw Failed(guarded.CleanMessage(ex.Message));
        }
    }

    /// <summary>PNG eines Bildes.</summary>
    public static byte[] Encode(SKBitmap bitmap)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        return data.ToArray();
    }

    /// <inheritdoc/>
    public Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        writer.Counter("setzerei_library_previews_total", "Rendered previews", Interlocked.Read(ref _rendered))
            .Counter("setzerei_library_preview_cache_hits_total", "Previews served from the cache", Interlocked.Read(ref _hits))
            .Gauge("setzerei_library_preview_cache_bytes", "Memory used by cached previews", _cache.Bytes)
            .Gauge("setzerei_library_preview_free_slots", "Previews that could start right now", _slots.Free);
        return Task.CompletedTask;
    }

    private static ApiException Failed(string message) =>
        TemplateGuard.Refusal([new TemplateIssue(TemplateIssueSeverity.Error, "library.issue.render", new Dictionary<string, object?> { ["detail"] = message })]);

    private static void CheckValues(IReadOnlyDictionary<string, string> values)
    {
        if (values.Count > MaxValues || values.Any(v => v.Value is null || v.Value.Length > MaxValueLength)) throw CommonErrors.BadRequest.With(("name", "values"));
    }

    private static (Dictionary<string, string> Prompts, Dictionary<string, long> Counters) Inputs(LabelDocument view, DrawOptions options)
    {
        var given = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in options.Values) given[name] = value;
        var prompts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var counters = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var variable in LabelDataEngine.PromptedVariables(view))
        {
            if (!given.TryGetValue(variable.Name, out var value))
            {
                // Ohne Eingaben zeigt die Vorschau das Beispiel aus der Vorlage, wenn es keine Vorgabe gibt.
                if (!options.Strict && variable is PromptVariable { DefaultValue: "" } && variable.SampleValue is { Length: > 0 } sample) prompts[variable.Name] = sample;
            }
            else if (variable is not CounterVariable { Mode: CounterMode.Numeric }) prompts[variable.Name] = value;
            else if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var start)) counters[variable.Name] = start;
            else if (value.Length > 0 && options.Printed is null) throw LibraryErrors.TemplateInvalid.ForField($"values.{variable.Name}", "library.valueNotANumber", ("name", variable.Name));
        }
        return (prompts, counters);
    }

    private static DatabaseJob? Databases(GuardedTemplate guarded, LabelDocument view, IReadOnlyDictionary<string, string> prompts, IReadOnlyDictionary<string, long> counters, IClock time, bool strict, CancellationToken ct)
    {
        if (!DatabaseJob.HasDatabases(view)) return null;
        // Fehlt eine Verbindung oder Datei, zeigt der Entwurf die Feldnamen statt gar nichts.
        if (guarded.Databases is null || guarded.Issues.Any(i => i.Severity == TemplateIssueSeverity.Error)) return DatabaseJob.Placeholders(view);
        try
        {
            var (job, timedOut) = LabelDatabases.Load(view, guarded.Databases, prompts, counters, time, ct);
            if (timedOut && strict) throw LibraryErrors.TimedOut.Error();
            return job.Errors.Count == 0 || strict ? job : DatabaseJob.Placeholders(view);
        }
        catch (DatabaseException) when (!strict)
        {
            return DatabaseJob.Placeholders(view);
        }
    }

    /// <summary>Setzt fertige Werte über die berechneten.</summary>
    private static ResolvedLabel Overlay(ResolvedLabel label, IReadOnlyDictionary<string, string> printed)
    {
        var values = new Dictionary<string, string>(label.Values, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in printed) values[name] = value;
        return new ResolvedLabel(values);
    }

    /// <summary>Heutige Stände, überlagert von <paramref name="before"/>.</summary>
    private async Task<IReadOnlyDictionary<string, GlobalVariable>?> GlobalsAsync(LabelDocument view, IReadOnlyDictionary<string, string>? before, CancellationToken ct)
    {
        if (globals is null) return null;
        var names = ContentIntake.GlobalNames(view);
        if (names.Count == 0) return null;
        var known = await globals.ReadAsync(names, ct);
        if (before is null) return known;
        var changed = new Dictionary<string, GlobalVariable>(known, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in before)
        {
            if (!changed.TryGetValue(name, out var variable)) continue;
            variable = variable.Clone();
            (variable.Value, variable.RepeatState, variable.LastTime) = (value, 0, null);
            changed[name] = variable;
        }
        return changed;
    }

    private static void ThrowIfInvalid(GuardedTemplate guarded, IReadOnlyList<DataError> errors)
    {
        if (errors.Count == 0) return;
        var fields = errors.Take(50).GroupBy(e => e.VariableName is { Length: > 0 } name ? $"values.{name}" : "template", StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<FieldError>)[.. g.Select(e => new FieldError("library.valueInvalid", new Dictionary<string, object?> { ["detail"] = guarded.CleanMessage(e.Message) }))], StringComparer.Ordinal);
        throw new ApiException(LibraryErrors.TemplateInvalid.Status, LibraryErrors.TemplateInvalid.Code, LibraryErrors.TemplateInvalid.Key) { Fields = fields };
    }

    /// <summary>Hängt nur von Vorlage und Eingaben ab, nicht von der Uhr oder anderem.</summary>
    private static bool IsLasting(LabelDocument view) => view.Variables.Concat(view.SolutionVariables).All(v => v is ConstantVariable or PromptVariable or CounterVariable);

    private static string KeyOf(PreviewRequest request, bool strict, PrinterInfo? printer, string language, string actor)
    {
        var text = new StringBuilder().Append(request.Template.ContentSha256).Append('|').Append(request.Template.File.FolderId).Append('|').Append(request.Template.Published).Append('|')
            .Append(request.LabelIndex).Append('|').Append(request.Copy).Append('|').Append(request.MaxSize).Append('|').Append(printer?.Dpi).Append('|').Append(printer?.Name).Append('|').Append(actor).Append('|').Append(language).Append('|').Append(strict);
        text.Append('|').Append(request.Quantity);
        Add('\u001E', request.Values);
        Add('\u001D', request.Globals);
        Add('\u001C', request.Remembered?.ToDictionary(v => v.Key, v => $"{v.Value.Value}\u001F{v.Value.Repeat}\u001F{v.Value.ResetTime?.UtcTicks}\u001F{v.Value.ResetSource}"));
        Add('\u001B', request.Printed);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));

        void Add(char mark, IReadOnlyDictionary<string, string>? values)
        {
            if (values is null) return;
            text.Append(mark).Append(values.Count);
            foreach (var (name, value) in values.OrderBy(v => v.Key, StringComparer.Ordinal)) text.Append(mark).Append(name.Length).Append(':').Append(name).Append(value.Length).Append(':').Append(value);
        }
    }
}

/// <summary>Was gezeichnet wird.</summary>
internal sealed record DrawOptions
{
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();
    public int LabelIndex { get; init; }
    public int Copy { get; init; }
    public int? Quantity { get; init; }
    public IReadOnlyDictionary<string, string>? Globals { get; init; }
    public IReadOnlyDictionary<string, RememberedValue>? Remembered { get; init; }
    public IReadOnlyDictionary<string, string>? Printed { get; init; }
    public int? MaxSize { get; init; }
    public PrinterInfo? Printer { get; init; }
    public bool ShowErrors { get; init; }

    /// <summary>Fehlerhafte Werte sind ein Fehler; sonst wird gezeichnet, was geht.</summary>
    public bool Strict { get; init; }

    public long MaxPixels { get; init; } = 60_000_000;

    /// <summary>Fester Zeitpunkt, damit zwei Zeichnungen vergleichbar sind.</summary>
    public IClock? Time { get; init; }
}

/// <summary>Gezeichnetes Etikett.</summary>
/// <param name="Bitmap">Bild.</param>
/// <param name="Lasting">Hängt nur von Vorlage und Eingaben ab.</param>
internal sealed record Drawing(SKBitmap Bitmap, bool Lasting) : IDisposable
{
    public void Dispose() => Bitmap.Dispose();
}
