// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Globalization;
using Plakette.Core.Devices;
using Plakette.Core.Devices.Profiles;
using Plakette.Core.Model;
using Plakette.Core.Printing.Languages;

namespace Setzerei.Core.Printers;

/// <summary>Druckersprache, die der Server erzeugen kann.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name.</param>
/// <param name="ReportsStatus">Drucker dieser Sprache melden ihren Zustand; sonst ist nur bekannt, ob sie erreichbar sind.</param>
/// <param name="SystemOnly">Nur über eine Warteschlange des Betriebssystems.</param>
/// <param name="DefaultDeviceProfile">Gerätefamilie, die ohne Angabe gilt.</param>
public sealed record PrinterLanguageOption(PrinterLanguage Id, string Name, bool ReportsStatus, bool SystemOnly, string? DefaultDeviceProfile);

/// <summary>Gerätefamilie: was ein Drucker kann.</summary>
public sealed record DeviceProfileOption
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Druckersprache.</summary>
    public required PrinterLanguage Language { get; init; }

    /// <summary>Hersteller; leer bei allgemeinen Familien.</summary>
    public string? Manufacturer { get; init; }

    /// <summary>Mögliche Auflösungen in dpi.</summary>
    public required IReadOnlyList<int> Resolutions { get; init; }

    /// <summary>Größte Druckbreite in mm.</summary>
    public double? MaxPrintWidthMm { get; init; }

    /// <summary>Größte Etikettenlänge in mm.</summary>
    public required double MaxLabelLengthMm { get; init; }

    /// <summary>Meldet den Zustand.</summary>
    public required bool ReportsStatus { get; init; }

    /// <summary>Schreibt RFID-Etiketten.</summary>
    public required bool Rfid { get; init; }

    /// <summary>Was bei dieser Familie zu beachten ist.</summary>
    public string? Hint { get; init; }
}

/// <summary>Auswahl für das Einrichten von Druckern, in der Sprache der Anfrage.</summary>
public sealed record PrinterOptions(IReadOnlyList<PrinterLanguageOption> Languages, IReadOnlyList<DeviceProfileOption> DeviceProfiles, IReadOnlyList<int> Resolutions);

/// <summary>Sprachen und Gerätefamilien aus Plakette. Deren Texte richten sich nach der Kultur des Ablaufs, nicht nach der des Servers.</summary>
internal sealed class PrinterCatalog
{
    private static readonly int[] CommonResolutions = [180, 203, 300, 360, 600];
    private readonly ConcurrentDictionary<string, PrinterOptions> _options = new(StringComparer.Ordinal);

    public PrinterOptions Options(string language) => _options.GetOrAdd(language, Build);

    /// <summary>Die Gerätefamilie passt zur Sprache.</summary>
    public static PrinterProfile? Profile(string? id, PrinterLanguage language) => PrinterProfiles.Find(id) is { } profile && profile.Language == language ? profile : null;

    /// <summary>Sprache, für die der Server Druckdaten erzeugt.</summary>
    public static bool IsKnown(PrinterLanguage language) => PrinterLanguageCatalog.IsImplemented(language);

    /// <summary>Führt etwas mit den Texten von Plakette in einer Sprache aus; nur ohne <c>await</c> darin.</summary>
    public static T InLanguage<T>(string language, Func<T> action)
    {
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            return action();
        }
        catch (CultureNotFoundException)
        {
            return action(); // ohne Kulturdaten: englische Texte
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    private static PrinterOptions Build(string language) => InLanguage(language, () => new PrinterOptions(
        [
            .. PrinterLanguageCatalog.Implemented.Select(l => new PrinterLanguageOption(l.Language, l.DisplayName(), l.Status is not null, l.Language == PrinterLanguage.Raster, l.DefaultProfileId)),
        ],
        [
            .. PrinterProfiles.All.Where(p => PrinterLanguageCatalog.IsImplemented(p.Language)).Select(p => new DeviceProfileOption
            {
                Id = p.Id, Name = p.DisplayName, Language = p.Language, Manufacturer = Blank(PrinterFamilies.ForProfile(p.Id)?.Manufacturer), Resolutions = p.Resolutions, MaxPrintWidthMm = p.MaxPrintWidthMm,
                MaxLabelLengthMm = p.MaxLabelLengthMm, ReportsStatus = p.Query, Rfid = p.Rfid, Hint = Blank(p.Notes?.Hint?.Invoke()),
            }),
        ],
        [.. CommonResolutions.Concat(PrinterProfiles.All.SelectMany(p => p.Resolutions)).Distinct().Order()]));

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
}
