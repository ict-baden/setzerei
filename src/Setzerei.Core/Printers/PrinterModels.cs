// SPDX-License-Identifier: MIT
using Plakette.Core.Model;
using Plakette.Core.Printing;
using Plakette.Core.Printing.Jobs;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printers;

/// <summary>Woher die Druckeinstellungen eines Druckers kommen.</summary>
public enum PrinterSettingsSource
{
    /// <summary>Es gelten die Werte des Etiketts.</summary>
    Label,

    /// <summary>Eigene Werte dieses Druckers.</summary>
    Own,

    /// <summary>Werte eines Druckprofils.</summary>
    Profile,
}

/// <summary>Druckeinstellungen, die den Werten des Etiketts vorgehen; <c>null</c> = Wert des Etiketts.</summary>
public sealed record PrintSettings
{
    /// <summary>Schwärzung 0 bis 30.</summary>
    public int? Darkness { get; init; }

    /// <summary>Geschwindigkeit in Zoll je Sekunde, 1 bis 14.</summary>
    public int? SpeedIps { get; init; }

    /// <summary>Was nach dem Druck geschieht.</summary>
    public PrintMode? PrintMode { get; init; }

    /// <summary>Verschiebung nach unten in mm, −15 bis 15.</summary>
    public double? TopShiftMm { get; init; }

    /// <summary>Verschiebung nach rechts in mm, −15 bis 15.</summary>
    public double? LeftShiftMm { get; init; }

    /// <summary>Um 180° gedreht.</summary>
    public bool? Rotate180 { get; init; }

    /// <summary>Art des Materials.</summary>
    public MediaType? Media { get; init; }

    internal static PrintSettings Checked(PrintSettings? value, Validation validation, string field = "settings")
    {
        value ??= new PrintSettings();
        if (value.Darkness is { } darkness) validation.Range($"{field}.darkness", darkness, 0, 30);
        if (value.SpeedIps is { } speed) validation.Range($"{field}.speedIps", speed, 1, 14);
        return value with { TopShiftMm = Shift("topShiftMm", value.TopShiftMm), LeftShiftMm = Shift("leftShiftMm", value.LeftShiftMm) };

        double? Shift(string name, double? shift)
        {
            if (shift is null) return null;
            if (double.IsFinite(shift.Value) && Math.Abs(shift.Value) <= 15) return Math.Round(shift.Value, 1, MidpointRounding.AwayFromZero);
            validation.Add($"{field}.{name}", "common.outOfRange", ("min", -15), ("max", 15));
            return null;
        }
    }

    internal PrinterOverrides? ToOverrides()
    {
        var overrides = new PrinterOverrides { Darkness = Darkness, SpeedIps = SpeedIps, PrintMode = PrintMode, TopShiftMm = TopShiftMm, LeftShiftMm = LeftShiftMm, Rotate180 = Rotate180, Media = Media };
        return overrides.IsEmpty ? null : overrides;
    }
}

/// <summary>Material, das gerade im Drucker liegt.</summary>
public sealed record PrinterMedia
{
    /// <summary>Breite in mm.</summary>
    public double? WidthMm { get; init; }

    /// <summary>Länge eines Etiketts in mm; bei Endlosmaterial ohne Bedeutung.</summary>
    public double? LengthMm { get; init; }

    /// <summary>Art des Materials.</summary>
    public MediaType? Media { get; init; }

    /// <summary>Druckverfahren.</summary>
    public PrintMethod? Method { get; init; }

    /// <summary>Bezeichnung, z. B. die Artikelnummer der Rolle.</summary>
    public string? Name { get; init; }

    internal static PrinterMedia? Checked(PrinterMedia? value, Validation validation)
    {
        if (value is null) return null;
        var media = value with
        {
            Name = validation.Text("loadedMedia.name", value.Name, LoadedMedia.MaxNameLength),
            WidthMm = Size("widthMm", value.WidthMm),
            LengthMm = value.Media == MediaType.Continuous ? null : Size("lengthMm", value.LengthMm),
        };
        return media == new PrinterMedia() ? null : media;

        double? Size(string name, double? mm)
        {
            if (mm is null) return null;
            if (LoadedMedia.Size(mm) is { } size) return size;
            validation.Add($"loadedMedia.{name}", "common.outOfRange", ("min", LoadedMedia.MinMm), ("max", LoadedMedia.MaxMm));
            return null;
        }
    }

    internal static PrinterMedia? Of(LoadedMedia? media) =>
        media is null ? null : new() { WidthMm = media.WidthMm, LengthMm = media.LengthMm, Media = media.Media, Method = media.Method, Name = media.Name };

    internal LoadedMedia ToPlakette() => new() { WidthMm = WidthMm, LengthMm = LengthMm, Media = Media, Method = Method, Name = Name };
}

/// <summary>Zustand eines Druckers für die Oberfläche.</summary>
public sealed record PrinterState
{
    /// <summary>Zustand in einem Wort.</summary>
    public required PrinterHealth Health { get; init; }

    /// <summary>Gründe als Textschlüssel, der schwerste zuerst.</summary>
    public required IReadOnlyList<string> Reasons { get; init; }

    /// <summary>Zeitpunkt der letzten Meldung.</summary>
    public DateTimeOffset? CheckedAt { get; init; }

    /// <summary>Seit wann dieser Zustand gilt.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>Technische Einzelheiten: Antwort oder Fehlercode des Geräts.</summary>
    public string? Detail { get; init; }

    /// <summary>Wer den Zustand festgestellt hat.</summary>
    public PrinterStatusOrigin? Origin { get; init; }
}

/// <summary>Woher eine Zustandsmeldung stammt.</summary>
public enum PrinterStatusOrigin
{
    /// <summary>Abfrage im eigenen Takt.</summary>
    Poll,

    /// <summary>Von Hand angestoßene Abfrage.</summary>
    Manual,

    /// <summary>Der Sender beim Drucken.</summary>
    Sender,

    /// <summary>Aus den Mitgliedern eines Verbunds.</summary>
    Members,
}

/// <summary>Drucker in Listen.</summary>
public record PrinterItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name, eindeutig im ganzen Server.</summary>
    public required string Name { get; init; }

    /// <summary>Bemerkung.</summary>
    public string? Description { get; init; }

    /// <summary>Standort.</summary>
    public string? Location { get; init; }

    /// <summary>Druckergruppe.</summary>
    public NamedRef? Group { get; init; }

    /// <summary>Weg zum Gerät.</summary>
    public required PrinterConnection Connection { get; init; }

    /// <summary>Adresse; bei einem Verbund leer. Mit <see cref="ViaComputer"/> gilt sie im Netz dieses Computers.</summary>
    public required string Address { get; init; }

    /// <summary>Der Server spricht den Drucker nicht selbst an, sondern der Agent eines anderen Computers.</summary>
    public bool ViaComputer { get; init; }

    /// <summary>Dieser Computer; fehlt, wenn der Anfragende ihn nicht sehen darf.</summary>
    public NamedRef? Computer { get; init; }

    /// <summary>Standort dieses Computers.</summary>
    public NamedRef? Site { get; init; }

    /// <summary>Druckersprache.</summary>
    public required PrinterLanguage Language { get; init; }

    /// <summary>Kennung der Gerätefamilie.</summary>
    public string? DeviceProfile { get; init; }

    /// <summary>Hersteller.</summary>
    public string? Manufacturer { get; init; }

    /// <summary>Modell.</summary>
    public string? Model { get; init; }

    /// <summary>Auflösung in dpi.</summary>
    public required int Dpi { get; init; }

    /// <summary>In Betrieb.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Warteschlange angehalten.</summary>
    public required bool Held { get; init; }

    /// <summary>Aufträge gehen an einen anderen Drucker.</summary>
    public bool Redirected { get; init; }

    /// <summary>Ziel der Umleitung; fehlt, wenn der Anfragende diesen Drucker nicht sehen darf.</summary>
    public NamedRef? RedirectTo { get; init; }

    /// <summary>Für Automatik gesperrt.</summary>
    public required bool BlockedForAutomation { get; init; }

    /// <summary>Schlagwörter.</summary>
    public required IReadOnlyList<string> Tags { get; init; }

    /// <summary>Zahl der Mitglieder eines Verbunds.</summary>
    public int MemberCount { get; init; }

    /// <summary>Woher die Druckeinstellungen kommen.</summary>
    public required PrinterSettingsSource SettingsSource { get; init; }

    /// <summary>Zustand.</summary>
    public required PrinterState Status { get; init; }

    /// <summary>Rechte des Anfragenden an diesem Drucker.</summary>
    public required IReadOnlyList<PrinterRight> Rights { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Mitglied eines Verbunds.</summary>
public sealed record PrinterMember(string Id, string Name, PrinterHealth Health, bool Enabled, bool Held);

/// <summary>Verknüpfte Drucker, die der Anfragende nicht sehen darf: nur ihre Zahl, nie Name oder Kennung.</summary>
/// <param name="Members">Weitere Mitglieder des Verbunds.</param>
/// <param name="MemberOf">Weitere Verbünde, zu denen der Drucker gehört.</param>
/// <param name="RedirectedFrom">Weitere Drucker, die hierher umleiten.</param>
public sealed record HiddenPrinters(int Members, int MemberOf, int RedirectedFrom);

/// <summary>Drucker mit allen Einstellungen.</summary>
public sealed record PrinterDetail : PrinterItem
{
    /// <summary>Fingerabdruck des Zertifikats (SHA-256, hexadezimal).</summary>
    public string? CertificateSha256 { get; init; }

    /// <summary>Druckköpfe nebeneinander.</summary>
    public required int Heads { get; init; }

    /// <summary>Breite eines Druckkopfs in mm.</summary>
    public double? HeadWidthMm { get; init; }

    /// <summary>Im Drucker geladene Schriften.</summary>
    public required IReadOnlyList<string> Fonts { get; init; }

    /// <summary>Warum die Warteschlange angehalten oder umgeleitet ist.</summary>
    public string? ControlReason { get; init; }

    /// <summary>Wer sie angehalten oder umgeleitet hat.</summary>
    public PrincipalRef? ControlledBy { get; init; }

    /// <summary>Wann.</summary>
    public DateTimeOffset? ControlledAt { get; init; }

    /// <summary>Wie ein Verbund seine Mitglieder nutzt.</summary>
    public required PrinterGroupMode GroupMode { get; init; }

    /// <summary>Mitglieder eines Verbunds in ihrer Reihenfolge.</summary>
    public required IReadOnlyList<PrinterMember> Members { get; init; }

    /// <summary>Verbünde, zu denen der Drucker gehört.</summary>
    public required IReadOnlyList<NamedRef> MemberOf { get; init; }

    /// <summary>Drucker, die ihre Aufträge hierher umleiten.</summary>
    public required IReadOnlyList<NamedRef> RedirectedFrom { get; init; }

    /// <summary>Was in den drei Listen fehlt, weil der Anfragende es nicht sehen darf.</summary>
    public required HiddenPrinters Hidden { get; init; }

    /// <summary>Eigene Druckeinstellungen.</summary>
    public required PrintSettings Settings { get; init; }

    /// <summary>Druckprofil bei <see cref="PrinterSettingsSource.Profile"/>.</summary>
    public NamedRef? PrintProfile { get; init; }

    /// <summary>Werte, die beim Druck gelten, aus eigenen Werten oder Druckprofil.</summary>
    public required PrintSettings EffectiveSettings { get; init; }

    /// <summary>Eingelegtes Material.</summary>
    public PrinterMedia? LoadedMedia { get; init; }

    /// <summary>Meldet seinen Zustand; sonst ist nur bekannt, ob er erreichbar ist.</summary>
    public required bool ReportsStatus { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }
}

/// <summary>Neuer oder geänderter Drucker; beim Ändern gelten nur angegebene Felder.</summary>
public sealed record PrinterInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Bemerkung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Standort.</summary>
    public Optional<string?> Location { get; init; }

    /// <summary>Druckergruppe; <c>null</c> = ohne.</summary>
    public Optional<string?> GroupId { get; init; }

    /// <summary>Weg zum Gerät.</summary>
    public Optional<PrinterConnection> Connection { get; init; }

    /// <summary>
    /// Adresse: <c>host[:port]</c>, bei LPR <c>host[:port]/warteschlange</c>, sonst Name der Warteschlange oder Datei.
    /// </summary>
    public Optional<string?> Address { get; init; }

    /// <summary>Computer, dessen Agent den Drucker anspricht; <c>null</c> = der Server selbst.</summary>
    public Optional<string?> ComputerId { get; init; }

    /// <summary>Fingerabdruck des Zertifikats bei TLS.</summary>
    public Optional<string?> CertificateSha256 { get; init; }

    /// <summary>Druckersprache.</summary>
    public Optional<PrinterLanguage> Language { get; init; }

    /// <summary>Kennung der Gerätefamilie; <c>null</c> = nach der Sprache.</summary>
    public Optional<string?> DeviceProfile { get; init; }

    /// <summary>Hersteller.</summary>
    public Optional<string?> Manufacturer { get; init; }

    /// <summary>Modell.</summary>
    public Optional<string?> Model { get; init; }

    /// <summary>Auflösung in dpi.</summary>
    public Optional<int> Dpi { get; init; }

    /// <summary>Druckköpfe nebeneinander, 1 bis 8.</summary>
    public Optional<int> Heads { get; init; }

    /// <summary>Breite eines Druckkopfs in mm bei mehreren Köpfen.</summary>
    public Optional<double?> HeadWidthMm { get; init; }

    /// <summary>Im Drucker geladene Schriften.</summary>
    public Optional<IReadOnlyList<string>> Fonts { get; init; }

    /// <summary>In Betrieb.</summary>
    public Optional<bool> Enabled { get; init; }

    /// <summary>Schlagwörter.</summary>
    public Optional<IReadOnlyList<string>> Tags { get; init; }

    /// <summary>Mitglieder eines Verbunds in ihrer Reihenfolge.</summary>
    public Optional<IReadOnlyList<string>> MemberIds { get; init; }

    /// <summary>Wie ein Verbund seine Mitglieder nutzt.</summary>
    public Optional<PrinterGroupMode> GroupMode { get; init; }

    /// <summary>Woher die Druckeinstellungen kommen.</summary>
    public Optional<PrinterSettingsSource> SettingsSource { get; init; }

    /// <summary>Eigene Druckeinstellungen (alle Werte).</summary>
    public Optional<PrintSettings?> Settings { get; init; }

    /// <summary>Druckprofil.</summary>
    public Optional<string?> PrintProfileId { get; init; }

    /// <summary>Eingelegtes Material.</summary>
    public Optional<PrinterMedia?> LoadedMedia { get; init; }
}

/// <summary>Was mit der Warteschlange geschieht.</summary>
public enum PrinterControlAction
{
    /// <summary>Anhalten: nimmt an, sendet nicht.</summary>
    Hold,

    /// <summary>Fortsetzen.</summary>
    Resume,

    /// <summary>Aufträge an einen anderen Drucker geben.</summary>
    Redirect,

    /// <summary>Umleitung beenden.</summary>
    EndRedirect,

    /// <summary>Für Automatik sperren.</summary>
    BlockAutomation,

    /// <summary>Für Automatik freigeben.</summary>
    AllowAutomation,
}

/// <summary>Eingriff in die Warteschlange.</summary>
public sealed record PrinterControl
{
    /// <summary>Was geschieht.</summary>
    public PrinterControlAction? Action { get; init; }

    /// <summary>Ziel bei <see cref="PrinterControlAction.Redirect"/>.</summary>
    public string? TargetId { get; init; }

    /// <summary>Warum, für andere sichtbar.</summary>
    public string? Reason { get; init; }
}

/// <summary>Sammelaktion auf Drucker.</summary>
public sealed record PrinterBulk
{
    /// <summary>
    /// <c>hold</c>, <c>resume</c>, <c>blockAutomation</c>, <c>allowAutomation</c>, <c>enable</c>, <c>disable</c>, <c>move</c>, <c>addTags</c>,
    /// <c>removeTags</c>, <c>assignProfile</c>, <c>check</c> oder <c>delete</c>.
    /// </summary>
    public string? Action { get; init; }

    /// <summary>Kennungen.</summary>
    public IReadOnlyList<string>? Ids { get; init; }

    /// <summary>Gruppe bei <c>move</c>; <c>null</c> = ohne.</summary>
    public string? GroupId { get; init; }

    /// <summary>Druckprofil bei <c>assignProfile</c>; <c>null</c> = Werte des Etiketts.</summary>
    public string? PrintProfileId { get; init; }

    /// <summary>Schlagwörter bei <c>addTags</c> und <c>removeTags</c>.</summary>
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>Grund bei <c>hold</c>.</summary>
    public string? Reason { get; init; }
}

/// <summary>Wechsel des Zustands.</summary>
public sealed record PrinterStatusChange
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Zeitpunkt.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Vorher.</summary>
    public required PrinterHealth From { get; init; }

    /// <summary>Nachher.</summary>
    public required PrinterHealth To { get; init; }

    /// <summary>Gründe als Textschlüssel.</summary>
    public required IReadOnlyList<string> Reasons { get; init; }

    /// <summary>Technische Einzelheiten.</summary>
    public string? Detail { get; init; }

    /// <summary>Wer es festgestellt hat.</summary>
    public PrinterStatusOrigin? Origin { get; init; }
}

/// <summary>Zahl der Drucker je Zustand.</summary>
public sealed record PrinterCounts
{
    /// <summary>Alle, auch stillgelegte.</summary>
    public int Total { get; init; }

    /// <summary>Bereit.</summary>
    public int Ready { get; init; }

    /// <summary>Druckt, braucht Aufmerksamkeit.</summary>
    public int Warning { get; init; }

    /// <summary>Kann nicht drucken.</summary>
    public int Error { get; init; }

    /// <summary>Nicht erreichbar.</summary>
    public int Offline { get; init; }

    /// <summary>Zustand nicht bekannt.</summary>
    public int Unknown { get; init; }

    /// <summary>Stillgelegt; in keinem der Zustände mitgezählt.</summary>
    public int Disabled { get; init; }

    /// <summary>Angehalten; zusätzlich zum Zustand.</summary>
    public int Held { get; init; }

    /// <summary>Umgeleitet; zusätzlich zum Zustand.</summary>
    public int Redirected { get; init; }
}
