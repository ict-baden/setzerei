// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printing;

/// <summary>
/// Welche Personen ein Betrachter bei Druckaufträgen sieht. Es gilt dieselbe Einstellung wie im Verlauf (<see cref="HistoryRecordingSettings"/>), mit einer
/// Ausnahme: Wer die Warteschlange betreut, sieht bei offenen und unklaren Aufträgen, wen er fragen muss. Wird nicht aufgezeichnet, wer druckt, nennt ein
/// abgeschlossener Auftrag niemanden mehr.
/// </summary>
internal sealed class JobPersons
{
    private const string Active = "(j.is_open = 1 OR j.state = 'unclear')";

    private readonly IAccess _access;
    private readonly PersonView _view;
    private readonly bool _recorded;

    private JobPersons(IAccess access, PersonView view, bool recorded) => (_access, _view, _recorded) = (access, view, recorded);

    /// <summary>Liest die Einstellung; der Server selbst sieht alles.</summary>
    public static async Task<JobPersons> ForAsync(IAccess access, HistoryRules rules, ISettings settings, CancellationToken ct = default)
    {
        if (access.Actor.Kind == ActorKind.System) return new JobPersons(access, new PersonView(true, access.Actor.Id), true);
        return new JobPersons(access, await rules.PersonsAsync(access, ct), (await settings.GetAsync<HistoryRecordingSettings>(ct)).RecordPersons);
    }

    /// <summary>Alle Namen in allen Aufträgen; dann darf auch danach gefiltert und gesucht werden.</summary>
    public bool All => _view.All && _recorded;

    /// <summary>
    /// SQL-Ausdruck für eine Spalte mit dem Auftraggeber, der <c>NULL</c> ergibt, wo der Betrachter ihn nicht sehen darf: So verrät auch ein Filter keine Namen.
    /// Braucht die Parameter <c>own</c> und <c>openGroups</c> aus <see cref="Args"/>.
    /// </summary>
    public string Column(string column, bool onBehalfOf = false)
    {
        if (All) return column;
        var active = _view.All ? "1 = 1" : _access.PrinterGroups(PrinterRight.Jobs).Sql("j.printer_group_id", "openGroups").Condition;
        var program = onBehalfOf ? "" : " OR j.created_by NOT LIKE 'user|%'";
        return $"(CASE WHEN j.created_by_id = @own{program} OR ({Active} AND {active}) THEN {column} END)";
    }

    /// <summary>Parameter zu <see cref="Column"/>.</summary>
    public IEnumerable<KeyValuePair<string, object?>> Args =>
    [
        KeyValuePair.Create<string, object?>("own", _access.Actor.Id ?? ""),
        KeyValuePair.Create<string, object?>("openGroups", _access.PrinterGroups(PrinterRight.Jobs).Sql("j.printer_group_id", "openGroups").Value),
    ];

    /// <summary>Der Auftrag, wie der Betrachter ihn sehen darf.</summary>
    public PrintJobInfo Show(PrintJobInfo job)
    {
        var creator = Shows(job.CreatedBy, job);
        var confirmer = Shows(job.ConfirmedBy, job);
        var customer = job.OnBehalfOf is null || Others(job) || (job.CreatedBy.Id is not null && job.CreatedBy.Id == _view.OwnId);
        if (creator && confirmer && customer) return job;
        return job with
        {
            CreatedBy = creator ? job.CreatedBy : Hidden, OnBehalfOf = customer ? job.OnBehalfOf : null, ConfirmedBy = confirmer ? job.ConfirmedBy : Hidden, PersonHidden = true,
        };
    }

    /// <summary>Eine Person aus dem Verlauf des Auftrags oder ein Platzhalter ohne Namen.</summary>
    public PrincipalRef? Show(PrincipalRef? person, PrintJobInfo job) => Shows(person, job) ? person : Hidden;

    private static readonly PrincipalRef Hidden = new(null, "", ActorKind.User);

    private bool Shows(PrincipalRef? person, PrintJobInfo job) => (_view with { All = false }).Shows(person) || Others(job);

    private bool Others(PrintJobInfo job) =>
        All || ((PrintJobStates.IsOpen(job.State) || job.State == PrintJobState.Unclear) && (_view.All || _access.HasPrinterGroup(job.PrinterGroupId, PrinterRight.Jobs)));
}
