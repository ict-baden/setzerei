// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Approval;

/// <summary>Mitgelieferte Abläufe. Ihre Namen sind Schlüssel, bis jemand sie ändert; so sieht sie jeder in seiner Sprache.</summary>
public static class BuiltInWorkflows
{
    /// <summary>Entwurf → eine andere Person gibt frei.</summary>
    public const string Simple = "simple";

    /// <summary>Entwurf → Prüfung → Freigabe durch zwei verschiedene Personen.</summary>
    public const string Review = "review";

    /// <summary>Freigabe zu einem Zeitpunkt und Rücknahme, wenn gewünscht ebenfalls geplant.</summary>
    public const string Withdrawal = "withdrawal";

    internal const string TextPrefix = "approval.builtIn.";

    /// <summary>Alle mitgelieferten Schritt- und Übergangsnamen: Schlüssel → Name in der Datenbank.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [TextPrefix + "step.draft"] = "Draft",
        [TextPrefix + "step.review"] = "In review",
        [TextPrefix + "step.approval"] = "Waiting for approval",
        [TextPrefix + "step.released"] = "Approved",
        [TextPrefix + "step.withdrawn"] = "Withdrawn",
        [TextPrefix + "go.submit"] = "Submit for approval",
        [TextPrefix + "go.submitReview"] = "Submit for review",
        [TextPrefix + "go.reviewed"] = "Review passed",
        [TextPrefix + "go.approve"] = "Approve",
        [TextPrefix + "go.return"] = "Return for changes",
        [TextPrefix + "go.withdraw"] = "Withdraw",
        [TextPrefix + "go.reinstate"] = "Approve again",
        [TextPrefix + "go.revise"] = "Back to draft",
    };

    internal static readonly IReadOnlyList<Definition> All =
    [
        new(Simple, "Simple approval",
            [new("draft", ApprovalStatus.InWork, true), new("approval", ApprovalStatus.Locked), new("released", ApprovalStatus.Published)],
            [
                new("draft", "approval", "submit", [BuiltInRoles.Designer]),
                new("approval", "released", "approve", [BuiltInRoles.Approver], OtherPersonRule.WholeRun),
                new("approval", "draft", "return", [BuiltInRoles.Approver, BuiltInRoles.Designer], Comment: true),
            ]),
        new(Review, "Review and approval",
            [new("draft", ApprovalStatus.InWork, true), new("review", ApprovalStatus.Locked), new("approval", ApprovalStatus.Locked), new("released", ApprovalStatus.Published)],
            [
                new("draft", "review", "submitReview", [BuiltInRoles.Designer]),
                new("review", "approval", "reviewed", [BuiltInRoles.Reviewer, BuiltInRoles.Approver], OtherPersonRule.WholeRun),
                new("review", "draft", "return", [BuiltInRoles.Reviewer, BuiltInRoles.Approver, BuiltInRoles.Designer], Comment: true),
                new("approval", "released", "approve", [BuiltInRoles.Approver], OtherPersonRule.WholeRun),
                new("approval", "draft", "return", [BuiltInRoles.Approver], Comment: true),
            ]),
        new(Withdrawal, "Approval with withdrawal",
            [new("draft", ApprovalStatus.InWork, true), new("approval", ApprovalStatus.Locked), new("released", ApprovalStatus.Published), new("withdrawn", ApprovalStatus.Locked)],
            [
                new("draft", "approval", "submit", [BuiltInRoles.Designer]),
                new("approval", "released", "approve", [BuiltInRoles.Approver], OtherPersonRule.WholeRun, Timed: true),
                new("approval", "draft", "return", [BuiltInRoles.Approver, BuiltInRoles.Designer], Comment: true),
                new("released", "withdrawn", "withdraw", [BuiltInRoles.Approver], Timed: true, Comment: true),
                new("withdrawn", "released", "reinstate", [BuiltInRoles.Approver], OtherPersonRule.LastChange, Timed: true),
                new("withdrawn", "draft", "revise", [BuiltInRoles.Approver, BuiltInRoles.Designer]),
            ]),
    ];

    internal sealed record Definition(string Key, string Name, Step[] Steps, Go[] Transitions);

    internal sealed record Step(string Key, ApprovalStatus Status, bool Initial = false);

    internal sealed record Go(string From, string To, string Key, string[] Roles, OtherPersonRule Rule = OtherPersonRule.None, bool Timed = false, bool Comment = false);
}

/// <summary>Legt die mitgelieferten Abläufe an. Vorhandene bleiben, wie der Verwalter sie eingerichtet hat.</summary>
internal sealed class BuiltInWorkflowStep(Db db, IStamps stamps, Clock clock) : IStartupStep
{
    public async Task RunAsync(CancellationToken ct)
    {
        var known = (await db.ReadAsync(r => r.QueryAsync<string>("SELECT built_in FROM approval_workflows WHERE built_in IS NOT NULL"), ct)).ToHashSet(StringComparer.Ordinal);
        var missing = BuiltInWorkflows.All.Where(w => !known.Contains(w.Key)).ToList();
        if (missing.Count == 0) return;
        await db.WriteAsync(async tx =>
        {
            await stamps.BumpAsync(tx, WorkflowStore.Stamp);
            var roles = (await tx.QueryAsync<RoleRow>("SELECT id, built_in FROM security_roles WHERE built_in IS NOT NULL")).ToDictionary(r => r.BuiltIn, r => r.Id, StringComparer.Ordinal);
            foreach (var definition in missing)
            {
                if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM approval_workflows WHERE built_in = @Key", new { definition.Key }) > 0) continue; // ein anderer Knoten war schneller
                var id = Ids.New();
                var steps = definition.Steps.ToDictionary(s => s.Key, _ => Ids.New(), StringComparer.Ordinal);
                var name = definition.Name;
                for (var number = 2; await tx.ScalarAsync<long>("SELECT COUNT(*) FROM approval_workflows WHERE name_key = @key", new { key = NameKey.Of(name) }) > 0; number++) name = $"{definition.Name} ({number})";
                await tx.ExecuteAsync("INSERT INTO approval_workflows (id, name, name_key, text_key, built_in, created_at, created_by, updated_at, updated_by, version) VALUES (@id, @name, @nameKey, @text, @builtIn, @now, @by, @now, @by, 1)",
                    new { id, name, nameKey = NameKey.Of(name), text = BuiltInWorkflows.TextPrefix + definition.Key, builtIn = definition.Key, now = clock.UnixMs, by = Actor.System().ToRef().ToColumn() });
                await WorkflowService.WriteAsync(tx, id,
                    [.. definition.Steps.Select(s => new WorkflowStep { Id = steps[s.Key], Name = BuiltInWorkflows.Names[Text("step", s.Key)], NameKey = Text("step", s.Key), Status = s.Status, Initial = s.Initial })],
                    [.. definition.Transitions.Select(t => new WorkflowTransition
                    {
                        Id = Ids.New(), From = steps[t.From], To = steps[t.To], Name = BuiltInWorkflows.Names[Text("go", t.Key)], NameKey = Text("go", t.Key), RoleIds = [.. t.Roles.Where(roles.ContainsKey).Select(r => roles[r])],
                        OtherPerson = t.Rule, Timed = t.Timed, CommentRequired = t.Comment,
                    })]);
            }
        }, ct);
    }

    private static string Text(string kind, string key) => $"{BuiltInWorkflows.TextPrefix}{kind}.{key}";

    private sealed class RoleRow
    {
        public string Id { get; set; } = "";
        public string BuiltIn { get; set; } = "";
    }
}
