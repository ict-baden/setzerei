// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Automation;

/// <summary>
/// Eingabedateien auf dem Weg vom überwachten Ordner in den Arbeitsordner und von dort zum Erledigten, in den Fehlerordner oder zurück. In diese
/// Ordner schreiben auch andere: Vor jedem Zugriff wird geprüft, dass keine Verknüpfung hinausführt; sonst wird nichts angefasst.
/// </summary>
internal sealed class InputFiles(ISettings settings, Clock clock)
{
    /// <summary>Arbeitsordner; der Punkt versteckt ihn vor den meisten Programmen.</summary>
    public const string WorkFolder = ".setzerei";

    /// <summary>Längster Dateiname, den gängige Dateisysteme zulassen: 255 Zeichen unter Windows, 255 Bytes sonst.</summary>
    private const int MaxName = 255;

    private const string Note = ".error.txt";

    /// <summary>Grund eines Dateifehlers, so weit möglich in der Sprache des Lesers; sonst, was das Betriebssystem sagt.</summary>
    public static object Reason(Exception exception) => exception switch
    {
        ApiException known => new LocalizedText(known.Key, known.Args),
        DirectoryNotFoundException => new LocalizedText("automation.folderGone"),
        UnauthorizedAccessException => new LocalizedText("automation.fileDenied"),
        _ => exception.Message,
    };

    /// <summary>Überwachter Ordner und Arbeitsordner einer Automatik, geprüft; der Arbeitsordner muss noch nicht da sein.</summary>
    public static (string Folder, string Work) Locate(AutomationAccessSettings access, FolderSource source, string automationId)
    {
        var folder = ServerFolders.Resolve(access.Folders, source.Root, source.Path);
        if (!Directory.Exists(folder)) throw AutomationErrors.FolderUnavailable.With(("path", folder), ("detail", ""));
        ServerFolders.RequireNoEscape(source.Root, folder);
        var work = Path.Combine(folder, WorkFolder, automationId);
        ServerFolders.RequireNoLink(Path.Combine(folder, WorkFolder));
        ServerFolders.RequireNoLink(work);
        foreach (var target in new[] { source.DoneFolder, source.ErrorFolder }) if (ServerFolders.IsName(target.Trim())) ServerFolders.RequireNoEscape(source.Root, Path.Combine(folder, target.Trim()));
        return (folder, work);
    }

    /// <summary>Name im Arbeitsordner: eindeutig, und auch dann kurz genug, wenn der ursprüngliche schon so lang ist, wie es geht.</summary>
    public static string WorkName(string name) => $"{Ids.New()}_" is var prefix ? prefix + Fit(name, MaxName - prefix.Length) : name;

    /// <summary>Name, den die Datei beim Eingang hatte, soweit ihn der Arbeitsordner noch kennt.</summary>
    public static string OriginalName(string workFile) => Path.GetFileName(workFile) is var name && name.IndexOf('_', StringComparison.Ordinal) is var at and >= 0 ? name[(at + 1)..] : name;

    /// <summary>Prüft vor dem Zurückgeben, ob das für diese Datei jetzt geht; ändert nichts.</summary>
    public async Task CheckAsync(string path, CancellationToken ct) => await HomeAsync(path, ct);

    /// <summary>Räumt die Datei einer fertigen Ausführung weg. Liefert <c>false</c>, wenn sie schon weg war.</summary>
    /// <param name="folder">Ordner für Erledigtes und Fehler.</param>
    /// <param name="path">Datei im Arbeitsordner.</param>
    /// <param name="name">Ursprünglicher Name aus der Ausführung.</param>
    /// <param name="success">Erledigt; sonst in den Fehlerordner.</param>
    /// <param name="note">Erklärung neben einer gescheiterten Datei.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<bool> SettleAsync(FolderSource folder, string path, string? name, bool success, string? note, CancellationToken ct)
    {
        var (root, home) = await HomeAsync(path, ct);
        if (!IsThere(path)) return false;
        if (success && folder.Afterwards == FileAfterwards.Delete)
        {
            File.Delete(path);
            return true;
        }
        var target = Path.Combine(home, success ? folder.DoneFolder.Trim() : folder.ErrorFolder.Trim());
        ServerFolders.RequireNoEscape(root, target);
        Directory.CreateDirectory(target);
        var original = NameOf(path, name);
        if (note is not null) await File.WriteAllTextAsync(FreePath(target, Fit(original, MaxName - Note.Length) + Note), note + Environment.NewLine, ct);
        File.Move(path, FreePath(target, original));
        return true;
    }

    /// <summary>Legt eine nicht verarbeitete Datei unter ihrem alten Namen in den überwachten Ordner zurück. Liefert <c>false</c>, wenn sie schon weg war.</summary>
    public async Task<bool> ReturnAsync(string path, string? name, CancellationToken ct)
    {
        var (_, home) = await HomeAsync(path, ct);
        if (!IsThere(path)) return false;
        File.Move(path, FreePath(home, NameOf(path, name)));
        return true;
    }

    /// <summary>Entfernt leere Arbeitsordner einer gelöschten Automatik.</summary>
    public static void RemoveEmpty(string work)
    {
        foreach (var folder in new[] { work, Path.GetDirectoryName(work)! })
        {
            try
            {
                if (Directory.Exists(folder) && new DirectoryInfo(folder).LinkTarget is null && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return; // ein leerer Ordner stört niemanden
            }
        }
    }

    /// <summary>Überschreibt nie etwas: Trägt schon eine Datei den Namen, bekommt die neue einen Zeitstempel.</summary>
    public string FreePath(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        var stamp = clock.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        for (var i = 1; File.Exists(path); i++)
        {
            var more = $".{stamp}{(i == 1 ? "" : $"-{i}")}{Path.GetExtension(name)}";
            path = Path.Combine(folder, Cut(Path.GetFileNameWithoutExtension(name), MaxName - Length(more)) + more);
        }
        return path;
    }

    /// <summary>Zu welchem eingetragenen und welchem überwachten Ordner eine Arbeitsdatei gehört.</summary>
    private async Task<(string Root, string Home)> HomeAsync(string path, CancellationToken ct)
    {
        var access = await settings.GetAsync<AutomationAccessSettings>(ct);
        var work = Path.GetDirectoryName(path)!;
        var home = Path.GetDirectoryName(Path.GetDirectoryName(work)!)!;
        var root = access.Folders.Where(f => ServerFolders.Contains(f, home)).MinBy(f => f.Length) ?? throw AutomationErrors.FolderNotAllowed.With(("path", home));
        ServerFolders.RequireNoEscape(root, home);
        ServerFolders.RequireNoLink(Path.GetDirectoryName(work)!);
        ServerFolders.RequireNoLink(work);
        // Fehlt nur die Datei, ist sie schon verschoben; fehlt der Ordner, ist die Freigabe gerade weg.
        return Directory.Exists(work) ? (root, home) : throw new DirectoryNotFoundException(work);
    }

    private static bool IsThere(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget is not null) throw AutomationErrors.FolderNotAllowed.With(("path", path));
        return file.Exists;
    }

    /// <summary>Der Name aus der Ausführung ist auch dann vollständig, wenn die Arbeitsdatei einen gekürzten trägt.</summary>
    private static string NameOf(string path, string? name) => name is { Length: > 0 } && name == Path.GetFileName(name) && name is not ("." or "..") ? Fit(name, MaxName) : OriginalName(path);

    /// <summary>Kürzt vorn, die Endung bleibt.</summary>
    private static string Fit(string name, int max)
    {
        if (Length(name) <= max) return name;
        var extension = Path.GetExtension(name);
        if (Length(extension) > 30) extension = "";
        return Cut(name[..^extension.Length], max - Length(extension)) + extension;
    }

    private static string Cut(string text, int max)
    {
        while (text.Length > 0 && Length(text) > max) text = text[..^(char.IsLowSurrogate(text[^1]) && text.Length > 1 ? 2 : 1)];
        return text;
    }

    private static int Length(string text) => OperatingSystem.IsWindows() ? text.Length : Encoding.UTF8.GetByteCount(text);
}
