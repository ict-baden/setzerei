// SPDX-License-Identifier: MIT
namespace Setzerei.Core.Printers;

/// <summary>Fehler des Moduls <c>printers</c> (3000–3499).</summary>
public static class PrinterErrors
{
    /// <summary>Der Drucker ist Mitglied eines Verbunds oder Ziel einer Umleitung.</summary>
    public static readonly ErrorCode InUse = new(409, "SET-3001", "printers.inUse");

    /// <summary>Die Gruppe enthält noch Drucker oder Gruppen.</summary>
    public static readonly ErrorCode GroupNotEmpty = new(409, "SET-3002", "printers.groupNotEmpty");

    /// <summary>Drucker benutzen das Druckprofil noch.</summary>
    public static readonly ErrorCode ProfileInUse = new(409, "SET-3003", "printers.profileInUse");

    /// <summary>Ein anderer Drucker hat dieselbe Adresse.</summary>
    public static readonly ErrorCode AddressTaken = new(409, "SET-3004", "printers.addressTaken");

    /// <summary>Ein Verbund hat keine eigene Warteschlange.</summary>
    public static readonly ErrorCode NoQueue = new(409, "SET-3005", "printers.noQueue");

    /// <summary>Andere Drucker, die zu diesem passen müssen, haben eine andere Sprache oder Auflösung.</summary>
    public static readonly ErrorCode Incompatible = new(409, "SET-3006", "printers.incompatible");

    /// <summary>Das Netz ist nicht zum Durchsuchen freigegeben.</summary>
    public static readonly ErrorCode NetworkNotAllowed = new(422, "SET-3010", "printers.networkNotAllowed");

    /// <summary>Es läuft schon eine Suche.</summary>
    public static readonly ErrorCode DiscoveryRunning = new(409, "SET-3011", "printers.discoveryRunning");

    /// <summary>Die Verbindung zum Drucker ist gerade belegt.</summary>
    public static readonly ErrorCode Busy = new(409, "SET-3020", "printers.busy");

    /// <summary>Die Tabelle lässt sich nicht lesen.</summary>
    public static readonly ErrorCode ImportUnreadable = new(422, "SET-3030", "printers.importUnreadable");
}
