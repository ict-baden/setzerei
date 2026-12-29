// SPDX-License-Identifier: MIT
using Plakette.Core.Model;
using Plakette.Core.Printing;

namespace Setzerei.Core.Printers;

/// <summary>Weg zum Drucker.</summary>
public enum PrinterConnection
{
    /// <summary>TCP, meist Port 9100.</summary>
    Network,

    /// <summary>TCP mit TLS, gebunden an den Fingerabdruck des Zertifikats.</summary>
    Tls,

    /// <summary>LPR/LPD, Port 515.</summary>
    Lpr,

    /// <summary>Warteschlange des Betriebssystems (CUPS).</summary>
    System,

    /// <summary>Verbund mehrerer Drucker.</summary>
    Group,

    /// <summary>Datei; nur für Tests und Demo.</summary>
    File,
}

/// <summary>Zustand des Geräts.</summary>
public enum PrinterHealth
{
    /// <summary>Noch nicht abgefragt oder nicht abfragbar; Senden ist erlaubt.</summary>
    Unknown,

    /// <summary>Bereit.</summary>
    Ready,

    /// <summary>Druckt, braucht aber Aufmerksamkeit.</summary>
    Warning,

    /// <summary>Kann nicht drucken: kein Material, Kopf offen, angehalten.</summary>
    Error,

    /// <summary>Nicht erreichbar.</summary>
    Offline,
}

/// <summary>Was Sender und Zustandsabfrage über ein Gerät wissen müssen.</summary>
/// <param name="Id">Kennung des Druckers.</param>
/// <param name="Connection">Weg zum Gerät.</param>
/// <param name="Address">Adresse des Weges.</param>
/// <param name="CertificateSha256">Fingerabdruck bei <see cref="PrinterConnection.Tls"/>.</param>
/// <param name="ComputerId">Computer mit Agent, über den der Weg führt; <c>null</c> = unmittelbar von hier.</param>
/// <param name="Language">Druckersprache; bestimmt, wie nach dem Zustand gefragt wird.</param>
/// <param name="ProfileId">Gerätefamilie.</param>
internal sealed record PrinterTarget(
    string Id, PrinterConnection Connection, string Address, string? CertificateSha256 = null, string? ComputerId = null, PrinterLanguage Language = PrinterLanguage.Zpl, string? ProfileId = null)
{
    /// <summary>Weg und Adresse: Was dorthin ging, kann nur bestätigen, wer noch dort ist.</summary>
    public string Key => ComputerId is null ? $"{EnumText.Of(Connection)}:{Address}" : $"{ComputerId}/{EnumText.Of(Connection)}:{Address}";

    /// <summary>Beschreibung für Plakette, so weit die Zustandsabfrage sie braucht.</summary>
    public PrinterDefinition Definition => new(Id, Id, Connection == PrinterConnection.System ? PrinterKind.System : PrinterKind.Network, Address)
    {
        Language = Language, ProfileId = ProfileId, CertificateSha256 = Connection == PrinterConnection.Tls ? CertificateSha256 : null,
    };
}
