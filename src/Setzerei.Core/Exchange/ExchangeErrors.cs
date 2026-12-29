// SPDX-License-Identifier: MIT
namespace Setzerei.Core.Exchange;

/// <summary>Fehler des Austauschs mit anderen Servern und Beständen (7500–7599).</summary>
public static class ExchangeErrors
{
    /// <summary>Schlüssel für den Abgleich unbekannt, widerrufen oder abgelaufen.</summary>
    public static readonly ErrorCode KeyInvalid = new(401, "SET-7500", "exchange.keyInvalid");

    /// <summary>Dieser Inhalt gehört nicht zu dem, was der Schlüssel zeigt.</summary>
    public static readonly ErrorCode NotOffered = new(404, "SET-7501", "exchange.notOffered");

    /// <summary>Quelle nicht erreichbar.</summary>
    public static readonly ErrorCode Unreachable = new(502, "SET-7510", "exchange.unreachable");

    /// <summary>Dem Zertifikat der Quelle wird nicht vertraut.</summary>
    public static readonly ErrorCode Certificate = new(502, "SET-7511", "exchange.certificate");

    /// <summary>Die Quelle nimmt den Schlüssel nicht an.</summary>
    public static readonly ErrorCode KeyRejected = new(502, "SET-7512", "exchange.keyRejected");

    /// <summary>Unter der Adresse antwortet keine Setzerei.</summary>
    public static readonly ErrorCode NotSetzerei = new(502, "SET-7513", "exchange.notSetzerei");

    /// <summary>Die Quelle spricht eine neuere Fassung des Abgleichs.</summary>
    public static readonly ErrorCode TooNew = new(502, "SET-7514", "exchange.tooNew");

    /// <summary>Die Quelle ist dieser Server selbst oder eine Kopie seiner Daten.</summary>
    public static readonly ErrorCode SameServer = new(409, "SET-7515", "exchange.sameServer");

    /// <summary>Unter der Adresse antwortet ein anderer Server als bisher.</summary>
    public static readonly ErrorCode OtherServer = new(409, "SET-7516", "exchange.otherServer");

    /// <summary>Inhalt beschädigt angekommen.</summary>
    public static readonly ErrorCode Damaged = new(502, "SET-7517", "exchange.damaged");

    /// <summary>Die Quelle hat mit einem Fehler geantwortet.</summary>
    public static readonly ErrorCode SourceFailed = new(502, "SET-7518", "exchange.sourceFailed");

    /// <summary>Die Antwort der Quelle ist größer als erlaubt.</summary>
    public static readonly ErrorCode AnswerTooLarge = new(502, "SET-7519", "exchange.answerTooLarge");

    /// <summary>Für diese Quelle läuft schon ein Abgleich.</summary>
    public static readonly ErrorCode RunActive = new(409, "SET-7520", "exchange.runActive");

    /// <summary>In diesem Zustand geht das nicht.</summary>
    public static readonly ErrorCode RunState = new(409, "SET-7521", "exchange.runState");

    /// <summary>Quelle ist abgeschaltet.</summary>
    public static readonly ErrorCode SourceOff = new(409, "SET-7522", "exchange.sourceOff");

    /// <summary>Seit der Vorschau hat sich hier etwas geändert.</summary>
    public static readonly ErrorCode ChangedMeanwhile = new(409, "SET-7523", "exchange.changedMeanwhile");

    /// <summary>Verweise ohne Zuordnung.</summary>
    public static readonly ErrorCode Unmapped = new(409, "SET-7524", "exchange.unmapped");

    /// <summary>Ein Eintrag mit diesem Namen besteht schon und gehört nicht zum Abgleich.</summary>
    public static readonly ErrorCode ObjectExists = new(409, "SET-7525", "exchange.objectExists");

    /// <summary>Die Quelle bietet das Geplante nicht mehr an: Freigabe zurückgenommen oder gelöscht.</summary>
    public static readonly ErrorCode Withdrawn = new(409, "SET-7526", "exchange.withdrawn");

    /// <summary>Die Quelle bietet inzwischen einen anderen Stand an als beim Vergleich.</summary>
    public static readonly ErrorCode Superseded = new(409, "SET-7527", "exchange.superseded");

    /// <summary>Ordner oder Datei verwaltet der Abgleich.</summary>
    public static readonly ErrorCode Protected = new(409, "SET-7530", "exchange.protected");

    /// <summary>Datei ist kein lesbares ZIP-Archiv.</summary>
    public static readonly ErrorCode ArchiveInvalid = new(422, "SET-7540", "exchange.archiveInvalid");

    /// <summary>Archiv oder Bestand ist zu groß.</summary>
    public static readonly ErrorCode TooMuch = new(422, "SET-7541", "exchange.tooMuch");

    /// <summary>Ordner auf dem Server ist nicht freigegeben oder nicht lesbar.</summary>
    public static readonly ErrorCode FolderNotAllowed = new(422, "SET-7542", "exchange.folderNotAllowed");

    /// <summary>Übernahme ist in diesem Zustand nicht möglich.</summary>
    public static readonly ErrorCode ImportState = new(409, "SET-7543", "exchange.importState");

    /// <summary>Datei des Bestands ließ sich nicht lesen.</summary>
    public static readonly ErrorCode FileUnreadable = new(422, "SET-7544", "exchange.fileUnreadable");
}
