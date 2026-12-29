// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.RegularExpressions;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>
/// Was eine geöffnete Vorlage zur Laufzeit von der Ablage sieht. Verweise, die erst aus Werten entstehen, zeigen in der Arbeitskopie auf einen
/// gedachten Ordner, den es im Dateisystem nicht gibt; nur diese Klasse kann ihn lesen und übersetzt ihn in Dateien der Ablage. Selbst wo
/// Plakette am Lesezugriff vorbei öffnet, trifft es damit nie eine echte Datei.
/// </summary>
internal sealed partial class TemplateSandbox : IDisposable
{
    /// <summary>Zweig für Bilder; geliefert wird der Inhalt als Base64-Text.</summary>
    public const string Images = "bild";

    /// <summary>Zweig für Textdateien.</summary>
    public const string Texts = "text";

    /// <summary>Datei ohne Inhalt.</summary>
    public const string Empty = "leer";

    /// <summary>Name für unzulässige Werte; gibt es nie.</summary>
    public const string Refused = "gesperrt";

    /// <summary>Platzhalter für die Wurzel der Ablage in gedachten Pfaden.</summary>
    public const string RootFolder = "wurzel";

    /// <summary>So viel darf ein Vorgang insgesamt aus der Ablage laden.</summary>
    public const long MaxBytes = 256L * 1024 * 1024;

    private readonly LibraryAssets _assets;
    private readonly LibraryTree _tree;
    private readonly IAccess? _access;
    private readonly TemplateUse _use;
    private readonly bool _drafts;
    private readonly string _tempRoot;
    private readonly CancellationToken _ct;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, byte[]?> _files = new(StringComparer.OrdinalIgnoreCase);
    private long _bytes;
    private string? _tempFolder;

    public TemplateSandbox(LibraryAssets assets, LibraryTree tree, IAccess? access, TemplateUse use, bool drafts, string tempRoot, CancellationToken ct)
    {
        (_assets, _tree, _access, _use, _drafts, _tempRoot, _ct) = (assets, tree, access, use, drafts, tempRoot, ct);
        var name = "setzerei-ablage-" + Guid.NewGuid().ToString("N");
        // Auf dem Systemlaufwerk: Ein Netzlaufwerk an dieser Stelle würde der Wächter von Plakette ablehnen.
        Root = OperatingSystem.IsWindows() ? Path.GetPathRoot(Environment.SystemDirectory)!.Replace('\\', '/') + name : "/" + name;
    }

    /// <summary>Gedachter Ordner mit <c>/</c> als Trenner.</summary>
    public string Root { get; }

    /// <summary>Zählt geladene Bytes mit; darüber hinaus gilt eine Datei als zu groß.</summary>
    public async Task<byte[]> LoadAsync(AssetRef asset)
    {
        lock (_gate)
        {
            _bytes += asset.Size;
            if (_bytes > MaxBytes) throw new IOException(asset.Name);
        }
        return await _assets.ReadAsync(asset, _ct);
    }

    /// <summary>Lesezugriff für <c>DataContext.ReadFile</c>.</summary>
    public byte[] ReadFile(string path)
    {
        var full = Path.GetFullPath(path).Replace('\\', '/');
        if (!full.StartsWith(Root + "/", StringComparison.Ordinal)) throw new FileNotFoundException(null, path);
        var parts = full[(Root.Length + 1)..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts is [Empty]) return [];
        if (parts.Length < 3 || parts[0] is not (Images or Texts)) throw new FileNotFoundException(null, path);
        var key = string.Join('/', parts);
        lock (_gate)
        {
            if (_files.TryGetValue(key, out var known)) return known ?? throw new FileNotFoundException(null, path);
        }
        // Rechnen ist in Plakette nicht asynchron; dieser Faden gehört ohnehin dem Vorgang.
        var content = Task.Run(() => FetchAsync(parts), _ct).GetAwaiter().GetResult();
        if (content is not null && parts[0] == Images) content = Encoding.ASCII.GetBytes(Convert.ToBase64String(content));
        lock (_gate) _files[key] = content;
        return content ?? throw new FileNotFoundException(null, path);
    }

    /// <summary>Legt eine Datei der Ablage für den Datenbankleser ab; sie verschwindet mit dem Vorgang.</summary>
    public async Task<string> MaterializeAsync(AssetRef asset)
    {
        var bytes = await LoadAsync(asset);
        if (_tempFolder is null)
        {
            _tempFolder = Path.Combine(_tempRoot, "vorlage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempFolder);
        }
        // Eigener Name: Der Name aus der Ablage hat im Dateisystem nichts zu suchen, nur die Endung zählt.
        var extension = Path.GetExtension(asset.Name);
        var path = Path.Combine(_tempFolder, Guid.NewGuid().ToString("N") + (ExtensionPattern().IsMatch(extension) ? extension : ""));
        await File.WriteAllBytesAsync(path, bytes, _ct);
        return path;
    }

    /// <summary>Nimmt gedachte und zwischengelegte Pfade aus einer Meldung.</summary>
    public string Clean(string message)
    {
        var text = message.Replace('\\', '/').Contains(Root, StringComparison.OrdinalIgnoreCase)
            ? Regex.Replace(message, Regex.Escape(Root).Replace("/", @"[\\/]") + @"[\\/](?:(?:bild|text)[\\/][^\\/]+[\\/])?", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            : message;
        return _tempFolder is null ? text : text.Replace(_tempFolder + Path.DirectorySeparatorChar, "", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_tempFolder is null) return;
        try
        {
            Directory.Delete(_tempFolder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Hält jemand die Datei noch offen, räumt der nächste Start auf.
        }
    }

    private async Task<byte[]?> FetchAsync(string[] parts)
    {
        var folderId = parts[1] == RootFolder ? null : parts[1];
        if (folderId is not null && _tree.Find(folderId) is null) return null;
        var target = (folderId is null ? [] : _tree.PathOf(folderId).Split('/')).Concat(parts.Skip(2)).ToList();
        return await _assets.FindAsync(_tree, target, _access, _use, _drafts, _ct) is { } asset ? await LoadAsync(asset) : null;
    }

    [GeneratedRegex(@"^\.[A-Za-z0-9]{1,10}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ExtensionPattern();
}
