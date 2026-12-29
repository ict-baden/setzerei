// SPDX-License-Identifier: MIT
using Plakette.Core.Data;
using Plakette.Core.Data.Databases;
using Plakette.Core.Model;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Variables;

/// <summary>
/// Globale Variablen und Zähler, die alle Vorlagen gemeinsam nutzen. Umgesetzt von <c>variables</c>. Ausgetauscht werden die Typen von
/// Plakette, damit dessen Daten-Engine unverändert damit rechnet (<c>DataContext.Globals</c>).
/// </summary>
public interface IGlobalVariables
{
    /// <summary>
    /// Aktuelle Stände für Vorschau und Prüfung, ohne etwas zu verändern; Namen ohne Rücksicht auf Groß-/Kleinschreibung, unbekannte fehlen.
    /// </summary>
    Task<IReadOnlyDictionary<string, GlobalVariable>> ReadAsync(IReadOnlyCollection<string> names, CancellationToken ct = default);

    /// <summary>
    /// Reserviert für einen Auftrag. Sperrt die Variablen in fester Reihenfolge, gibt <paramref name="advance"/> die Stände davor und speichert,
    /// was es zurückgibt. <paramref name="advance"/> rechnet nur (<c>LabelDataEngine.Finish(menge).Globals</c>), denn die Schreibtransaktion ist offen.
    /// </summary>
    /// <remarks>
    /// Nummern werden danach nie zurückgegeben: Lücken sind erlaubt, Doppelte nicht. Deshalb Werte und Vorlage vorher mit
    /// <see cref="ReadAsync"/> vollständig prüfen und die Druckdaten mit <see cref="GlobalReservation.Before"/> erzeugen.
    /// <para>
    /// <c>Finish</c> nennt nur Zähler, die auf dem Etikett stehen, und am Ende eines Zählers seine letzte Nummer als verbraucht. Ob alle Nummern
    /// reichen, prüft <paramref name="advance"/> selbst (<see cref="GlobalCounters.Advance"/> tut es); fehlt ein Zähler im Ergebnis, wird nichts
    /// reserviert (SET-6003).
    /// </para>
    /// </remarks>
    Task<GlobalReservation> ReserveAsync(
        DbTx tx, Actor actor, IReadOnlyCollection<string> names, Func<IReadOnlyDictionary<string, GlobalVariable>, IReadOnlyDictionary<string, GlobalVariable>> advance);

    /// <summary>Setzt den Wert einer Variablen (Automatik, API) mit Eintrag im Systemverlauf; Recht <see cref="Permissions.VariablesManage"/>.</summary>
    Task SetAsync(DbTx tx, IAccess access, string name, string value);
}

/// <summary>Datenverbindung ohne Zugangsdaten.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name, unter dem Vorlagen sie ansprechen.</param>
/// <param name="Kind">Art der Datenbank, z. B. <c>postgreSql</c>.</param>
/// <param name="Enabled">Eingeschaltet.</param>
public sealed record DataConnectionInfo(string Id, string Name, string Kind, bool Enabled);

/// <summary>
/// Vom Verwalter eingetragene Datenverbindungen – die einzigen Ziele, die eine Vorlage oder Automatik erreicht. Umgesetzt von <c>variables</c>.
/// </summary>
public interface IDataConnections
{
    /// <summary>Verbindungen nach Kennung oder Name; unbekannte und ausgeschaltete fehlen.</summary>
    Task<IReadOnlyDictionary<string, DataConnectionInfo>> FindAsync(IReadOnlyCollection<string> idsOrNames, CancellationToken ct = default);

    /// <summary>
    /// Umgebung für <c>DatabaseJob.Load</c>, die nur diese Verbindungen kennt: Ziel und Anmeldung kommen vom Verwalter, nie aus der Vorlage;
    /// eigene SQL-Abfragen sind nur erlaubt, wenn die Verbindung es zulässt. Benutzen und danach freigeben (löscht Anmeldedaten im Speicher).
    /// </summary>
    Task<IDataConnectionScope> OpenAsync(IReadOnlyCollection<string> connectionIds, int maxRecords, CancellationToken ct = default);

    /// <summary>
    /// Liest Zeilen einer Tabelle, Ansicht oder Datei. Prüft keine Rechte: Der Aufrufer reicht nur Verbindungen, Tabellen und Spalten weiter, die
    /// jemand mit dem Recht an Datenverbindungen freigegeben hat. Werte gehen als Parameter an die Datenbank, nie in den SQL-Text. Wirft SET-6020
    /// (unbekannt oder ausgeschaltet), SET-6022 (nicht erreichbar) oder SET-6028 (Spalte fehlt), sonst wie bei einem Druck mit Daten.
    /// </summary>
    Task<DataRows> ReadAsync(string connectionId, DataQuery query, CancellationToken ct = default) => throw new NotSupportedException();

    /// <summary>
    /// Führt eine Änderung aus und liefert die Anzahl betroffener Zeilen. Nur Verbindungen zu einem Server, bei denen der Verwalter es erlaubt,
    /// sonst SET-6027. Prüft keine Rechte. Nach einem Abbruch der Verbindung ist offen, ob die Änderung gilt.
    /// </summary>
    Task<int> WriteAsync(string connectionId, DataWrite write, CancellationToken ct = default) => throw new NotSupportedException();

    /// <summary>
    /// So viele Zeilen träfe eine Änderung mit diesem Schlüssel. Damit lässt sich vorher prüfen, ob eine gelesene Zeile wiederzufinden ist; gelesen
    /// wird nur. Bei Dateien SET-6027, sonst die Fehler von <see cref="ReadAsync"/>. Prüft keine Rechte.
    /// </summary>
    Task<int> CountAsync(string connectionId, string table, IReadOnlyDictionary<string, string> key, CancellationToken ct = default) => throw new NotSupportedException();
}

/// <summary>Geöffnete Umgebung für einen Vorgang.</summary>
public interface IDataConnectionScope : IDisposable
{
    /// <summary>Umgebung für Plakette.</summary>
    DatabaseContext Context { get; }

    /// <summary>
    /// Vor <c>DatabaseJob.Load</c> aufrufen: weist Datenbanken der Vorlage ab, die nicht auf eine Verbindung dieser Umgebung verweisen (SET-6023,
    /// auch Dateien und Server, die in der Vorlage selbst stehen), und eigene SQL-Abfragen, wenn die Verbindung keine erlaubt (SET-6024).
    /// Erlaubte Abfragen gelten danach in <see cref="Context"/> als bestätigt; ohne diesen Aufruf laufen sie nie.
    /// </summary>
    void Check(LabelDocument document)
    {
    }
}

/// <summary>Ersetzungen, die Eingangswerte der Automatik vereinheitlichen (z. B. Druckernamen fremder Programme). Umgesetzt von <c>variables</c>.</summary>
public interface IReplacements
{
    /// <summary>
    /// Wert nach der Tabelle <paramref name="table"/> (Name oder Kennung) ersetzt; ohne Treffer der Wert selbst. Eine fehlende oder
    /// ausgeschaltete Tabelle ergibt SET-6030, damit ein Tippfehler nicht still den falschen Drucker trifft.
    /// </summary>
    Task<string> ApplyAsync(string table, string value, CancellationToken ct = default);
}
