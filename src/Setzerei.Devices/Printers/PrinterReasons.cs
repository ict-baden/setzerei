// SPDX-License-Identifier: MIT
using Plakette.Core.Printing.Jobs;

namespace Setzerei.Core.Printers;

/// <summary>Gründe zum Zustand eines Druckers als Textschlüssel <c>printers.reason.*</c>, der schwerste zuerst.</summary>
public static class PrinterReasons
{
    private const string Prefix = "printers.reason.";

    /// <summary>Verbindung abgelehnt: Gerät an, Port zu – oder falsche Adresse.</summary>
    public const string Refused = Prefix + "refused";

    /// <summary>Keine Antwort in der erlaubten Zeit.</summary>
    public const string NoAnswer = Prefix + "noAnswer";

    /// <summary>Name nicht auflösbar.</summary>
    public const string HostUnknown = Prefix + "hostUnknown";

    /// <summary>Kein Weg ins Netz des Druckers.</summary>
    public const string Unreachable = Prefix + "unreachable";

    /// <summary>Das Gerät zeigt ein anderes Zertifikat als eingetragen.</summary>
    public const string CertificateMismatch = Prefix + "certificateMismatch";

    /// <summary>Verschlüsselte Verbindung kommt nicht zustande.</summary>
    public const string TlsFailed = Prefix + "tlsFailed";

    /// <summary>Warteschlange des Betriebssystems fehlt.</summary>
    public const string QueueMissing = Prefix + "queueMissing";

    /// <summary>Druckdienst des Betriebssystems fehlt.</summary>
    public const string SystemUnavailable = Prefix + "systemUnavailable";

    /// <summary>Erreichbar, meldet aber keinen Zustand.</summary>
    public const string Reachable = Prefix + "reachable";

    /// <summary>Erreichbar, hat die Statusabfrage aber nicht beantwortet.</summary>
    public const string NoStatusAnswer = Prefix + "noStatusAnswer";

    /// <summary>Die Antwort war nicht lesbar.</summary>
    public const string Unreadable = Prefix + "unreadable";

    /// <summary>Noch nie abgefragt.</summary>
    public const string NeverChecked = Prefix + "neverChecked";

    /// <summary>Seit zu langer Zeit keine neue Meldung.</summary>
    public const string Stale = Prefix + "stale";

    /// <summary>Die Abfrage ist abgeschaltet.</summary>
    public const string NotMonitored = Prefix + "notMonitored";

    /// <summary>Der Computer mit dem Agenten ist nicht verbunden.</summary>
    public const string ComputerOffline = Prefix + "computerOffline";

    /// <summary>Der Verwalter des Computers hat dieses Ziel dort nicht erlaubt.</summary>
    public const string TargetNotAllowed = Prefix + "targetNotAllowed";

    /// <summary>Kein Mitglied des Verbunds kann drucken.</summary>
    public const string NoMemberReady = Prefix + "noMemberReady";

    /// <summary>Ein Teil der Mitglieder fällt aus.</summary>
    public const string MemberDown = Prefix + "memberDown";

    /// <summary>Das Gerät meldet eine Störung, sagt aber nicht, welche.</summary>
    public const string DeviceError = Prefix + "deviceError";

    /// <summary>Fehlerbuchstaben von JScript, für die es einen eigenen Grund gibt.</summary>
    private static readonly Dictionary<string, string> Letters = new(StringComparer.Ordinal)
    {
        ["P"] = "paperOut", ["F"] = "ribbonOut", ["D"] = "headOpen", ["E"] = "noLabelFound", ["I"] = "cutterFault", ["W"] = "headTooHot", ["V"] = "bufferFull", ["Y"] = "headFault", ["Z"] = "headFault",
        ["H"] = "headFault", ["O"] = "memory", ["C"] = "memory", ["r"] = "rfid", ["n"] = "network", ["S"] = "ribbonFault", ["R"] = "ribbonFault",
    };

    /// <summary>Alle Schlüssel (für Prüfung der Texte).</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Refused, NoAnswer, HostUnknown, Unreachable, CertificateMismatch, TlsFailed, QueueMissing, SystemUnavailable, Reachable, NoStatusAnswer, Unreadable, NeverChecked, Stale, NotMonitored, NoMemberReady,
        MemberDown, DeviceError, ComputerOffline, TargetNotAllowed,
        .. Letters.Values.Concat(["paused", "deviceOffline", "corruptMemory", "headTooCold", "partialFormat", "paperLow", "replaceHead", "cleanHead", "calibrate"]).Distinct(StringComparer.Ordinal).Select(n => Prefix + n),
    ];

    /// <summary>Zustand und Gründe aus der Antwort eines Geräts.</summary>
    internal static (PrinterHealth Health, IReadOnlyList<string> Reasons) Of(PrinterStatus status)
    {
        if (!status.Understood) return (PrinterHealth.Unknown, [Unreadable]);
        var errors = new List<string>();
        var warnings = new List<string>();
        void When(bool set, List<string> list, string name)
        {
            if (set && !list.Contains(Prefix + name)) list.Add(Prefix + name);
        }
        var letter = status.ErrorCode is null ? null : Letters.GetValueOrDefault(status.ErrorCode, "deviceError");
        When(status.PaperOut || letter == "paperOut", errors, "paperOut");
        When(status.RibbonOut || letter == "ribbonOut", errors, "ribbonOut");
        When(status.HeadOpen || letter == "headOpen", errors, "headOpen");
        When(status.CutterFault || letter == "cutterFault", errors, "cutterFault");
        When(status.OverTemperature || letter == "headTooHot", errors, "headTooHot");
        When(status.CorruptRam, errors, "corruptMemory");
        When(letter is not null && letter != "bufferFull", errors, letter ?? "");
        When(status.OtherErrors != 0, errors, "deviceError");
        When(status.Paused, errors, "paused");
        // JScript meldet „offline“ auch, wenn jemand am Gerät im Menü ist; ohne Fehlerbuchstaben ist das der einzige Befund.
        When(errors.Count == 0 && status.ErrorCode is null && status.LanguageProblems.Count > 0, errors, "deviceOffline");

        When(status.BufferFull || letter == "bufferFull", warnings, "bufferFull"); // nimmt gleich wieder an, sobald gedruckt ist
        When((status.Warnings & 0x8) != 0, warnings, "paperLow");
        When((status.Warnings & 0x4) != 0, warnings, "replaceHead");
        When((status.Warnings & 0x2) != 0, warnings, "cleanHead");
        When((status.Warnings & 0x1) != 0, warnings, "calibrate");
        When(status.UnderTemperature, warnings, "headTooCold");
        When(status.PartialFormat, warnings, "partialFormat");
        return (errors.Count > 0 ? PrinterHealth.Error : warnings.Count > 0 ? PrinterHealth.Warning : PrinterHealth.Ready, [.. errors, .. warnings]);
    }
}
