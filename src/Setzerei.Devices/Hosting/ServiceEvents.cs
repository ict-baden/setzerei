// SPDX-License-Identifier: MIT
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;

namespace Setzerei.Hosting;

/// <summary>Was Server und Agent als Windows-Dienst in die Ereignisanzeige schreiben (Windows-Protokolle › Anwendung). Die Quelle legt <c>service install</c> an.</summary>
public static class ServiceEvents
{
    /// <summary>
    /// Vermerkt, woran der Start eines Windows-Dienstes gescheitert ist. Er hat keine Konsole, und sein eigenes Protokoll gibt es vielleicht noch nicht.
    /// Gedacht als Filter hinter <c>when</c>.
    /// </summary>
    /// <param name="service">Name des Dienstes, zugleich die Quelle.</param>
    /// <param name="exception">Die Ausnahme.</param>
    /// <param name="expected">Die Meldung allein erklärt den Fehler; sonst steht die ganze Ausnahme im Eintrag.</param>
    /// <returns>Immer <c>false</c>: Die Ausnahme geht unverändert weiter.</returns>
    public static bool Report(string service, Exception exception, bool expected)
    {
        if (!OperatingSystem.IsWindows() || !WindowsServiceHelpers.IsWindowsService()) return false;
        try
        {
            EventLog.WriteEntry(service, expected ? exception.Message : exception.ToString(), EventLogEntryType.Error);
        }
        catch (Exception ex) when (ex is SecurityException or InvalidOperationException or Win32Exception or ArgumentException)
        {
            // ohne eingerichtete Quelle geht es nicht; der Dienst scheitert dann wie bisher
        }
        return false;
    }

    /// <summary>
    /// Lässt nur Warnungen und Fehler in die Ereignisanzeige, unter dem Namen des Dienstes. Das Anwendungsprotokoll liest jeder Benutzer des Rechners:
    /// Der Einrichtungscode, eine gewöhnliche Meldung, darf dort nie stehen.
    /// </summary>
    public static void Limit(ILoggingBuilder logging, string service)
    {
        if (OperatingSystem.IsWindows()) LimitWindows(logging, service);
    }

    [SupportedOSPlatform("windows")]
    private static void LimitWindows(ILoggingBuilder logging, string service)
    {
        logging.AddFilter<EventLogLoggerProvider>(null, LogLevel.Warning);
        logging.Services.Configure<EventLogSettings>([SupportedOSPlatform("windows")] (settings) => settings.SourceName = service);
    }
}
