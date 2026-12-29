// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Plakette.Core.Data;
using Plakette.Core.Format;
using Plakette.Core.Library;
using Plakette.Core.Model;
using Plakette.Core.Rendering;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using SkiaSharp;

namespace Setzerei.Core.Library;

/// <summary>Ein Etikett einer Vorlage.</summary>
public sealed record TemplateLabel(int Index, string Name, double Width, double Height, int Dpi);

/// <summary>Eingabe einer Vorlage beim Druck.</summary>
public sealed record TemplateInput
{
    /// <summary>Name der Variable.</summary>
    public required string Name { get; init; }

    /// <summary>Frage an den Benutzer, sonst der Name.</summary>
    public required string Label { get; init; }

    /// <summary>Beschreibung.</summary>
    public string? Description { get; init; }

    /// <summary><c>text</c>, <c>date</c>, <c>time</c>, <c>number</c>, <c>currency</c>, <c>integer</c>, <c>counter</c>.</summary>
    public required string Type { get; init; }

    /// <summary>Vorgabe; bei Zählern der Startwert.</summary>
    public string Default { get; init; } = "";

    /// <summary>Wert für eine anschauliche Vorschau.</summary>
    public string? Example { get; init; }

    /// <summary>Pflicht.</summary>
    public bool Required { get; init; }

    /// <summary>Auswahl.</summary>
    public IReadOnlyList<string> Choices { get; init; } = [];

    /// <summary>Nur Werte aus der Auswahl.</summary>
    public bool ChoicesOnly { get; init; }

    /// <summary>Längster Wert.</summary>
    public int? MaxLength { get; init; }

    /// <summary>Mehrzeilig.</summary>
    public bool Multiline { get; init; }
}

/// <summary>Vorlage von innen: Etiketten, Eingaben und alle Befunde zum heutigen Stand von Ablage und Datenverbindungen.</summary>
/// <param name="Revision">Untersuchte Revision; <c>working</c> beim eigenen Zwischenstand.</param>
/// <param name="Labels">Etiketten.</param>
/// <param name="Inputs">Eingaben in Reihenfolge der Abfrage, je Name einmal.</param>
/// <param name="Issues">Befunde.</param>
/// <param name="Dependencies">Verweise nach außen.</param>
/// <param name="ExampleFile">Datei mit Beispielwerten neben der Vorlage.</param>
public sealed record TemplateSheet(string Revision, IReadOnlyList<TemplateLabel> Labels, IReadOnlyList<TemplateInput> Inputs, IReadOnlyList<TemplateIssue> Issues, IReadOnlyList<TemplateDependency> Dependencies, string? ExampleFile);

/// <summary>Eine geänderte Eigenschaft.</summary>
/// <param name="Kind"><c>added</c>, <c>removed</c>, <c>changed</c>.</param>
/// <param name="Path">Stelle, lesbar.</param>
/// <param name="Before">Wert vorher.</param>
/// <param name="After">Wert nachher.</param>
public sealed record ComparisonChange(string Kind, string Path, string? Before, string? After);

/// <summary>Bilder zweier Revisionen als PNG in Base64.</summary>
/// <param name="Before">Druckbild vorher.</param>
/// <param name="After">Druckbild nachher.</param>
/// <param name="Difference">Unterschied: rot fehlt nachher, grün ist neu.</param>
/// <param name="Removed">Punkte, die nachher fehlen.</param>
/// <param name="Added">Neue Punkte.</param>
/// <param name="Width">Breite in Druckpunkten.</param>
/// <param name="Height">Höhe in Druckpunkten.</param>
public sealed record ComparisonImages(string? Before, string? After, string? Difference, long Removed, long Added, int Width, int Height);

/// <summary>Vergleich zweier Revisionen.</summary>
/// <param name="From">Ältere Nummer.</param>
/// <param name="To">Neuere Nummer.</param>
/// <param name="Same">Gleicher Inhalt.</param>
/// <param name="Changes">Geänderte Eigenschaften; nur bei Vorlagen.</param>
/// <param name="Truncated">Es gibt mehr Änderungen als geliefert.</param>
/// <param name="Images">Bilder; <c>null</c>, wenn sich eine Seite nicht zeichnen lässt.</param>
/// <param name="ImageProblem">Warum es keine Bilder gibt.</param>
public sealed record RevisionComparison(string From, string To, bool Same, IReadOnlyList<ComparisonChange> Changes, bool Truncated, ComparisonImages? Images, ErrorInfo? ImageProblem);

/// <summary>Vorschau jeder Dateiart, Eingaben einer Vorlage und Vergleich zweier Revisionen.</summary>
internal sealed class InspectionService(Db db, LibraryTrees trees, FileReader reader, LibraryService library, LibraryAssets assets, ITemplateGuard guard, PreviewRenderer renderer, WorkAttempts attempts, Clock clock)
{
    /// <summary>Endung der Datei mit Beispielwerten: <c>Versand.plakette</c> → <c>Versand.example.json</c>.</summary>
    public const string ExampleExtension = ".example.json";

    private const int MaxChanges = 500;
    private const int FontSample = 400;

    /// <summary>Bildpunkte je Zeichnung und für die gemeinsame Fläche beider: hohe schmale neben niedrigen breiten Etiketten wären sonst ein Vielfaches davon.</summary>
    internal const long MaxComparedPixels = 30_000_000;

    private readonly ByteCache<PreviewImage> _images = new(32L * 1024 * 1024);

    /// <summary>Bild einer Datei: Vorlagen mit Werten, Bilder verkleinert, Schriften als Muster. Ohne Werte gelten die Beispiele neben der Vorlage.</summary>
    public async Task<PreviewImage> PreviewAsync(IAccess access, string id, string? revision, PreviewRequest? request, int? maxSize, bool examples, CancellationToken ct = default)
    {
        var (file, row) = await LoadAsync(access, id, revision, ct);
        if (file.FileKind == LibraryFileKind.Template)
        {
            var template = await TemplateAsync(file, row, ct);
            var values = request?.Values ?? new Dictionary<string, string>();
            var strict = values.Count > 0;
            if (examples && values.Count == 0) values = (await ExamplesAsync(access, file, ct)).Values;
            return await renderer.RenderAsync(access, (request ?? new PreviewRequest { Template = template }) with { Template = template, MaxSize = maxSize, Values = values }, strict, ct);
        }
        if (file.FileKind is not (LibraryFileKind.Image or LibraryFileKind.Font) && !file.Name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) throw LibraryErrors.NoPreview.With(("name", file.Name));
        var size = Math.Clamp(maxSize ?? 1024, 16, 2048);
        var key = $"{row.ContentSha256}:{size}";
        if (_images.Get(key) is { } known) return known;
        var content = await library.ContentAsync(row.ContentSha256, ct);
        var image = await renderer.RunAsync(access.Actor, cancel => attempts.RunSharedAsync($"library.draw:{row.ContentSha256}",
            () => Task.FromResult(file.FileKind == LibraryFileKind.Font ? DrawFont(file.Name, content, size) : DrawImage(file.Name, content, size)), cancel), ct);
        _images.Set(key, image, image.Png.Length + 256);
        return image;
    }

    /// <summary>Etiketten, Eingaben, Befunde und Verweise einer Vorlage; <c>working</c> ist der eigene Zwischenstand beim Auschecken.</summary>
    public async Task<TemplateSheet> SheetAsync(IAccess access, string id, string? revision, CancellationToken ct = default)
    {
        var (file, number, sha) = await db.ReadAsync(async r =>
        {
            var found = await FileReader.LoadAsync(r, access, id);
            access.RequireFolder(found.FolderId, FolderRight.Read);
            if (FileService.IsWorking(revision)) return (found, FileService.Working, await FileService.WorkingContentAsync(r, access, found));
            var row = await reader.RevisionAsync(r, access, found, revision);
            return (found, row.Number, row.ContentSha256);
        }, ct);
        if (file.FileKind != LibraryFileKind.Template) throw LibraryErrors.NotATemplate.With(("name", file.Name));
        var content = await library.ContentAsync(sha, ct);
        var report = await guard.InspectAsync(content, file.FolderId, ct);
        if (report.Blocked) return new TemplateSheet(number, [], [], report.Issues, report.Dependencies, null);
        var document = Read(content);
        var examples = await ExamplesAsync(access, file, ct);
        var inputs = document.Labels.SelectMany((_, i) => LabelDataEngine.PromptedVariables(Plakette.Core.Export.LabelExport.View(document, i, null))).DistinctBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .Select(v => Describe(v, examples.Values)).ToList();
        return new TemplateSheet(number, [.. document.Labels.Select((l, i) => new TemplateLabel(i, l.Name, l.Setup.WidthMm, l.Setup.HeightMm, l.Setup.Dpi))], inputs, report.Issues, report.Dependencies, examples.File);
    }

    /// <summary>Vergleicht zwei Revisionen: Liste der geänderten Eigenschaften und Druckbilder. <paramref name="other"/>: Datei von <paramref name="to"/>, sonst dieselbe.</summary>
    public async Task<RevisionComparison> CompareAsync(IAccess access, string id, string? from, string? to, int label, string? other = null, CancellationToken ct = default)
    {
        other ??= id;
        var ((file, before), (second, after)) = (await LoadAsync(access, id, from, ct), await LoadAsync(access, other, to, ct));
        if (file.FileKind != second.FileKind) throw LibraryErrors.NotATemplate.With(("name", file.FileKind == LibraryFileKind.Template ? second.Name : file.Name));
        var same = before.ContentSha256 == after.ContentSha256;
        if (file.FileKind == LibraryFileKind.Image)
        {
            var (a, b) = (await PreviewAsync(access, id, before.Id, null, 1024, false, ct), await PreviewAsync(access, other, after.Id, null, 1024, false, ct));
            return new RevisionComparison(before.Number, after.Number, same, [], false, new ComparisonImages(Convert.ToBase64String(a.Png), Convert.ToBase64String(b.Png), null, 0, 0, Math.Max(a.Width, b.Width), Math.Max(a.Height, b.Height)), null);
        }
        if (file.FileKind != LibraryFileKind.Template) return new RevisionComparison(before.Number, after.Number, same, [], false, null, null);
        var (old, current) = (await TemplateAsync(file, before, ct), await TemplateAsync(second, after, ct));
        var changes = LabelDiff.Properties(Read(old.Content), Read(current.Content));
        var (images, problem) = await ImagesAsync(access, old, current, label, ct);
        return new RevisionComparison(before.Number, after.Number, same, [.. changes.Take(MaxChanges).Select(c => new ComparisonChange(EnumText.Of(c.Kind), c.Path, c.Before, c.After))], changes.Count > MaxChanges, images, problem);
    }

    private async Task<(ComparisonImages? Images, ErrorInfo? Problem)> ImagesAsync(IAccess access, TemplateFile old, TemplateFile current, int label, CancellationToken ct)
    {
        try
        {
            return (await renderer.RunAsync(access.Actor, async cancel =>
            {
                var options = new DrawOptions { LabelIndex = label, MaxPixels = MaxComparedPixels, Time = new FixedTime(clock.Now) };
                using var a = await DrawOrNothingAsync(old, options, cancel);
                using var b = await DrawOrNothingAsync(current, options, cancel);
                if (a is null && b is null) throw CommonErrors.BadRequest.With(("name", "label"));
                return Compare(a?.Bitmap, b?.Bitmap) ?? throw TemplateGuard.Refusal([new TemplateIssue(TemplateIssueSeverity.Error, "library.issue.tooLargeToCompare", new Dictionary<string, object?> { ["max"] = MaxComparedPixels / 1_000_000 })]);
            }, ct), null);
        }
        catch (ApiException ex) when (ex.Code != CommonErrors.BadRequest.Code)
        {
            // Der Grund steht bei Vorlagen am Feld; die Meldung darüber sagt nur, dass es nicht geht.
            return (null, ex.Fields?.GetValueOrDefault("template") is [var reason, ..] ? new ErrorInfo(ex.Code, reason.Key, reason.Args) : ex.ToInfo());
        }

        // Ein Etikett kann in einer der beiden Revisionen fehlen.
        async Task<Drawing?> DrawOrNothingAsync(TemplateFile template, DrawOptions options, CancellationToken cancel)
        {
            try
            {
                return await renderer.DrawAsync(access, template, options, cancel);
            }
            catch (ApiException ex) when (ex.Code == CommonErrors.BadRequest.Code)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Vergleicht Punkt für Punkt; außerhalb des kleineren Bildes ist weiß. <c>null</c>, wenn die gemeinsame Fläche
    /// <see cref="MaxComparedPixels"/> übersteigt.
    /// </summary>
    internal static ComparisonImages? Compare(SKBitmap? before, SKBitmap? after)
    {
        var (width, height) = (Math.Max(before?.Width ?? 0, after?.Width ?? 0), Math.Max(before?.Height ?? 0, after?.Height ?? 0));
        if ((long)width * height > MaxComparedPixels) return null;
        using var difference = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        // Zeile für Zeile: Beide Bilder und das Ergebnis liegen schon im Speicher, eine zweite Kopie als Farbwerte wäre noch einmal so groß.
        var (was, now) = (new bool[width], new bool[width]);
        long removed = 0, added = 0;
        for (var y = 0; y < height; y++)
        {
            Dots(before, y, was);
            Dots(after, y, now);
            var row = MemoryMarshal.Cast<byte, uint>(difference.GetPixelSpan().Slice(y * difference.RowBytes, width * 4));
            for (var x = 0; x < width; x++)
            {
                row[x] = (uint)((was[x], now[x]) switch { (true, true) => LibraryImages.SameColor, (true, false) => LibraryImages.RemovedColor, (false, true) => LibraryImages.AddedColor, _ => SKColors.White });
                if (was[x] && !now[x]) removed++;
                if (now[x] && !was[x]) added++;
            }
        }
        return new ComparisonImages(before is null ? null : Convert.ToBase64String(PreviewRenderer.Encode(before)), after is null ? null : Convert.ToBase64String(PreviewRenderer.Encode(after)),
            Convert.ToBase64String(PreviewRenderer.Encode(difference)), removed, added, width, height);

        static void Dots(SKBitmap? bitmap, int y, bool[] dots)
        {
            Array.Clear(dots);
            if (bitmap is null || y >= bitmap.Height) return;
            for (var x = 0; x < bitmap.Width; x++) dots[x] = bitmap.GetPixel(x, y).Red < 128;
        }
    }

    private Task<(FileView File, RevisionRow Row)> LoadAsync(IAccess access, string id, string? revision, CancellationToken ct) => db.ReadAsync(async r =>
    {
        var file = await FileReader.LoadAsync(r, access, id);
        access.RequireFolder(file.FolderId, FolderRight.Read);
        return (file, await reader.RevisionAsync(r, access, file, revision));
    }, ct);

    private async Task<TemplateFile> TemplateAsync(FileView file, RevisionRow row, CancellationToken ct) => new()
    {
        File = new LibraryFileRef { Id = file.Id, Name = file.Name, FolderId = file.FolderId, Path = file.Name, Kind = LibraryFileKind.Template, Revision = file.LatestNumber, PublishedRevision = file.PublishedNumber },
        RevisionId = row.Id, Revision = row.Number, Published = row.Id == file.PublishedId, ContentSha256 = row.ContentSha256, TemplateHash = row.TemplateHash ?? "", Content = await library.ContentAsync(row.ContentSha256, ct),
    };

    private async Task<(IReadOnlyDictionary<string, string> Values, string? File)> ExamplesAsync(IAccess access, FileView file, CancellationToken ct)
    {
        var none = new Dictionary<string, string>();
        var tree = await db.ReadAsync(trees.GetAsync, ct);
        var name = Path.GetFileNameWithoutExtension(file.Name) + ExampleExtension;
        IReadOnlyList<string> parts = file.FolderId is null ? [name] : [.. tree.PathOf(file.FolderId).Split('/'), name];
        if (await assets.FindAsync(tree, parts, access, TemplateUse.Preview, drafts: true, ct) is not { Size: < 1024 * 1024 } asset) return (none, null);
        try
        {
            using var json = JsonDocument.Parse(await library.ContentAsync(asset.ContentSha256, ct));
            if (json.RootElement.ValueKind != JsonValueKind.Object) return (none, null);
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in json.RootElement.EnumerateObject().Take(1000))
            {
                if (entry.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number) values[entry.Name] = entry.Value.ToString();
            }
            return (values, asset.Name);
        }
        catch (JsonException)
        {
            return (none, null); // keine Beispielwerte, sondern irgendeine andere Datei
        }
    }

    private static TemplateInput Describe(Variable variable, IReadOnlyDictionary<string, string> examples)
    {
        var prompt = variable as PromptVariable;
        var counter = variable as CounterVariable;
        return new TemplateInput
        {
            Name = variable.Name, Label = prompt?.Prompt is { Length: > 0 } question ? question : variable.Name, Description = variable.Description is { Length: > 0 } text ? text : null,
            Type = counter is not null ? "counter" : EnumText.Of(prompt?.DataType ?? InputDataType.Text),
            Default = counter is not null ? counter.StartText ?? counter.Start.ToString(System.Globalization.CultureInfo.InvariantCulture) : prompt?.DefaultValue ?? "",
            Example = examples.TryGetValue(variable.Name, out var example) ? example : variable.SampleValue, Required = prompt?.Required ?? false, Choices = prompt?.Choices ?? [], ChoicesOnly = prompt?.ChoicesOnly ?? false,
            MaxLength = variable.MaxLength, Multiline = variable.Multiline is not null,
        };
    }

    /// <summary>Nur zum Beschreiben und Vergleichen; gezeichnet wird ausschließlich, was die Prüfung geöffnet hat.</summary>
    private static LabelDocument Read(byte[] content) => LabelFile.Deserialize(Encoding.UTF8.GetString(content));

    private static PreviewImage DrawImage(string name, byte[] content, int size)
    {
        try
        {
            var png = Plakette.Core.Rendering.Images.ImageEditing.Apply(content, name, 1, new Plakette.Core.Rendering.Images.ImageEdit(), size);
            var info = SKBitmap.DecodeBounds(png);
            return new PreviewImage(png, info.Width, info.Height, Tag(png));
        }
        catch (Exception ex) when (ex is Plakette.Core.Rendering.Images.ImageDecodeException or ArgumentException or InvalidOperationException or NotSupportedException or InsufficientMemoryException)
        {
            throw LibraryErrors.NoPreview.With(("name", name));
        }
    }

    private static PreviewImage DrawFont(string name, byte[] content, int size)
    {
        using var data = SKData.CreateCopy(content);
        using var face = SKTypeface.FromData(data) ?? throw LibraryErrors.NoPreview.With(("name", name));
        var scale = Math.Min(1f, size / (float)FontSample);
        using var bitmap = new SKBitmap(new SKImageInfo((int)(FontSample * scale), (int)(FontSample * 0.6f * scale), SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true })
        {
            canvas.Clear(SKColors.White);
            canvas.Scale(scale);
            Line("Aa Bb Gg", 92, 112);
            Line("0123456789", 48, 176);
            Line("ÄÖÜ ß éèñ €%&", 34, 220);

            void Line(string text, float height, float y)
            {
                using var font = new SKFont(face, height);
                var width = font.MeasureText(text);
                if (width > FontSample - 32) font.Size = height * (FontSample - 32) / width;
                canvas.DrawText(text, 16, y, font, paint);
            }
        }
        var png = PreviewRenderer.Encode(bitmap);
        return new PreviewImage(png, bitmap.Width, bitmap.Height, Tag(png));
    }

    private static string Tag(byte[] png) => Convert.ToHexStringLower(SHA256.HashData(png))[..32];
}
