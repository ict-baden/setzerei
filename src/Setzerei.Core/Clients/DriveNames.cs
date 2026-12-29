// SPDX-License-Identifier: MIT
using System.Text.RegularExpressions;

namespace Setzerei.Core.Clients;

/// <summary>
/// Erkennt Dateien, die Programme und Betriebssysteme nebenbei anlegen: Sicherheitskopien, halbfertige Fassungen, Sperr- und Verwaltungsdateien.
/// Sie gehören nicht in die Ablage, müssen aber eine Weile da sein, sonst scheitert das Speichern.
/// </summary>
internal static partial class DriveNames
{
    private static readonly string[] Beginnings =
    [
        "~$", "._", ".~lock.", ".goutputstream-", ".trash-", ".fuse_hidden", ".nfs", ".probe-", ".sb-", ".com.apple.", "~wr", "$recycle",
    ];

    private static readonly HashSet<string> Whole = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ds_store", ".spotlight-v100", ".trashes", ".fseventsd", ".temporaryitems", ".apdisk", ".metadata_never_index", ".metadata_never_index_unless_rootfs", ".hidden", ".directory", ".localized", ".volumeicon.icns",
        "thumbs.db", "desktop.ini", "ehthumbs.db", "4913", "lost+found",
    };

    private static readonly HashSet<string> Trash = new(StringComparer.OrdinalIgnoreCase) { ".trash", ".trashes", "$recycle.bin" };

    private static readonly string[] Sides = ["~$", "._", ".~lock.", ".fuse_hidden", ".nfs", ".probe-", ".com.apple."];

    private static readonly string[] SideEndings = [".swp", ".swo", ".swx", ".swpx", ".kate-swp", ".lock"];

    private static readonly string[] Endings = [".tmp", ".temp", ".bak", ".part", ".partial", ".crdownload", ".download", ".swp", ".swo", ".swx", ".swpx", ".wbk", ".orig", ".old", ".kate-swp", ".lock", "~"];

    /// <summary>Der Name gehört zu einer Hilfsdatei oder einem Hilfsordner.</summary>
    public static bool IsHelper(string name) =>
        Whole.Contains(name) || Beginnings.Any(b => name.StartsWith(b, StringComparison.OrdinalIgnoreCase)) || Endings.Any(e => name.Length > e.Length && name.EndsWith(e, StringComparison.OrdinalIgnoreCase))
        || HexName().IsMatch(name) || SafeSave().IsMatch(name);

    /// <summary>
    /// Enger gefasst als bei Dateien: Ein Ordner „Etiketten.old“ gehört jemandem und darf nicht nach einem Tag verschwinden.
    /// </summary>
    public static bool IsHelperFolder(string name) => Whole.Contains(name) || Beginnings.Any(b => name.StartsWith(b, StringComparison.OrdinalIgnoreCase)) || SafeSave().IsMatch(name);

    /// <summary>
    /// Papierkorb, den ein Dateimanager auf einem Laufwerk anlegt. Darin wäre eine Datei nur scheinbar gelöscht; gibt es ihn nicht, löscht der
    /// Dateimanager richtig, und die Ablage hebt sie in ihrem eigenen Papierkorb auf.
    /// </summary>
    public static bool IsTrash(string name) => name.StartsWith(".trash-", StringComparison.OrdinalIgnoreCase) || Trash.Contains(name);

    /// <summary>
    /// Die Hilfsdatei ist die neue Fassung oder Sicherheitskopie dieser Datei: Ihr Name beginnt mit deren Namen, mit oder ohne Endung.
    /// </summary>
    public static bool BelongsTo(string helper, string file)
    {
        if (IsSide(helper)) return false;
        var stem = Path.GetFileNameWithoutExtension(file);
        return Begins(helper) || Begins(helper.TrimStart('.', '~'));

        bool Begins(string name) => name.StartsWith(file, StringComparison.OrdinalIgnoreCase)
            || (stem.Length > 0 && name.StartsWith(stem, StringComparison.OrdinalIgnoreCase) && (name.Length == stem.Length || name[stem.Length] is '.' or '~'));
    }

    /// <summary>
    /// Hilfsdatei unter einem Namen, der nicht verrät, wozu sie gehört, etwa <c>5F3A9C10</c>, <c>~WRD0001.tmp</c> oder <c>.goutputstream-X1Y2Z3</c>.
    /// <c>Liste.csv.tmp</c> verrät es: Sie gehört zu <c>Liste.csv</c>, auch wenn es die noch nicht gibt.
    /// </summary>
    public static bool IsAnonymous(string helper)
    {
        if (IsSide(helper)) return false;
        if (HexName().IsMatch(helper) || helper.StartsWith(".goutputstream-", StringComparison.OrdinalIgnoreCase)) return true;
        return Path.GetExtension(helper).ToLowerInvariant() is ".tmp" or ".temp" && !Path.GetFileNameWithoutExtension(helper).TrimStart('.').Contains('.');
    }

    /// <summary>Begleit- und Sperrdateien: Sie entstehen schon beim Ansehen oder Öffnen und sagen nichts über das Speichern.</summary>
    private static bool IsSide(string name) =>
        Whole.Contains(name) || Sides.Any(b => name.StartsWith(b, StringComparison.OrdinalIgnoreCase)) || SideEndings.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>Kurze Zufallsnamen ohne Endung, unter denen Bürosoftware speichert, bevor sie umbenennt.</summary>
    [GeneratedRegex("^[0-9A-F]{8}$", RegexOptions.CultureInvariant)]
    private static partial Regex HexName();

    /// <summary>Hilfsordner beim sicheren Speichern unter macOS: <c>Name.sb-1a2b3c4d-AbCdEf</c>.</summary>
    [GeneratedRegex(@"\.sb-[0-9a-f]{8}-[A-Za-z0-9]{6}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeSave();
}
