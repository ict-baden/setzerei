// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Security;

namespace Setzerei.Core.Approval;

/// <summary>Wer welchen Wechsel vornehmen darf.</summary>
internal static class ApprovalRules
{
    /// <summary>
    /// Grund, warum der Handelnde diesen Wechsel nicht vornehmen darf, oder <c>null</c>. Die Vier-Augen-Regel gilt auch für Administratoren:
    /// Wer sie aufheben will, ändert den Ablauf, und das steht im Systemverlauf.
    /// </summary>
    /// <param name="access">Handelnder.</param>
    /// <param name="transition">Übergang.</param>
    /// <param name="folderId">Ordner der Datei.</param>
    /// <param name="state">Jetziger Stand.</param>
    /// <param name="participants">Beteiligte des Durchlaufs.</param>
    public static ErrorInfo? Refusal(IAccess access, WorkflowTransition transition, string? folderId, StateRow state, IReadOnlyList<NamedRef> participants)
    {
        if (!HasRole(access, transition) || !access.HasFolder(folderId, FolderRight.ReadDrafts)) return ApprovalErrors.RoleMissing.Error().ToInfo();
        if (transition.OtherPerson == OtherPersonRule.None || access.Actor.Kind == ActorKind.System) return null;
        if (access.Actor.Kind != ActorKind.User) return ApprovalErrors.PersonRequired.Error().ToInfo();
        var me = access.Actor.Id;
        var involved = transition.OtherPerson == OtherPersonRule.WholeRun ? participants.Any(p => p.Id == me) : state.ChangedById == me || state.AuthorId == me;
        return involved ? ApprovalErrors.OtherPerson.Error().ToInfo() : null;
    }

    /// <summary>Hat eine der Rollen des Übergangs.</summary>
    public static bool HasRole(IAccess access, WorkflowTransition transition) => access.IsAdministrator || transition.RoleIds.Any(access.RoleIds.Contains);

    /// <summary>
    /// Übergänge, mit denen es vorangeht: aus einem gesperrten Schritt alles außer der Rückgabe in die Arbeit. Führt aus ihm nichts weiter,
    /// zählt jeder.
    /// </summary>
    public static IReadOnlyList<WorkflowTransition> Forward(Workflow workflow, WorkflowStep step)
    {
        var all = workflow.From(step.Id).ToList();
        var forward = all.Where(t => workflow.Step(t.To)!.Status != ApprovalStatus.InWork).ToList();
        return forward.Count > 0 ? forward : all;
    }
}

/// <summary>Ob etwas Vorgemerktes unter den Regeln, die jetzt gelten, noch stattfinden darf.</summary>
internal static class ScheduleRules
{
    /// <summary>Den Übergang gibt es so nicht mehr, oder die Fassung steht in einem anderen Schritt.</summary>
    public const string Way = "approval.canceled.way";

    /// <summary>Was davor stattfinden sollte, ist entfallen.</summary>
    public const string Before = "approval.canceled.before";

    /// <summary>Die Unterschrift fehlt oder bestätigt einen anderen Satz als den, der jetzt verlangt ist.</summary>
    public const string Signature = "approval.canceled.signature";

    /// <summary>Wer es vorgemerkt hat, ist gesperrt oder gelöscht.</summary>
    public const string Planner = "approval.canceled.planner";

    /// <summary>Wer es vorgemerkt hat, dürfte es heute nicht mehr: Rolle, Ordnerrecht oder Vier-Augen-Regel.</summary>
    public const string Rules = "approval.canceled.rules";

    /// <summary>
    /// Textschlüssel des Grundes, aus dem es nicht stattfinden darf, oder <c>null</c>. Was eine Fassung nur zurücknimmt oder zurückgibt, macht
    /// nichts druckbar und findet immer statt: Eine Rücknahme darf nicht daran scheitern, dass jemand nicht mehr im Haus ist.
    /// </summary>
    public static async Task<string?> ReasonAsync(IAccessFactory accounts, DbTx tx, Workflow workflow, WorkflowTransition transition, string? folderId, StateRow state, IReadOnlyList<NamedRef> participants, ScheduleRow row)
    {
        var (from, to) = (workflow.Step(transition.From)!, workflow.Step(transition.To)!);
        if (to.Status == ApprovalStatus.InWork || (from.Status == ApprovalStatus.Published && to.Status != ApprovalStatus.Published)) return null;
        if (to.Signature && (row.Signature is null || SetzereiJson.Read<ApprovalSignature>(row.Signature)?.Meaning != to.Meaning)) return Signature;
        if (PrincipalRef.FromColumn(row.CreatedBy) is not { } planner || await accounts.ForAsync(tx, planner) is not { } access) return Planner;
        return ApprovalRules.Refusal(access, transition, folderId, state, participants) is null ? null : Rules;
    }
}

/// <summary>Stellt Dateien auf den Ablauf um, der für ihren Ordner gilt.</summary>
internal sealed class ApprovalAssigner(ApprovalEngine engine, IRevisionPublishing publishing)
{
    /// <summary>
    /// Bringt eine Datei in den Ablauf <paramref name="workflow"/>. Steht sie schon in ihm, bleibt alles, wie es ist. Ohne Ablauf enden ihre
    /// Stände; ein Entwurf bleibt dann unveröffentlicht, bis der Aufrufer ihn veröffentlicht. Liefert, ob sich etwas geändert hat.
    /// </summary>
    public async Task<bool> ApplyAsync(DbTx tx, Actor actor, WorkflowPlan plan, FileRow file, Workflow? workflow, ExistingFiles existing)
    {
        var states = (await tx.QueryAsync<StateRow>("SELECT * FROM approval_states WHERE file_id = @Id", new { file.Id })).ToDictionary(s => s.RevisionId, StringComparer.Ordinal);
        if (workflow is null)
        {
            foreach (var state in states.Values) await engine.EndAsync(tx, actor, plan, file, state, ApprovalEventKind.Ended);
            return states.Count > 0 || file.PublishedId != file.LatestId;
        }
        var changed = false;
        if (file.PublishedId is { } publishedId && states.GetValueOrDefault(publishedId)?.WorkflowId != workflow.Id)
        {
            changed = true;
            if (existing == ExistingFiles.Keep) await engine.AdoptAsync(tx, actor, file, await ApprovalEngine.RevisionAsync(tx, publishedId), workflow);
            else
            {
                await publishing.WithdrawAsync(tx, actor, publishedId);
                await tx.ExecuteAsync("DELETE FROM approval_states WHERE revision_id = @publishedId", new { publishedId });
                file.PublishedId = null;
                file.Version++;
            }
        }
        if (file.LatestId != file.PublishedId && states.GetValueOrDefault(file.LatestId)?.WorkflowId != workflow.Id)
        {
            changed = true;
            var revision = await ApprovalEngine.RevisionAsync(tx, file.LatestId);
            await engine.StartAsync(tx, actor, file, revision, workflow, states.Count == 0 && revision.PublishedAt is null ? ApprovalEventKind.Started : ApprovalEventKind.Restarted);
        }
        return changed;
    }
}
