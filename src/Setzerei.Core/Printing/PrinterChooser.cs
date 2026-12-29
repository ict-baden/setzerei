// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Plakette.Core.Model;
using Plakette.Core.Printing;
using Plakette.Core.Printing.Languages;
using Setzerei.Core.Data;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printing;

/// <summary>Gewählter Drucker eines Auftrags.</summary>
/// <param name="Requested">Drucker oder Verbund, den der Aufrufer genannt hat.</param>
/// <param name="Device">Gerät, in dessen Warteschlange der Auftrag kommt.</param>
/// <param name="Members">Bei einem Verbund alle Geräte, auf die er noch wechseln darf (mit <paramref name="Device"/>), sonst leer.</param>
/// <param name="Redirected">Eine Umleitung hat ihn hierher gebracht; sie gilt nur einmal.</param>
internal sealed record PrinterChoice(PrinterInfo Requested, PrinterInfo Device, IReadOnlyList<string> Members, bool Redirected)
{
    /// <summary>Schreibt die Wahl in einen Auftrag.</summary>
    public void ApplyTo(JobRow row)
    {
        row.PlaceOn(Device);
        row.RequestedPrinterId = Requested.Id;
        row.RequestedPrinterName = Requested.Name;
        row.MemberIds = Members.Count == 0 ? null : SetzereiJson.Write(Members);
        row.TriedIds = null;
        row.Redirected = Redirected;
    }
}

/// <summary>Findet zu einem genannten Drucker das Gerät: Umleitung (höchstens eine), Wahl im Verbund, Eignung für vorhandene Druckdaten.</summary>
internal sealed class PrinterChooser(Db db, IPrinterDirectory? directory = null, IPrinterStatusSource? status = null)
{
    private readonly ConcurrentDictionary<string, int> _turns = new(StringComparer.Ordinal);

    /// <summary>Verzeichnis der Drucker; ohne Druckerverwaltung gibt es keinen Drucker.</summary>
    public IPrinterDirectory Directory => directory ?? throw CommonErrors.NotFound.Error();

    /// <summary>
    /// Wählt das Gerät. Das Druckrecht gilt für den genannten Drucker und im Verbund für jedes Mitglied; ein umgeleiteter Auftrag folgt der
    /// Umleitung, die jemand mit Recht dazu eingerichtet hat.
    /// </summary>
    /// <param name="access">Rechte.</param>
    /// <param name="idOrName">Kennung oder Name.</param>
    /// <param name="source">Herkunft; Automatik darf gesperrte Drucker nicht benutzen.</param>
    /// <param name="fits">Fertige Druckdaten, zu denen das Gerät passen muss.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<PrinterChoice> ChooseAsync(IAccess access, string idOrName, PrintSource source, DataShape? fits, CancellationToken ct)
    {
        var requested = await FindAsync(access, idOrName, ct);
        Require(requested, source);
        var target = requested;
        var redirected = false;
        if (requested.RedirectToId is { } other)
        {
            target = (await GetAsync([other], ct)).GetValueOrDefault(other) ?? throw PrintingErrors.PrinterDisabled.With(("printer", requested.Name));
            Require(target, source);
            redirected = true;
        }
        if (target.Connection != PrinterConnection.Group)
        {
            if (fits?.Fits(target) == false) throw PrintingErrors.Incompatible.ForField("printer", null, ("printer", target.Name));
            return new PrinterChoice(requested, target, [], redirected);
        }

        var all = await GetAsync(target.MemberIds, ct);
        var allowed = target.MemberIds.Select(id => all.GetValueOrDefault(id)).OfType<PrinterInfo>()
            .Where(m => m.Connection != PrinterConnection.Group && m.Enabled && !(m.BlockedForAutomation && source == PrintSource.Automation) && access.HasPrinterGroup(m.GroupId, PrinterRight.Print)).ToList();
        if (allowed.Count == 0) throw PrintingErrors.GroupEmpty.With(("printer", target.Name));
        var usable = fits is null ? allowed : allowed.Where(fits.Fits).ToList();
        if (usable.Count == 0) throw PrintingErrors.Incompatible.ForField("printer", null, ("printer", target.Name));
        var states = status is null ? new Dictionary<string, PrinterStatusInfo>() : await status.GetAsync([.. usable.Select(m => m.Id)], ct);
        var order = target.GroupMode == PrinterGroupMode.RoundRobin ? Rotate(usable, _turns.AddOrUpdate(target.Id, 0, (_, turn) => unchecked(turn + 1) & int.MaxValue)) : usable;
        var device = order.FirstOrDefault(m => !m.Held && states.GetValueOrDefault(m.Id)?.CanReceive != false) ?? order.FirstOrDefault(m => !m.Held) ?? order[0];
        // Wechseln darf der Auftrag später nur zu Geräten, die dieselben Druckdaten verstehen.
        return new PrinterChoice(requested, device, [.. usable.Where(m => m.Language == device.Language && m.Dpi == device.Dpi).Select(m => m.Id)], redirected);
    }

    /// <summary>Der in der Vorlage hinterlegte Drucker, auf dem der Handelnde drucken darf; <c>null</c>, wenn keiner passt.</summary>
    public async Task<string?> StoredAsync(IAccess access, LabelSetup? setup, CancellationToken ct)
    {
        if (setup is null || directory is null) return null;
        foreach (var binding in new[] { setup.Printer }.Concat(setup.AlternativePrinters).OfType<PrinterBinding>())
        {
            foreach (var name in new[] { binding.PrinterId, binding.PrinterName })
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                try
                {
                    var printer = await directory.FindAsync(access, name, PrinterRight.Print, ct);
                    if (printer.Enabled) return printer.Id;
                }
                catch (ApiException ex) when (ex.Status is 403 or 404)
                {
                    // Vorlagen nennen oft Drucker anderer Standorte; der nächste zählt.
                }
            }
        }
        return null;
    }

    private async Task<PrinterInfo> FindAsync(IAccess access, string idOrName, CancellationToken ct)
    {
        try
        {
            return await Directory.FindAsync(access, idOrName, PrinterRight.Print, ct);
        }
        catch (ApiException ex) when (ex.Status == 404)
        {
            throw new Validation().Add("printer", "printing.printerUnknown", ("printer", idOrName)).ToException();
        }
    }

    private Task<IReadOnlyDictionary<string, PrinterInfo>> GetAsync(IReadOnlyCollection<string> ids, CancellationToken ct) => db.ReadAsync(r => Directory.GetAsync(r, ids), ct);

    private static void Require(PrinterInfo printer, PrintSource source)
    {
        if (!printer.Enabled) throw PrintingErrors.PrinterDisabled.With(("printer", printer.Name));
        if (printer.BlockedForAutomation && source == PrintSource.Automation) throw PrintingErrors.AutomationBlocked.With(("printer", printer.Name));
    }

    private static List<PrinterInfo> Rotate(List<PrinterInfo> members, int turn) => [.. members.Skip(turn % members.Count), .. members.Take(turn % members.Count)];
}

/// <summary>Sprache und Auflösung fertiger Druckdaten.</summary>
/// <param name="Data">Sprache der Daten.</param>
/// <param name="Label">Sprache, an die die Vorlage gebunden ist; <c>null</c> bei Rohdaten.</param>
/// <param name="Dpi">Auflösung, für die sie erzeugt wurden; 0 = unbekannt.</param>
internal sealed record DataShape(PrinterLanguage Data, PrinterLanguage? Label, int Dpi)
{
    /// <summary>Druckdaten eines vorhandenen Auftrags.</summary>
    public static DataShape Of(JobRow row) => new(row.DataLanguage, row.BoundLanguage, row.Dpi);

    /// <summary>Der Drucker versteht die Daten und druckt sie in derselben Größe.</summary>
    public bool Fits(PrinterInfo printer) => (Dpi == 0 || printer.Dpi == Dpi) && PrinterLanguages.DataRefusal(printer.Definition, Data, Label) is null;
}
