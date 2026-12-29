// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Printers;

namespace Setzerei.Core.Computers;

/// <summary>Zustand eines Computers in einem Wort.</summary>
public enum ComputerState
{
    /// <summary>Angelegt, aber noch nie verbunden.</summary>
    Pending,

    /// <summary>Der Agent meldet sich.</summary>
    Connected,

    /// <summary>Der Agent meldet sich nicht.</summary>
    Disconnected,

    /// <summary>Der Agent ist zu alt für diesen Server.</summary>
    UpdateRequired,

    /// <summary>Von einem Verwalter gesperrt.</summary>
    Blocked,
}

/// <summary>Computer in Listen.</summary>
public record ComputerItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name in der Setzerei.</summary>
    public required string Name { get; init; }

    /// <summary>Bemerkung.</summary>
    public string? Description { get; init; }

    /// <summary>Standort.</summary>
    public NamedRef? Site { get; init; }

    /// <summary>Druckergruppe, deren Rechte für den Computer gelten.</summary>
    public NamedRef? Group { get; init; }

    /// <summary>Zustand.</summary>
    public required ComputerState State { get; init; }

    /// <summary>Seit wann er verbunden oder getrennt ist.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>Letztes Lebenszeichen.</summary>
    public DateTimeOffset? SeenAt { get; init; }

    /// <summary>Rechnername, wie der Agent ihn meldet.</summary>
    public string? Machine { get; init; }

    /// <summary>Betriebssystem.</summary>
    public string? System { get; init; }

    /// <summary>Adresse, von der er sich zuletzt gemeldet hat.</summary>
    public string? Address { get; init; }

    /// <summary>Fassung des Agenten.</summary>
    public string? AgentVersion { get; init; }

    /// <summary>Eingerichtete Drucker an diesem Computer, soweit der Anfragende sie sehen darf.</summary>
    public required int Printers { get; init; }

    /// <summary>Davon mit Störung oder nicht erreichbar.</summary>
    public required int PrintersDown { get; init; }

    /// <summary>Wartende Aufträge in den Warteschlangen dieser Drucker.</summary>
    public required int WaitingJobs { get; init; }

    /// <summary>Gemeldete Warteschlangen des Betriebssystems, die noch nicht eingerichtet sind; 0 ohne Recht, sie zu sehen.</summary>
    public required int NewQueues { get; init; }

    /// <summary>Der Anfragende darf den Computer verwalten.</summary>
    public required bool CanManage { get; init; }

    /// <summary>Der Anfragende darf an diesem Computer Drucker einrichten.</summary>
    public required bool CanAddPrinters { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Computer mit allen Angaben.</summary>
public sealed record ComputerDetail : ComputerItem
{
    /// <summary>Mit dem jetzigen Schlüssel verbunden seit.</summary>
    public DateTimeOffset? EnrolledAt { get; init; }

    /// <summary>Ein Einmalcode ist noch gültig, bis dann.</summary>
    public DateTimeOffset? CodeExpiresAt { get; init; }

    /// <summary>Gemeldete Warteschlangen; leer ohne Recht, sie zu sehen.</summary>
    public required IReadOnlyList<ComputerQueue> Queues { get; init; }

    /// <summary>Warteschlangen, die der Verwalter des Computers nicht freigibt.</summary>
    public required int HiddenQueues { get; init; }

    /// <summary>Warum das System keine Warteschlangen liefert.</summary>
    public string? QueueProblem { get; init; }

    /// <summary>Netze, in denen der Agent Drucker ansprechen darf.</summary>
    public required IReadOnlyList<string> Networks { get; init; }

    /// <summary>Ports, an denen er es darf.</summary>
    public required IReadOnlyList<int> Ports { get; init; }

    /// <summary>Stand der Liste der Warteschlangen und Netze.</summary>
    public DateTimeOffset? InventoryAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }
}

/// <summary>Warteschlange des Betriebssystems an einem Computer.</summary>
public sealed record ComputerQueue
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name der Warteschlange.</summary>
    public required string Name { get; init; }

    /// <summary>Standarddrucker des Computers.</summary>
    public required bool IsDefault { get; init; }

    /// <summary>Druckertreiber.</summary>
    public string? Driver { get; init; }

    /// <summary>Fassung des Treibers.</summary>
    public string? DriverVersion { get; init; }

    /// <summary>Anschluss.</summary>
    public string? Port { get; init; }

    /// <summary>Modell.</summary>
    public string? Model { get; init; }

    /// <summary>Zuerst gemeldet.</summary>
    public required DateTimeOffset FirstSeenAt { get; init; }

    /// <summary>Dafür eingerichteter Drucker, wenn der Anfragende ihn sehen darf.</summary>
    public NamedRef? Printer { get; init; }

    /// <summary>Ist schon eingerichtet.</summary>
    public required bool Known { get; init; }
}

/// <summary>Zeile der Umgebungsliste: eine Warteschlange an einem Computer.</summary>
public sealed record EnvironmentItem
{
    /// <summary>Computer.</summary>
    public required NamedRef Computer { get; init; }

    /// <summary>Standort.</summary>
    public NamedRef? Site { get; init; }

    /// <summary>Betriebssystem des Computers.</summary>
    public string? System { get; init; }

    /// <summary>Warteschlange.</summary>
    public required ComputerQueue Queue { get; init; }

    /// <summary>Stand der Meldung.</summary>
    public DateTimeOffset? ReportedAt { get; init; }
}

/// <summary>Neuer oder geänderter Computer; beim Ändern gelten nur angegebene Felder.</summary>
public sealed record ComputerInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Bemerkung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Standort; <c>null</c> = ohne.</summary>
    public Optional<string?> SiteId { get; init; }

    /// <summary>Druckergruppe; <c>null</c> = ohne.</summary>
    public Optional<string?> GroupId { get; init; }

    /// <summary>Gesperrt: Der Agent wird abgewiesen, bis der Computer wieder freigegeben ist.</summary>
    public Optional<bool> Blocked { get; init; }
}

/// <summary>Wunsch nach einem Einmalcode.</summary>
public sealed record ComputerCodeRequest
{
    /// <summary>Gültigkeit in Stunden, 1 bis 168.</summary>
    public int? Hours { get; init; }
}

/// <summary>Einmalcode zum Verbinden; er erscheint nur hier und gilt einmal.</summary>
/// <param name="Code">Code, z. B. <c>BCDF-GHJK</c>.</param>
/// <param name="ExpiresAt">Gültig bis.</param>
public sealed record ComputerCode(string Code, DateTimeOffset ExpiresAt)
{
    /// <summary>Adresse, unter der ein Agent den Server vermutlich erreicht.</summary>
    public string? Server { get; init; }

    /// <summary>SHA-256-Fingerabdruck eines selbst signierten Zertifikats, dem ein Agent sonst nicht traut; sonst leer.</summary>
    public string? Fingerprint { get; init; }
}

/// <summary>Sammelaktion auf Computer.</summary>
public sealed record ComputerBulk
{
    /// <summary><c>block</c>, <c>unblock</c>, <c>move</c>, <c>assignSite</c> oder <c>delete</c>.</summary>
    public string? Action { get; init; }

    /// <summary>Kennungen.</summary>
    public IReadOnlyList<string>? Ids { get; init; }

    /// <summary>Gruppe bei <c>move</c>; <c>null</c> = ohne.</summary>
    public string? GroupId { get; init; }

    /// <summary>Standort bei <c>assignSite</c>; <c>null</c> = ohne.</summary>
    public string? SiteId { get; init; }
}

/// <summary>Druckertreiber mit allen Fassungen, die an den Computern vorkommen.</summary>
public sealed record DriverUsage
{
    /// <summary>Name des Treibers.</summary>
    public required string Driver { get; init; }

    /// <summary>Warteschlangen mit diesem Treiber.</summary>
    public required int Queues { get; init; }

    /// <summary>Fassungen, die häufigste zuerst. Mehr als eine heißt: Der Bestand ist gemischt.</summary>
    public required IReadOnlyList<DriverVersionUsage> Versions { get; init; }
}

/// <summary>Eine Fassung eines Treibers.</summary>
/// <param name="Version">Fassung; <c>null</c>, wenn das System keine nennt.</param>
/// <param name="Queues">Warteschlangen damit.</param>
/// <param name="Computers">Computer damit.</param>
public sealed record DriverVersionUsage(string? Version, int Queues, int Computers);

/// <summary>Zahl der sichtbaren Computer je Zustand.</summary>
public sealed record ComputerCounts
{
    /// <summary>Alle.</summary>
    public required int Total { get; init; }

    /// <summary>Verbunden.</summary>
    public required int Connected { get; init; }

    /// <summary>Getrennt.</summary>
    public required int Disconnected { get; init; }

    /// <summary>Noch nie verbunden.</summary>
    public required int Pending { get; init; }

    /// <summary>Agent zu alt.</summary>
    public required int UpdateRequired { get; init; }

    /// <summary>Gesperrt.</summary>
    public required int Blocked { get; init; }
}

/// <summary>Standort.</summary>
public sealed record SiteItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Bemerkung.</summary>
    public string? Description { get; init; }

    /// <summary>Anschrift.</summary>
    public string? Address { get; init; }

    /// <summary>Ansprechpartner.</summary>
    public string? Contact { get; init; }

    /// <summary>Computer je Zustand, soweit der Anfragende sie sehen darf.</summary>
    public required ComputerCounts Computers { get; init; }

    /// <summary>Drucker an diesen Computern je Zustand, soweit sichtbar.</summary>
    public required PrinterCounts Printers { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Neuer oder geänderter Standort; beim Ändern gelten nur angegebene Felder.</summary>
public sealed record SiteInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Bemerkung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Anschrift.</summary>
    public Optional<string?> Address { get; init; }

    /// <summary>Ansprechpartner.</summary>
    public Optional<string?> Contact { get; init; }
}
