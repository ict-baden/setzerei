// SPDX-License-Identifier: MIT
using System.Text.Json;
using Setzerei.Core.Approval;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Exchange;

/// <summary>Was außer Dateien abgeglichen wird.</summary>
public sealed record ExchangeParts
{
    /// <summary>Web-Anwendungen in ihrem veröffentlichten Stand, ohne die Berechtigten.</summary>
    public bool WebApps { get; init; }

    /// <summary>Automatiken in ihrem aktiven Stand, ohne Kennwörter und Schlüssel.</summary>
    public bool Automations { get; init; }

    /// <summary>Globale Variablen: ihre Regeln und ihr Anfangswert.</summary>
    public bool Variables { get; init; }

    /// <summary>Datenverbindungen ohne Kennwörter.</summary>
    public bool Connections { get; init; }

    /// <summary>Etwas davon gewählt.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Any => WebApps || Automations || Variables || Connections;

    /// <summary>Ob eine Art dazugehört.</summary>
    public bool Has(ExchangeKind kind) => kind switch
    {
        ExchangeKind.WebApp => WebApps,
        ExchangeKind.Automation => Automations,
        ExchangeKind.Variable => Variables,
        ExchangeKind.Connection => Connections,
        _ => true,
    };
}

/// <summary>Art eines Gegenstands im Abgleich.</summary>
public enum ExchangeKind
{
    /// <summary>Ordner.</summary>
    Folder,

    /// <summary>Datei der Ablage.</summary>
    File,

    /// <summary>Datenverbindung.</summary>
    Connection,

    /// <summary>Globale Variable.</summary>
    Variable,

    /// <summary>Web-Anwendung.</summary>
    WebApp,

    /// <summary>Automatik.</summary>
    Automation,
}

/// <summary>Erste Antwort einer Quelle: wer sie ist und was der Schlüssel zeigt.</summary>
public sealed record FeedHello
{
    /// <summary>Fassung des Abgleichs; ein Ziel nimmt nur die eigene und ältere an.</summary>
    public required int Format { get; init; }

    /// <summary>Unverwechselbare Kennung des Servers.</summary>
    public required string Instance { get; init; }

    /// <summary>Name des Servers.</summary>
    public required string Name { get; init; }

    /// <summary>Umgebung.</summary>
    public required ServerEnvironment Environment { get; init; }

    /// <summary>Fassung der Setzerei.</summary>
    public required string Version { get; init; }

    /// <summary>Name, unter dem die Quelle dieses Ziel führt.</summary>
    public required string Partner { get; init; }

    /// <summary>Was der Schlüssel außer Dateien zeigt.</summary>
    public required ExchangeParts Parts { get; init; }
}

/// <summary>Verzeichnis alles Freigegebenen, das der Schlüssel zeigt.</summary>
public sealed record FeedManifest
{
    /// <summary>Angaben zur Quelle.</summary>
    public required FeedHello Source { get; init; }

    /// <summary>Stand.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Ordner, Eltern vor Kindern.</summary>
    public IReadOnlyList<FeedFolder> Folders { get; init; } = [];

    /// <summary>Dateien mit einer freigegebenen Fassung.</summary>
    public IReadOnlyList<FeedFile> Files { get; init; } = [];

    /// <summary>
    /// Dateien, die es noch gibt, deren Freigabe aber zurückgenommen ist. Ohne diese Angabe sähe ein Ziel nur, dass sie fehlen, und druckte weiter,
    /// was hier niemand mehr drucken soll. Eine ältere Quelle nennt keine.
    /// </summary>
    public IReadOnlyList<FeedWithdrawal> Withdrawn { get; init; } = [];

    /// <summary>Web-Anwendungen, Automatiken, Variablen und Verbindungen.</summary>
    public IReadOnlyList<FeedObject> Objects { get; init; } = [];
}

/// <summary>Ordner der Quelle.</summary>
public sealed record FeedFolder
{
    /// <summary>Kennung an der Quelle.</summary>
    public required string Id { get; init; }

    /// <summary>Übergeordneter Ordner.</summary>
    public string? ParentId { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Bemerkung.</summary>
    public string? Description { get; init; }

    /// <summary>Nur der Weg zu einem gezeigten Ordner; sein eigener Inhalt gehört nicht dazu.</summary>
    public bool Passage { get; init; }
}

/// <summary>Datei der Quelle mit ihrer freigegebenen Fassung.</summary>
public sealed record FeedFile
{
    /// <summary>Kennung an der Quelle.</summary>
    public required string Id { get; init; }

    /// <summary>Ordner.</summary>
    public string? FolderId { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Art.</summary>
    public required LibraryFileKind Kind { get; init; }

    /// <summary>Bemerkung.</summary>
    public string? Description { get; init; }

    /// <summary>Schlagwörter.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>An der Quelle stillgelegt.</summary>
    public bool Retired { get; init; }

    /// <summary>Freigegebene Fassung.</summary>
    public required FeedRevision Revision { get; init; }
}

/// <summary>Zurückgenommene Freigabe.</summary>
public sealed record FeedWithdrawal
{
    /// <summary>Kennung der Datei an der Quelle.</summary>
    public required string Id { get; init; }

    /// <summary>Kommentar dessen, der sie zurückgenommen hat.</summary>
    public string? Reason { get; init; }

    /// <summary>Wer.</summary>
    public string? By { get; init; }

    /// <summary>Wann, soweit bekannt.</summary>
    public DateTimeOffset? At { get; init; }
}

/// <summary>Freigegebene Fassung einer Datei.</summary>
public sealed record FeedRevision
{
    /// <summary>Kennung an der Quelle.</summary>
    public required string Id { get; init; }

    /// <summary>Nummer.</summary>
    public required string Number { get; init; }

    /// <summary>Prüfsumme des Inhalts.</summary>
    public required string Sha256 { get; init; }

    /// <summary>Größe in Byte.</summary>
    public required long Size { get; init; }

    /// <summary>Kommentar.</summary>
    public string? Comment { get; init; }

    /// <summary>Verfasser.</summary>
    public string? Author { get; init; }

    /// <summary>Angelegt.</summary>
    public DateTimeOffset? AuthoredAt { get; init; }

    /// <summary>Veröffentlicht von.</summary>
    public string? Publisher { get; init; }

    /// <summary>Veröffentlicht.</summary>
    public DateTimeOffset? PublishedAt { get; init; }

    /// <summary>Schritte der Freigabe an der Quelle, ältester zuerst.</summary>
    public IReadOnlyList<OriginApproval> Approvals { get; init; } = [];

    /// <summary>Kennungen aller Server, über die diese Fassung schon ging, der erste zuerst; daran erkennt ein Ziel seine eigenen.</summary>
    public IReadOnlyList<string> Via { get; init; } = [];
}

/// <summary>Ein Schritt der Freigabe an der Quelle.</summary>
public sealed record OriginApproval
{
    /// <summary>Wann.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Wer.</summary>
    public string? By { get; init; }

    /// <summary>Freigabeablauf.</summary>
    public HistoryName? Workflow { get; init; }

    /// <summary>Erreichter Schritt.</summary>
    public HistoryName? Step { get; init; }

    /// <summary>Bedeutung des Schritts.</summary>
    public ApprovalStatus? Status { get; init; }

    /// <summary>Kommentar.</summary>
    public string? Comment { get; init; }

    /// <summary>Mit Unterschrift.</summary>
    public bool Signed { get; init; }

    /// <summary>Server, an dem es geschah; leer = die Quelle selbst.</summary>
    public string? Server { get; init; }
}

/// <summary>Verweis eines Gegenstands auf einen anderen.</summary>
public sealed record FeedUse(ExchangeReferenceKind Kind, string Id, string Name);

/// <summary>Worauf Web-Anwendungen und Automatiken verweisen.</summary>
public enum ExchangeReferenceKind
{
    /// <summary>Datei.</summary>
    File,

    /// <summary>Ordner.</summary>
    Folder,

    /// <summary>Drucker.</summary>
    Printer,

    /// <summary>Druckergruppe.</summary>
    PrinterGroup,

    /// <summary>Datenverbindung.</summary>
    Connection,

    /// <summary>Ersetzungsliste.</summary>
    Replacement,

    /// <summary>Webhook.</summary>
    Webhook,
}

/// <summary>Web-Anwendung, Automatik, Variable oder Verbindung der Quelle.</summary>
public sealed record FeedObject
{
    /// <summary>Art.</summary>
    public required ExchangeKind Kind { get; init; }

    /// <summary>Kennung an der Quelle.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Bemerkung.</summary>
    public string? Description { get; init; }

    /// <summary>Prüfsumme des Inhalts; ändert sie sich, ist es ein neuer Stand.</summary>
    public required string Hash { get; init; }

    /// <summary>Inhalt in der Form der Schnittstelle dieser Art, ohne Geheimnisse.</summary>
    public required JsonElement Document { get; init; }

    /// <summary>Verweise im Inhalt.</summary>
    public IReadOnlyList<FeedUse> Uses { get; init; } = [];
}
