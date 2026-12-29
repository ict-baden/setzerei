// SPDX-License-Identifier: MIT
using Plakette.Core.Model;
using Plakette.Core.Printing;
using Plakette.Core.Printing.Jobs;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printers;

/// <summary>Eingerichteter Drucker, wie Druck und Automatik ihn brauchen.</summary>
public sealed record PrinterInfo
{
    /// <summary>Kennung; bleibt bei Umbenennen gleich.</summary>
    public required string Id { get; init; }

    /// <summary>Name, eindeutig im ganzen Server.</summary>
    public required string Name { get; init; }

    /// <summary>Druckergruppe für Rechte und Anzeige; <c>null</c> = ohne.</summary>
    public string? GroupId { get; init; }

    /// <summary>Weg zum Gerät.</summary>
    public required PrinterConnection Connection { get; init; }

    /// <summary>Adresse des Weges: <c>host[:port]</c>, <c>host/warteschlange</c>, Name der Warteschlange oder Datei.</summary>
    public required string Address { get; init; }

    /// <summary>Fingerabdruck des Zertifikats (SHA-256, hexadezimal) bei <see cref="PrinterConnection.Tls"/>.</summary>
    public string? CertificateSha256 { get; init; }

    /// <summary>Computer mit Agent, an dem der Drucker hängt; <c>null</c> = der Server druckt unmittelbar.</summary>
    public string? ComputerId { get; init; }

    /// <summary>Druckersprache.</summary>
    public required PrinterLanguage Language { get; init; }

    /// <summary>Profil aus Plakette.</summary>
    public string? ProfileId { get; init; }

    /// <summary>Auflösung in dpi.</summary>
    public required int Dpi { get; init; }

    /// <summary>Aktiv; stillgelegte Drucker nehmen nichts an.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Warteschlange angehalten: nimmt an, sendet nicht.</summary>
    public required bool Held { get; init; }

    /// <summary>Aufträge gehen stattdessen an diesen Drucker (höchstens eine Umleitung weit).</summary>
    public string? RedirectToId { get; init; }

    /// <summary>Warum die Warteschlange angehalten oder umgeleitet ist.</summary>
    public string? ControlReason { get; init; }

    /// <summary>Wer sie angehalten oder umgeleitet hat.</summary>
    public PrincipalRef? ControlledBy { get; init; }

    /// <summary>Wann.</summary>
    public DateTimeOffset? ControlledAt { get; init; }

    /// <summary>Für Automatik gesperrt.</summary>
    public bool BlockedForAutomation { get; init; }

    /// <summary>Mitglieder eines Verbunds in ihrer Reihenfolge.</summary>
    public IReadOnlyList<string> MemberIds { get; init; } = [];

    /// <summary>Wie ein Verbund seine Mitglieder nutzt.</summary>
    public PrinterGroupMode GroupMode { get; init; } = PrinterGroupMode.Failover;

    /// <summary>
    /// Druckeinstellungen des Servers für diesen Drucker (eigene Werte oder Druckprofil); <c>null</c>, wenn die Werte des Etiketts gelten.
    /// Der Druckdienst wendet sie mit <see cref="PrinterOverrides.ApplyTo"/> auf das Etikett an.
    /// </summary>
    public PrinterOverrides? Settings { get; init; }

    /// <summary>Beschreibung für Plakette (Druckdaten erzeugen) mit Profil, Köpfen und Schriften.</summary>
    public required PrinterDefinition Definition { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }

    /// <summary>Weg zum Gerät, wie Sender und Zustandsabfrage ihn brauchen.</summary>
    internal PrinterTarget Target => new(Id, Connection, Address, CertificateSha256, ComputerId, Language, ProfileId);
}

/// <summary>Zuletzt festgestellter Zustand eines Druckers.</summary>
public sealed record PrinterStatusInfo
{
    /// <summary>Drucker.</summary>
    public required string PrinterId { get; init; }

    /// <summary>Zustand in einem Wort.</summary>
    public required PrinterHealth Health { get; init; }

    /// <summary>Gründe als Textschlüssel, z. B. <c>printers.reason.paperOut</c>.</summary>
    public IReadOnlyList<string> Reasons { get; init; } = [];

    /// <summary>Zeitpunkt der letzten Abfrage.</summary>
    public DateTimeOffset? CheckedAt { get; init; }

    /// <summary>Seit wann dieser Zustand gilt.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>Kann im Augenblick Daten annehmen.</summary>
    public bool CanReceive => Health is not (PrinterHealth.Error or PrinterHealth.Offline);
}

/// <summary>Verzeichnis der Drucker für Druck, Webanwendungen und Automatik. Umgesetzt von <c>printers</c>.</summary>
public interface IPrinterDirectory
{
    /// <summary>
    /// Drucker nach Kennung oder Name (ohne Rücksicht auf Groß-/Kleinschreibung), wenn der Handelnde dort <paramref name="right"/> hat;
    /// sonst 404 bzw. 403. Folgt keiner Umleitung und wählt kein Mitglied.
    /// </summary>
    Task<PrinterInfo> FindAsync(IAccess access, string idOrName, PrinterRight right, CancellationToken ct = default);

    /// <summary>Sichtbare, eingeschaltete Drucker mit diesem Recht, nach Name.</summary>
    Task<IReadOnlyList<PrinterInfo>> ListAsync(IAccess access, PrinterRight right, CancellationToken ct = default);

    /// <summary>Drucker ohne Rechteprüfung, für Warteschlange und gespeicherte Verweise; gelöschte fehlen.</summary>
    Task<IReadOnlyDictionary<string, PrinterInfo>> GetAsync(DbSession session, IReadOnlyCollection<string> ids);

    /// <summary>Alle Drucker, die eine eigene Warteschlange haben (alle außer <see cref="PrinterConnection.Group"/>), ohne Rechteprüfung.</summary>
    Task<IReadOnlyList<PrinterInfo>> QueuesAsync(DbSession session);
}

/// <summary>
/// Alleinrecht an einem Drucker (<see cref="Data.ILeases.TryShareAsync"/>). Es gilt für alles, was eine Verbindung zum Gerät öffnet: Sender
/// und Zustandsabfrage laufen immer auf dem Knoten, der es hält, und teilen es sich dort.
/// </summary>
public static class PrinterLease
{
    /// <summary>Name des Alleinrechts zu einem Drucker.</summary>
    public static string NameOf(string printerId) => $"printing.queue:{printerId}";
}

/// <summary>
/// Zustand der Geräte. Ein eigener Takt fragt ab, nie der Auftrag, und nur auf dem Knoten, der gerade <see cref="PrinterLease"/> hält;
/// andere Knoten lesen den Zustand aus der Datenbank. Umgesetzt von <c>printers</c>; Änderungen melden das Thema <c>printers</c> und
/// <see cref="Operations.IEventLog"/>.
/// </summary>
public interface IPrinterStatusSource
{
    /// <summary>Letzter bekannter Zustand; Drucker ohne Abfrage fehlen.</summary>
    Task<IReadOnlyDictionary<string, PrinterStatusInfo>> GetAsync(IReadOnlyCollection<string> printerIds, CancellationToken ct = default);

    /// <summary>
    /// Wann der Drucker zuletzt unerreichbar wurde; <c>null</c>, wenn nichts davon aufgezeichnet ist. Was er davor bekommen hat, kann beim
    /// Ausschalten verloren gegangen sein.
    /// </summary>
    Task<DateTimeOffset?> LastOfflineAsync(string printerId, CancellationToken ct = default);

    /// <summary>
    /// Der Sender hat etwas über das Gerät erfahren (Verbindung abgelehnt, wieder erreichbar). Aktualisiert den Zustand sofort, ohne auf den
    /// Takt zu warten.
    /// </summary>
    Task ReportAsync(string printerId, PrinterHealth health, string? reasonKey, CancellationToken ct = default);

    /// <summary>
    /// Verbindung zum Gerät für Sender oder Abfrage. Viele Drucker nehmen nur eine an. Unter den Knoten entscheidet das Alleinrecht an der
    /// Warteschlange, innerhalb des Knotens dieser Aufruf: erst <paramref name="lease"/> halten, dann hier anstehen, dann verbinden.
    /// </summary>
    /// <param name="lease">Gehaltenes Alleinrecht <see cref="PrinterLease"/> dieses Druckers; ein anderes ist ein Programmfehler.</param>
    /// <param name="printerId">Drucker.</param>
    /// <param name="wait">So lange auf die Freigabe innerhalb des Knotens warten.</param>
    /// <param name="ct">Abbruch.</param>
    /// <returns><c>null</c>, wenn die Verbindung nicht rechtzeitig frei wird oder das Alleinrecht inzwischen verloren ist.</returns>
    Task<IDisposable?> TryConnectAsync(Data.ILease lease, string printerId, TimeSpan wait, CancellationToken ct = default);
}

/// <summary>
/// Eingriffe in die Warteschlange eines Druckers, die an seinen Stammdaten hängen. Umgesetzt von <c>printers</c>; Oberfläche und API von
/// <c>printing</c> bieten sie nur an, wenn der Dienst angemeldet ist.
/// </summary>
public interface IPrinterControl
{
    /// <summary>
    /// Hält die Warteschlange an oder setzt sie fort (<see cref="PrinterInfo.Held"/>). Verlangt <see cref="PrinterRight.Control"/> (404, wenn der
    /// Drucker nicht sichtbar ist), schreibt den Systemverlauf und meldet das Thema <c>printers</c>. Ein laufender Auftrag geht zu Ende.
    /// </summary>
    Task SetHeldAsync(IAccess access, string printerId, bool held, string? reason = null, CancellationToken ct = default);
}
