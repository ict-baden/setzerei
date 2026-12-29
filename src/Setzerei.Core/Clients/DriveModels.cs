// SPDX-License-Identifier: MIT
using Setzerei.Core.Security;

namespace Setzerei.Core.Clients;

/// <summary>Netzlaufwerk (Einstellung <c>clients.drive</c>).</summary>
public sealed record DriveSettings
{
    /// <summary>Programme dürfen die Ablage als Netzlaufwerk (WebDAV) benutzen.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>So viele Minuten lang wird schnelles, wiederholtes Speichern einer Person vom selben Gerät zu einer Fassung; 0 = jedes Speichern ist eine.</summary>
    public int MergeMinutes { get; init; } = 10;
}

/// <summary>Fehler des Moduls <c>clients</c> (8000–8499).</summary>
public static class ClientErrors
{
    /// <summary>Zu viele oder zu große vorübergehende Dateien einer Person.</summary>
    public static readonly ErrorCode DriveFull = new(507, "SET-8001", "clients.driveFull");

    /// <summary>Die Datei ist gesperrt, und die Anfrage nennt die Sperre nicht.</summary>
    public static readonly ErrorCode Locked = new(423, "SET-8002", "clients.locked");

    /// <summary>Das geht über das Netzlaufwerk nicht, z. B. einen Ordner durch einen anderen ersetzen.</summary>
    public static readonly ErrorCode NotOnDrive = new(403, "SET-8003", "clients.notOnDrive");

    /// <summary>Das Netzlaufwerk gibt es nur verschlüsselt oder vom selben Rechner.</summary>
    public static readonly ErrorCode Insecure = new(403, "SET-8004", "clients.insecure");

    /// <summary>Ein Programm will an einem Eintrag zu viele oder zu lange eigene Eigenschaften ablegen.</summary>
    public static readonly ErrorCode TooManyProperties = new(507, "SET-8005", "clients.tooManyProperties");

    /// <summary>Ein Papierkorb, wie ihn Dateimanager auf Laufwerken anlegen: Den hat die Ablage selbst.</summary>
    public static readonly ErrorCode NoTrash = new(403, "SET-8006", "clients.noTrash");

    /// <summary>Der Ordner einer gesperrten Datei ist inzwischen woanders; das Programm speichert noch unter dem alten Pfad.</summary>
    public static readonly ErrorCode FolderGone = new(409, "SET-8007", "clients.folderGone");

    /// <summary>Zu viele beobachtete Dateien und Ordner.</summary>
    public static readonly ErrorCode TooManyWatches = new(409, "SET-8010", "clients.tooManyWatches");
}

/// <summary>Speichern, das der Server abgelehnt hat. Programme zeigen den Grund oft nicht, deshalb steht er auf der Seite der Person.</summary>
/// <param name="At">Wann.</param>
/// <param name="Device">Gerät.</param>
/// <param name="Path">Pfad auf dem Netzlaufwerk.</param>
/// <param name="Action"><c>save</c>, <c>move</c>, <c>copy</c>, <c>delete</c>, <c>open</c> oder <c>checkIn</c>.</param>
/// <param name="Error">Grund.</param>
public sealed record DriveRefusal(DateTimeOffset At, string Device, string Path, string Action, ErrorInfo Error);

/// <summary>Wer das Netzlaufwerk gerade benutzt.</summary>
internal sealed record DriveUser(IAccess Access, string UserId, string KeyId, string Device)
{
    public DriveUser(DeviceSignIn signIn) : this(signIn.Access, signIn.Access.Actor.UserId!, signIn.KeyId, signIn.Device) => Language = signIn.Language;

    /// <summary>Sprache der Person, wenn sie eine gewählt hat.</summary>
    public string? Language { get; }
}

/// <summary>Bedingung einer Anfrage ist nicht erfüllt (412).</summary>
internal sealed class DrivePreconditionException : Exception;

/// <summary>Der übergeordnete Ordner fehlt (409).</summary>
internal sealed class DriveNoParentException : Exception;

/// <summary>An dieser Stelle gibt es schon etwas, oder die Anfrage passt nicht zur Art des Ziels (405).</summary>
internal sealed class DriveMethodException : Exception;

/// <summary>Ein Eintrag des Netzlaufwerks, wie ihn eine Person sieht.</summary>
internal sealed record DriveItem
{
    /// <summary>Namen vom Anfang an; leer für das Laufwerk selbst.</summary>
    public required IReadOnlyList<string> Path { get; init; }

    /// <summary>Ordner.</summary>
    public required bool Folder { get; init; }

    /// <summary>Datei oder Ordner der Ablage, sonst vorübergehend und nur für diese Person.</summary>
    public required bool InLibrary { get; init; }

    /// <summary>Kennung in der Ablage oder der Zwischenablage; leer für die Wurzel.</summary>
    public required string Id { get; init; }

    public string Name => Path.Count == 0 ? "" : Path[^1];

    public long Size { get; init; }

    public string? ContentSha256 { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset ModifiedAt { get; init; }

    /// <summary>Eine leere Datei, die ein Programm gleich füllen wird.</summary>
    public bool Blank { get; init; }

    /// <summary>Starkes Kennzeichen des Inhalts.</summary>
    public string? Tag => Folder ? null : $"\"{(ContentSha256 is { } sha ? sha[..32] : "empty")}\"";
}

/// <summary>Sperre in der Form von WebDAV.</summary>
/// <param name="Token">Kennung; <c>null</c> bei der Sperre einer anderen Person.</param>
/// <param name="Owner">Angabe des Programms, XML.</param>
/// <param name="SecondsLeft">Sekunden bis zum Ablauf.</param>
internal sealed record DriveLock(string? Token, string? Owner, int SecondsLeft);

/// <summary>Eintrag mit allem, was eine Auflistung nennt.</summary>
internal sealed record DriveEntry(DriveItem Item, DriveLock? Lock, IReadOnlyList<DriveProperty> Properties);

/// <summary>Eigenschaft, die ein Programm an einen Eintrag geschrieben hat; <paramref name="Value"/> ist XML oder <c>null</c> zum Entfernen.</summary>
internal sealed record DriveProperty(string Namespace, string Name, string? Value);

/// <summary>Bedingungen einer Anfrage.</summary>
internal sealed record DriveConditions
{
    public static readonly DriveConditions None = new();

    /// <summary><c>If-Match</c>; leer = keine Angabe.</summary>
    public IReadOnlyList<string> Match { get; init; } = [];

    /// <summary><c>If-None-Match</c>; leer = keine Angabe.</summary>
    public IReadOnlyList<string> NoneMatch { get; init; } = [];

    /// <summary>Listen der Kopfzeile <c>If</c> (RFC 4918, 10.4).</summary>
    public IReadOnlyList<DriveConditionList> Lists { get; init; } = [];

    /// <summary>Die Anfrage gilt nur für einen bestimmten Inhalt.</summary>
    public bool OnContent => Match.Count > 0 || NoneMatch.Count > 0 || Lists.Any(l => l.Conditions.Any(c => c.Tag is not null));

    /// <summary>Alle Sperren, die die Anfrage nennt.</summary>
    public IEnumerable<string> Tokens => Lists.SelectMany(l => l.Conditions).Where(c => c.Token is not null && !c.Not).Select(c => c.Token!);
}

/// <summary>Eine Liste: gilt, wenn alle ihre Bedingungen zutreffen.</summary>
/// <param name="Path">Eintrag, für den sie gilt; <c>null</c> = der der Anfrage.</param>
/// <param name="Conditions">Bedingungen.</param>
internal sealed record DriveConditionList(IReadOnlyList<string>? Path, IReadOnlyList<DriveCondition> Conditions);

/// <summary>Sperre oder Kennzeichen des Inhalts.</summary>
internal sealed record DriveCondition(bool Not, string? Token, string? Tag);

/// <summary>Datei der Ablage, aus der ein Inhalt stammt.</summary>
/// <param name="FileId">Datei.</param>
/// <param name="RevisionId">Revision; <c>null</c> bei einem Zwischenstand.</param>
/// <param name="Draft">Sie war nicht freigegeben.</param>
internal sealed record DriveOrigin(string FileId, string? RevisionId, bool Draft);

/// <summary>Zeile aus <c>clients_scratch</c>.</summary>
internal sealed class ScratchRow
{
    /// <summary>Vorübergehende Datei eines Programms.</summary>
    public const string Helper = "helper";

    /// <summary>Angekündigte Datei ohne Inhalt.</summary>
    public const string Blank = "blank";

    /// <summary>Vorübergehender Ordner eines Programms.</summary>
    public const string FolderKind = "folder";

    /// <summary>Eine Datei der Ablage, die das Programm zum Speichern beiseitegelegt hat; für diese Person hier unsichtbar.</summary>
    public const string Gone = "gone";

    public string Id { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Place { get; set; } = "";
    public string Name { get; set; } = "";
    public string NameKey { get; set; } = "";
    public string Kind { get; set; } = "";
    public string? ContentSha256 { get; set; }
    public long Size { get; set; }

    /// <summary>Beiseitegelegt: die Datei der Ablage. Hilfsdatei: die Datei, aus der ihr Inhalt stammt.</summary>
    public string? FileId { get; set; }

    /// <summary>Revision, aus der der Inhalt stammt; <c>null</c> bei einem Zwischenstand.</summary>
    public string? RevisionId { get; set; }

    /// <summary>Der Inhalt war beim Kopieren nicht freigegeben.</summary>
    public bool Draft { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>Zeile aus <c>clients_locks</c>.</summary>
internal sealed class LockRow
{
    public string Token { get; set; } = "";
    public string UserId { get; set; } = "";
    public string KeyId { get; set; } = "";
    public string Device { get; set; } = "";
    public string Place { get; set; } = "";
    public string NameKey { get; set; } = "";
    public string? FileId { get; set; }
    public string? Owner { get; set; }
    public int Seconds { get; set; }
    public bool MadeCheckout { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}
