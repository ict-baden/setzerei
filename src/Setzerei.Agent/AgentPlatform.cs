// SPDX-License-Identifier: MIT
using Plakette.Core.Platform;

namespace Setzerei.Agent;

/// <summary>
/// Warteschlangen des Betriebssystems, für das dieser Agent gebaut ist. Fest eingebunden statt gesucht: Fehlt die passende Bibliothek, nennt
/// Plakette das System „unbekannt“, obwohl nur das falsche Paket läuft. Der Agent sagt dann, welches das richtige ist.
/// </summary>
internal static class AgentPlatform
{
    private static readonly Lazy<IPrinterProvider> Provider = new(Create);

    /// <summary>Warteschlangen dieses Computers.</summary>
    public static IPrinterProvider Printers => Provider.Value;

    private static IPrinterProvider Create()
    {
#if WINDOWS
        return new Plakette.Platform.Windows.WindowsPlatform().Printers;
#else
        return OperatingSystem.IsLinux() ? new Plakette.Platform.Linux.LinuxPlatform().Printers : new UnsupportedPrinters(Missing(OperatingSystem.IsWindows()));
#endif
    }

    /// <summary>Warum dieser Bau hier keine Warteschlangen kennt.</summary>
    internal static string Missing(bool windows) => windows
        ? "Dieser Agent ist nicht für Windows gebaut und kennt die Drucker von Windows nicht. Bitte das Paket „setzerei-agent-win-x64“ verwenden. Netzwerkdrucker mit freigegebener Adresse gehen auch so."
        : "Die Drucker dieses Betriebssystems kann der Agent nicht benutzen. Netzwerkdrucker mit freigegebener Adresse gehen auch so.";
}
