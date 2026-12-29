// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Approval;

/// <summary>Ablauf mit Schritten und Übergängen; unveränderlich.</summary>
internal sealed class Workflow
{
    private readonly Dictionary<string, WorkflowStep> _steps;

    public Workflow(string id, string name, string? nameKey, int version, IReadOnlyList<WorkflowStep> steps, IReadOnlyList<WorkflowTransition> transitions)
    {
        (Id, Name, NameKey, Version, Steps, Transitions) = (id, name, nameKey, version, steps, transitions);
        _steps = steps.ToDictionary(s => s.Id, StringComparer.Ordinal);
        Initial = steps.First(s => s.Initial);
    }

    public string Id { get; }

    public string Name { get; }

    public string? NameKey { get; }

    public int Version { get; }

    public IReadOnlyList<WorkflowStep> Steps { get; }

    public IReadOnlyList<WorkflowTransition> Transitions { get; }

    public WorkflowStep Initial { get; }

    /// <summary>Erster Schritt, der freigibt; die Prüfung beim Speichern sorgt dafür, dass es ihn gibt.</summary>
    public WorkflowStep Released => Steps.First(s => s.Status == ApprovalStatus.Published);

    public WorkflowStep? Step(string id) => _steps.GetValueOrDefault(id);

    public IEnumerable<WorkflowTransition> From(string stepId) => Transitions.Where(t => t.From == stepId);

    /// <summary>
    /// Wartet hier jemand auf eine Entscheidung? Ein gesperrter Schritt, in den nur Freigegebenes kommt und aus dem es nur wieder zur
    /// Freigabe geht (oder in einen neuen Entwurf), ist eine Ablage für Zurückgenommenes und niemandes Aufgabe.
    /// </summary>
    public bool Waits(WorkflowStep step)
    {
        if (step.Status != ApprovalStatus.Locked) return false;
        var into = Transitions.Where(t => t.To == step.Id).ToList();
        return into.Count == 0 || into.Any(t => Step(t.From)!.Status != ApprovalStatus.Published) || From(step.Id).Any(t => Step(t.To)!.Status == ApprovalStatus.Locked);
    }

    public WorkflowName ToName() => new(Id, Name, NameKey) { Version = Version };
}

/// <summary>Alle Abläufe und ihre Zuordnung zu Ordnern zu einem Stand der Datenbank.</summary>
internal sealed class WorkflowPlan(IReadOnlyDictionary<string, Workflow> workflows, IReadOnlyDictionary<string, string?> places)
{
    public IReadOnlyDictionary<string, Workflow> Workflows => workflows;

    /// <summary>Einstellungen je Ordner (leer = die Ablage selbst); der Wert <c>null</c> heißt „keiner“.</summary>
    public IReadOnlyDictionary<string, string?> Places => places;

    public Workflow? Find(string? id) => id is null ? null : workflows.GetValueOrDefault(id);

    /// <summary>Nächste Einstellung ab diesem Ordner aufwärts: wo sie steht und was sie sagt.</summary>
    public (bool Found, string? FolderId, string? WorkflowId) Source(LibraryTree tree, string? folderId, bool skipSelf = false)
    {
        foreach (var node in skipSelf ? tree.Up(folderId).Skip(1) : tree.Up(folderId))
        {
            if (places.TryGetValue(node.Id, out var own)) return (true, node.Id, own);
        }
        return !(skipSelf && folderId is null) && places.TryGetValue("", out var top) ? (true, null, top) : (false, null, null);
    }

    public Workflow? Of(LibraryTree tree, string? folderId) => Find(Source(tree, folderId).WorkflowId);
}

/// <summary>Lädt Abläufe und Zuordnungen; außerhalb von Änderungen aus dem Zwischenspeicher, solange sich nichts geändert hat.</summary>
internal sealed class WorkflowStore(IStamps stamps, ISettings settings)
{
    public const string Stamp = "approval.workflows";

    private volatile Entry? _current;
    private volatile TreeEntry? _tree;

    /// <summary>
    /// Alle Ordner samt denen im Papierkorb: Auch dort behalten Dateien ihren Ablauf, sonst wären sie nach dem Zurückholen ohne einen.
    /// </summary>
    public async Task<LibraryTree> TreeAsync(DbSession session)
    {
        if (session is DbTx) return await LoadTreeAsync(session);
        var stamp = await stamps.GetAsync(session, HierarchyStamps.Folders);
        if (_tree is { } current && current.Stamp == stamp) return current.Tree;
        var tree = await LoadTreeAsync(session);
        _tree = new TreeEntry(stamp, tree);
        return tree;
    }

    /// <summary>
    /// Abläufe und Zuordnungen. In einer Transaktion bleiben sie bis zu deren Ende, wie sie sind (<see cref="HoldAsync"/>): Wer einen Stand
    /// schreibt, holt sie deshalb zuerst und liest den Stand danach.
    /// </summary>
    public async Task<WorkflowPlan> PlanAsync(DbSession session)
    {
        if (session is DbTx tx)
        {
            await HoldAsync(tx);
            return await FreshAsync(tx);
        }
        var stamp = await stamps.GetAsync(session, Stamp);
        if (_current is { } current && current.Stamp == stamp) return current.Plan;
        // Der Stand wird zuerst gelesen: Kommt eine Änderung dazwischen, passt er nicht mehr und der nächste Aufruf lädt neu.
        var plan = await FreshAsync(session);
        _current = new Entry(stamp, plan);
        return plan;
    }

    /// <summary>
    /// Hält Änderungen an Abläufen und Zuordnungen auf, bis die Transaktion endet, und wartet auf eine, die schon läuft. Andere Entscheidungen
    /// laufen weiter gleichzeitig. Ohne das könnte ein Schritt entfallen, in den gerade jemand eine Fassung bringt.
    /// </summary>
    public static async Task HoldAsync(DbTx tx)
    {
        if (tx.Items.TryAdd(typeof(WorkflowStore), true)) await tx.ScalarAsync<long>("SELECT value FROM stamps WHERE name = @Stamp {SHARE}", new { Stamp });
    }

    /// <summary>
    /// Beginnt eine Änderung an Abläufen oder Zuordnungen; alle solchen Änderungen laufen nacheinander und erst, wenn keine Entscheidung mehr
    /// offen ist, die noch den alten Ablauf kennt.
    /// </summary>
    public async Task<WorkflowPlan> BeginAsync(DbTx tx)
    {
        await stamps.BumpAsync(tx, Stamp);
        tx.Items.TryAdd(typeof(WorkflowStore), true); // die eigene Sperre reicht weiter
        return await FreshAsync(tx);
    }

    /// <summary>Geltender Ablauf eines Ordners oder <c>null</c>, auch wenn Freigaben ausgeschaltet sind.</summary>
    public async Task<Workflow?> EffectiveAsync(DbSession session, string? folderId)
    {
        if (!await EnabledAsync(session)) return null;
        var plan = await PlanAsync(session);
        // Die meisten Server haben nur wenige Zuordnungen; ohne eine spart das den Ordnerbaum.
        return plan.Places.Count == 0 ? null : plan.Of(await TreeAsync(session), folderId);
    }

    public async Task<bool> EnabledAsync(DbSession session) => (await settings.GetAsync<ApprovalSettings>(session)).Enabled;

    public static async Task<WorkflowPlan> FreshAsync(DbSession session)
    {
        var workflows = await session.QueryAsync<WorkflowRow>("SELECT * FROM approval_workflows");
        var steps = (await session.QueryAsync<StepRow>("SELECT * FROM approval_steps ORDER BY position")).ToLookup(s => s.WorkflowId);
        var transitions = (await session.QueryAsync<TransitionRow>("SELECT * FROM approval_transitions ORDER BY position")).ToLookup(t => t.WorkflowId);
        var places = await session.QueryAsync<PlaceRow>("SELECT place, workflow_id FROM approval_folders");
        return new WorkflowPlan(
            workflows.ToDictionary(w => w.Id, w => new Workflow(w.Id, w.Name, w.TextKey, w.Version, [.. steps[w.Id].Select(s => s.ToStep())], [.. transitions[w.Id].Select(t => t.ToTransition())]), StringComparer.Ordinal),
            places.ToDictionary(p => p.Place, p => p.WorkflowId, StringComparer.Ordinal));
    }

    private static async Task<LibraryTree> LoadTreeAsync(DbSession session) => new(await session.QueryAsync<FolderNode>("SELECT * FROM library_folders"));

    private sealed record Entry(long Stamp, WorkflowPlan Plan);

    private sealed record TreeEntry(long Stamp, LibraryTree Tree);

    private sealed class PlaceRow
    {
        public string Place { get; set; } = "";
        public string? WorkflowId { get; set; }
    }
}

/// <summary>Zeile aus <c>approval_workflows</c>.</summary>
internal sealed class WorkflowRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string NameKey { get; set; } = "";
    public string? TextKey { get; set; }
    public string? Description { get; set; }
    public string? BuiltIn { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public int Version { get; set; }
}

/// <summary>Zeile aus <c>approval_steps</c>.</summary>
internal sealed class StepRow
{
    public string Id { get; set; } = "";
    public string WorkflowId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? TextKey { get; set; }
    public string Status { get; set; } = "";
    public bool Initial { get; set; }
    public bool Signature { get; set; }
    public string? Meaning { get; set; }
    public string Notify { get; set; } = "";
    public string Recipients { get; set; } = "[]";
    public bool RecipientsOpen { get; set; }

    public WorkflowStep ToStep() => new()
    {
        Id = Id, Name = Name, NameKey = TextKey, Status = EnumText.Parse<ApprovalStatus>(Status), Initial = Initial, Signature = Signature, Meaning = Meaning, Notify = EnumText.Parse<StepNotification>(Notify),
        Recipients = SetzereiJson.Read<List<MailRecipient>>(Recipients) ?? [], RecipientsOpen = RecipientsOpen,
    };
}

/// <summary>Zeile aus <c>approval_transitions</c>.</summary>
internal sealed class TransitionRow
{
    public string Id { get; set; } = "";
    public string WorkflowId { get; set; } = "";
    public string FromId { get; set; } = "";
    public string ToId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? TextKey { get; set; }
    public string RoleIds { get; set; } = "[]";
    public bool Timed { get; set; }
    public string OtherPerson { get; set; } = "";
    public bool CommentRequired { get; set; }

    public WorkflowTransition ToTransition() => new()
    {
        Id = Id, From = FromId, To = ToId, Name = Name, NameKey = TextKey, RoleIds = SetzereiJson.ReadList(RoleIds), Timed = Timed, OtherPerson = EnumText.Parse<OtherPersonRule>(OtherPerson), CommentRequired = CommentRequired,
    };
}
