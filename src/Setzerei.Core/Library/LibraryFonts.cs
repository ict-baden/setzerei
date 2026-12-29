// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Plakette.Core.Rendering;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using SkiaSharp;

namespace Setzerei.Core.Library;

/// <summary>Schriftdatei der Ablage.</summary>
/// <param name="FileId">Datei.</param>
/// <param name="Name">Dateiname.</param>
/// <param name="FolderId">Ordner.</param>
/// <param name="Family">Familie laut Datei; <c>null</c>, wenn sie sich nicht lesen lässt.</param>
/// <param name="PrinterName">Name, unter dem Vorlagen sie als Schrift im Drucker ansprechen; <c>null</c>, wenn der Dateiname dafür nicht taugt.</param>
public sealed record LibraryFont(string FileId, string Name, string? FolderId, string? Family, string? PrinterName);

/// <summary>Schriften, mit denen der Server rechnet.</summary>
/// <param name="FolderId">Ordner der Ablage mit den Schriften.</param>
/// <param name="FolderPath">Eingestellter Pfad.</param>
/// <param name="FolderMissing">Eingestellt, aber nicht vorhanden.</param>
/// <param name="Files">Schriftdateien darin, die der Handelnde sehen darf.</param>
/// <param name="Families">Installierte Schriften des Servers.</param>
/// <param name="Substitutions">Ersatz für fehlende Schriften.</param>
public sealed record FontOverview(string? FolderId, string? FolderPath, bool FolderMissing, IReadOnlyList<LibraryFont> Files, IReadOnlyList<string> Families, IReadOnlyDictionary<string, string> Substitutions);

/// <summary>
/// Bringt die veröffentlichten Schriften des eingestellten Ordners und die Ersatzliste zu Plakette – auf jedem Knoten für sich, denn
/// Plakette liest Schriften aus einem Ordner des Rechners.
/// </summary>
internal sealed class LibraryFonts(Db db, LibraryTrees trees, ISettings settings, IContentStore contents, IEventHub events, DataFolder folder, WorkAttempts attempts, Clock clock, ILogger<LibraryFonts> log) : BackgroundService
{
    private const string Manifest = "ablage.txt";
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _single = new(1, 1);
    private volatile IReadOnlyList<LibraryFont> _fonts = [];
    private string? _state;

    /// <summary>Übersicht für die Oberfläche.</summary>
    public async Task<FontOverview> GetAsync(IAccess access, CancellationToken ct = default)
    {
        var options = await settings.GetAsync<LibraryFontSettings>(ct);
        var (folderId, missing) = await db.ReadAsync(async r => Find(await trees.GetAsync(r), options), ct);
        return new FontOverview(folderId is not null && access.HasFolder(folderId, FolderRight.See) ? folderId : null, options.Folder, missing,
            [.. _fonts.Where(f => access.HasFolder(f.FolderId, FolderRight.See))], FontCatalog.SystemFamilies, Substitutions(options));
    }

    /// <summary>Gleicht Ordner und Ersatzliste ab, wenn sich etwas geändert hat.</summary>
    public async Task SyncAsync(CancellationToken ct)
    {
        await _single.WaitAsync(ct);
        try
        {
            var options = await settings.GetAsync<LibraryFontSettings>(ct);
            var files = await db.ReadAsync(async r =>
            {
                var tree = await trees.GetAsync(r);
                var (folderId, _) = Find(tree, options);
                return folderId is null ? [] : await r.QueryAsync<Row>(
                    "SELECT f.id, f.name, f.folder_id, v.content_sha256 FROM library_files f JOIN library_revisions v ON v.id = f.published_id WHERE f.kind = 'font' AND f.retired = 0 AND f.trash_id IS NULL AND f.folder_id {IN ids} ORDER BY f.name_key, f.id",
                    new { ids = JsonList.Of(tree.Down(folderId).Select(n => n.Id)) });
            }, ct);
            var state = string.Join('\n', files.Select(f => $"{f.Id} {f.Name} {f.FolderId} {f.ContentSha256}").Concat(options.Substitutions));
            if (state == _state) return;

            var target = folder.Path("druckerschriften");
            Directory.CreateDirectory(target);
            var manifest = Path.Combine(target, Manifest);
            var before = File.Exists(manifest) ? await File.ReadAllLinesAsync(manifest, ct) : [];
            var written = new HashSet<string>(StringComparer.Ordinal);
            var fonts = new List<LibraryFont>();
            foreach (var file in files)
            {
                if (await contents.GetAsync(file.ContentSha256, ct) is not { } bytes) continue;
                string? family;
                try
                {
                    family = await attempts.RunSharedAsync($"library.font:{file.ContentSha256}", () => Task.FromResult(FamilyOf(bytes)), ct);
                }
                catch (ApiException ex) when (ex.Code == OperationsErrors.WorkCrashed.Code)
                {
                    continue; // steht schon im Protokoll; ohne sie starten zu können ist wichtiger
                }
                var printerName = "E:" + file.Name.ToUpperInvariant();
                var usable = PrinterFonts.IsLoadedName(printerName) && written.Add(printerName[2..]);
                if (usable) await AtomicAsync(Path.Combine(target, printerName[2..]), bytes, ct);
                fonts.Add(new LibraryFont(file.Id, file.Name, file.FolderId, family, usable ? printerName : null));
            }
            // Nur weg, was von hier kam: Im Ordner liegen auch Schriften, die jemand in einen Drucker geladen hat.
            foreach (var name in before.Where(n => !written.Contains(n) && PrinterFonts.IsLoadedName("E:" + n))) File.Delete(Path.Combine(target, name));
            await File.WriteAllLinesAsync(manifest, written, ct);
            PrinterFontStore.ClearCache();
            var substitutions = Substitutions(options);
            if (!substitutions.OrderBy(s => s.Key).SequenceEqual(FontMap.Current.Substitutions.OrderBy(s => s.Key))) FontMap.Use(new FontMapFile { Substitutions = new Dictionary<string, string>(substitutions, StringComparer.OrdinalIgnoreCase) });
            _fonts = fonts;
            _state = state;
        }
        finally
        {
            _single.Release();
        }
    }

    /// <summary>Familie einer Schriftdatei.</summary>
    internal static string? FamilyOf(byte[] content)
    {
        using var data = SKData.CreateCopy(content);
        using var face = SKTypeface.FromData(data);
        return face?.FamilyName;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var library = events.Listen(LibraryEvents.Topic, _ => Wake());
        using var changed = events.Listen("settings", _ => Wake());
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SyncAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Die Schriften der Ablage ließen sich nicht übernehmen.");
            }
            using var next = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            await Task.WhenAny(_wake.WaitAsync(next.Token), Task.Delay(Interval, clock.Time, next.Token));
            await next.CancelAsync();
        }
    }

    private void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // schon gemeldet
        }
    }

    private static (string? FolderId, bool Missing) Find(LibraryTree tree, LibraryFontSettings options)
    {
        var parts = LibraryNames.Split(options.Folder);
        if (parts.Length == 0) return (null, false);
        return tree.TryResolve(parts, out var id) ? (id, false) : (null, true);
    }

    private static Dictionary<string, string> Substitutions(LibraryFontSettings options)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in options.Substitutions)
        {
            if (LibraryFontSettings.Parse(line) is var (family, replacement)) result[family] = replacement;
        }
        return result;
    }

    private static async Task AtomicAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var temp = path + ".neu";
        await File.WriteAllBytesAsync(temp, bytes, ct);
        File.Move(temp, path, overwrite: true);
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? FolderId { get; set; }
        public string ContentSha256 { get; set; } = "";
    }
}
