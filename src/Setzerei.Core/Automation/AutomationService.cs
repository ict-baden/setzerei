// SPDX-License-Identifier: MIT
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;

namespace Setzerei.Core.Automation;

/// <summary>Konto zur Auswahl.</summary>
/// <param name="Kind"><c>user</c> oder <c>apiClient</c>.</param>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name.</param>
public sealed record AccountOption(PrincipalKind Kind, string Id, string Name);

/// <summary>Datenverbindung zur Auswahl.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name.</param>
/// <param name="Kind">Art.</param>
/// <param name="AllowWrites">Automatiken dürfen schreiben.</param>
public sealed record ConnectionOption(string Id, string Name, string Kind, bool AllowWrites);

/// <summary>Was sich in einer Automatik auswählen lässt.</summary>
public sealed record AutomationOptions
{
    /// <summary>Eingetragene Ordner.</summary>
    public required IReadOnlyList<string> Folders { get; init; }

    /// <summary>Adresse der TCP-Eingänge.</summary>
    public required string TcpAddress { get; init; }

    /// <summary>Kleinster Port.</summary>
    public required int TcpFrom { get; init; }

    /// <summary>Größter Port.</summary>
    public required int TcpTo { get; init; }

    /// <summary>Kleinster Port, den noch keine Automatik benutzt.</summary>
    public required int? FreePort { get; init; }

    /// <summary>Mailserver, deren Postfächer Automatiken abrufen dürfen (<c>server:port</c>).</summary>
    public required IReadOnlyList<string> MailServers { get; init; }

    /// <summary>Datenverbindungen; leer ohne das Recht, sie zu verwalten.</summary>
    public required IReadOnlyList<ConnectionOption> Connections { get; init; }

    /// <summary>Ersetzungstabellen für Werte.</summary>
    public required IReadOnlyList<NamedRef> Replacements { get; init; }

    /// <summary>Ziele für Webhooks.</summary>
    public required IReadOnlyList<NamedRef> Webhooks { get; init; }

    /// <summary>Konten, unter denen der Fragende eine Automatik laufen lassen darf.</summary>
    public required IReadOnlyList<AccountOption> Accounts { get; init; }

    /// <summary>Größte Eingabe.</summary>
    public required int MaxInputMegabytes { get; init; }

    /// <summary>Angaben des Servers, die jede Eingabe hat.</summary>
    public required IReadOnlyList<string> SystemFields { get; init; }

    /// <summary>Zusätzliche Angaben in Rückmeldungen.</summary>
    public required IReadOnlyList<string> OutcomeFields { get; init; }
}

/// <summary>Automatiken halten die Ziele fest, an die sie melden. Eigene Klasse: <see cref="AutomationService"/> braucht selbst den Dienst der Ziele.</summary>
internal sealed class AutomationWebhookUse : IWebhookUse
{
    public async Task<bool> UsesAsync(DbTx tx, string webhookId) =>
        await tx.ScalarAsync<long>("SELECT COUNT(*) FROM automation_automations WHERE draft LIKE @pattern OR active LIKE @pattern", new { pattern = $"%\"{webhookId}\"%" }) > 0;
}

/// <summary>Pflege der Automatiken: Entwurf, aktiver Stand, Anhalten und Starten.</summary>
internal sealed class AutomationService(
    Db db, ISettings settings, ISecretProtector secrets, IAuditLog audit, IEventHub events, IContentStore content, Clock clock, RightsGuard rights, IAccessFactory accounts, PrintFormService forms, WebhookService webhooks, ActiveStore active, RunStore runs, InputFiles files, ILeases leases,
    IDataConnections? connections = null, IPrinterDirectory? printers = null, LibraryService? library = null)
{
    private const int MaxAutomations = 1000;

    /// <summary>Beispiele sind zum Einrichten da, nicht als Ablage.</summary>
    public const int MaxSampleBytes = 2 * 1024 * 1024;

    private static readonly ListDefinition Automations = new ListDefinition(
            """
            a.*, (SELECT COUNT(*) FROM automation_runs r WHERE r.automation_id = a.id AND r.is_open = 1) AS waiting,
            CASE WHEN a.active IS NULL THEN 'draft' WHEN a.enabled = 0 THEN 'stopped' WHEN a.problem IS NOT NULL THEN 'problem' ELSE 'running' END AS state
            """, "automation_automations a", "a.id")
        .Text("name", "a.name", "a.name_key").Token("source", "a.source_kind", sortable: true)
        .Token("state", "CASE WHEN a.active IS NULL THEN 'draft' WHEN a.enabled = 0 THEN 'stopped' WHEN a.problem IS NOT NULL THEN 'problem' ELSE 'running' END", sortable: true)
        .Flag("trial", "a.trial").Flag("hasChanges", "a.draft_changed").Flag("attention", "CASE WHEN a.error_count > 0 OR (a.enabled = 1 AND a.problem IS NOT NULL) THEN 1 ELSE 0 END")
        .Number("errors", "a.error_count").Time("lastRunAt", "a.last_run_at", nullable: true).Time("updatedAt", "a.updated_at")
        .Search("a.name", "COALESCE(a.description, '')").DefaultSort("name");

    // ---- Lesen ----

    public async Task<Page<AutomationItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationView);
        var since = await TodayAsync(ct);
        return await db.ReadAsync(async r =>
        {
            var page = await Automations.PageAsync<Row>(r, query);
            var today = await CountAsync(r, [.. page.Items.Select(a => a.Id)], since);
            var values = RunService.SeesInput(access);
            return page.Select(a => Item(a, today, values));
        }, ct);
    }

    public async Task<AutomationDetail> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationView);
        var row = await db.ReadAsync(r => LoadAsync(r, id, null), ct);
        return await DetailAsync(row, RunService.SeesInput(access), ct);
    }

    public async Task<AutomationOptions> OptionsAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationManage);
        var places = await settings.GetAsync<AutomationAccessSettings>(ct);
        var limits = await settings.GetAsync<AutomationRunSettings>(ct);
        var self = access.Actor.ToRef();
        var (connectionRows, replacementRows, users, clients, definitions) = await db.ReadAsync(async r => (
            access.Has(Permissions.VariablesConnections) ? await r.QueryAsync<ConnectionOption>("SELECT id, name, kind, allow_writes FROM variables_connections WHERE enabled = 1 ORDER BY name_key") : [],
            await r.QueryAsync<NamedRef>("SELECT id, name FROM variables_replacements WHERE enabled = 1 AND purpose = 'values' ORDER BY name_key"),
            access.Has(Permissions.UsersView) ? await r.QueryAsync<NamedRef>("SELECT id, display_name AS name FROM security_users WHERE status = 'active' ORDER BY display_name LIMIT 500") : [],
            access.Has(Permissions.ApiClientsManage) ? await r.QueryAsync<NamedRef>("SELECT id, name FROM security_api_clients WHERE status = 'active' ORDER BY name_key LIMIT 500") : [],
            await r.QueryAsync<string>("SELECT draft FROM automation_automations WHERE source_kind = 'tcp' UNION ALL SELECT active FROM automation_automations WHERE source_kind = 'tcp' AND active IS NOT NULL")), ct);
        var used = definitions.Select(d => SetzereiJson.Read<AutomationDefinition>(d)?.Source.Tcp?.Port).ToHashSet();
        var choice = new List<AccountOption>();
        if (self.Id is { } me && self.Kind is ActorKind.User or ActorKind.ApiClient) choice.Add(new AccountOption(self.Kind == ActorKind.User ? PrincipalKind.User : PrincipalKind.ApiClient, self.Id!, self.Name));
        choice.AddRange(users.Select(u => new AccountOption(PrincipalKind.User, u.Id, u.Name)).Concat(clients.Select(c => new AccountOption(PrincipalKind.ApiClient, c.Id, c.Name))).Where(a => a.Id != self.Id));
        return new AutomationOptions
        {
            Folders = places.Folders, TcpAddress = places.TcpAddress, TcpFrom = places.TcpFrom, TcpTo = places.TcpTo, MailServers = places.MailServers, Connections = connectionRows, Replacements = replacementRows, Webhooks = await webhooks.NamesAsync(ct), Accounts = choice,
            FreePort = Enumerable.Range(places.TcpFrom, places.TcpTo - places.TcpFrom + 1).Cast<int?>().FirstOrDefault(p => !used.Contains(p)),
            MaxInputMegabytes = limits.MaxInputMegabytes, SystemFields = Automation.SystemFields.All, OutcomeFields = Automation.SystemFields.Outcome,
        };
    }

    // ---- Pflege ----

    public async Task<AutomationDetail> CreateAsync(IAccess access, AutomationInput input, CancellationToken ct = default, Func<DbTx, string, Task>? also = null)
    {
        access.Require(Permissions.AutomationManage);
        var row = new Row { Id = Ids.New(), Draft = SetzereiJson.Write(Default(access)), Version = 1 };
        row = Apply(row, input, creating: true);
        await db.WriteAsync(async tx =>
        {
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM automation_automations") >= MaxAutomations) throw new Validation().Add("name", "automation.tooMany", ("max", MaxAutomations)).ToException();
            await RequireAllowedAsync(tx, access, null, row);
            await RequireFreeNameAsync(tx, row);
            await InsertAsync(tx, access, row);
            await RecordAsync(tx, access, "automation.created", row, new AuditChanges().Add("name", null, row.Name).Add("source", null, row.SourceKind), "created");
            if (also is not null) await also(tx, row.Id);
        }, ct);
        return await GetAsync(access, row.Id, ct);
    }

    public async Task<AutomationDetail> UpdateAsync(IAccess access, string id, AutomationInput input, int version, CancellationToken ct = default, Func<DbTx, string, Task>? also = null)
    {
        access.Require(Permissions.AutomationManage);
        await db.WriteAsync(async tx =>
        {
            var old = await LoadAsync(tx, id, version);
            var row = Apply(old, input, creating: false);
            if (input.Definition.HasValue || input.Password.HasValue) await RequireAllowedAsync(tx, access, old, row);
            if (NameKey.Of(row.Name) != NameKey.Of(old.Name)) await RequireFreeNameAsync(tx, row);
            var changes = new AuditChanges().Add("name", old.Name, row.Name).Add("description", old.Description, row.Description).Secret("password", old.DraftPassword != row.DraftPassword);
            Differences(changes, SetzereiJson.Read<AutomationDefinition>(old.Draft), SetzereiJson.Read<AutomationDefinition>(row.Draft));
            if (changes.Any)
            {
                await tx.ExecuteOneAsync(
                    """
                    UPDATE automation_automations SET name = @Name, name_key = @nameKey, description = @Description, source_kind = @SourceKind, draft = @Draft, draft_password = @DraftPassword,
                        draft_changed = CASE WHEN active IS NULL THEN 0 WHEN active = @Draft AND COALESCE(active_password, '') = COALESCE(@DraftPassword, '') THEN 0 ELSE 1 END,
                        updated_at = @now, updated_by = @by, version = version + 1
                    WHERE id = @Id AND version = @Version
                    """, new { row.Name, nameKey = NameKey.Of(row.Name), row.Description, row.SourceKind, row.Draft, row.DraftPassword, now = clock.Now, by = access.Actor.ToRef().ToColumn(), row.Id, old.Version });
                await RecordAsync(tx, access, "automation.updated", row, changes, "updated");
            }
            if (also is not null) await also(tx, id);
        }, ct);
        return await GetAsync(access, id, ct);
    }

    /// <summary>
    /// Löscht eine angehaltene Automatik mit ihren Ausführungen. Dateien, die noch warten, kommen vorher unter ihrem alten Namen in den überwachten
    /// Ordner zurück; im versteckten Arbeitsordner fände sie niemand mehr.
    /// </summary>
    /// <param name="access">Handelnder.</param>
    /// <param name="id">Automatik.</param>
    /// <param name="version">Fassung, die der Handelnde gesehen hat.</param>
    /// <param name="leaveFiles">Auch löschen, wenn sich Dateien nicht zurücklegen lassen, z. B. weil es die Freigabe nicht mehr gibt.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task DeleteAsync(IAccess access, string id, int? version, bool leaveFiles = false, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationManage);
        var since = clock.Now;
        var row = await db.WriteAsync(async tx =>
        {
            var found = await LoadAsync(tx, id, version);
            // Solange etwas beim Drucker liegt, wüsste sonst niemand mehr, wohin es gehört.
            if (found.Enabled || await tx.ScalarAsync<long>("SELECT COUNT(*) FROM automation_runs WHERE automation_id = @id AND is_open = 1 AND state <> 'queued'", new { id }) > 0) throw AutomationErrors.WrongState.With(("state", EnumText.Of(StateOf(found))));
            await tx.ExecuteOneAsync("UPDATE automation_automations SET deleting_since = @since WHERE id = @id", new { id, since });
            events.PublishAfter(tx, AutomationTopics.Automations, new { id, change = "updated" });
            return found;
        }, ct);
        var deleted = false;
        try
        {
            await using var lease = await AloneAsync(id, ct);
            var (returned, left) = await ReturnFilesAsync(lease, row, since, leaveFiles, ct);
            await db.WriteAsync(async tx =>
            {
                await lease.AssertHeldAsync(tx);
                await RequireDeletingAsync(tx, id, since);
                await tx.ExecuteOneAsync("DELETE FROM automation_automations WHERE id = @id", new { id });
                await RecordAsync(tx, access, "automation.deleted", row, new AuditChanges().Add("filesReturned", 0, returned).Add("filesLeft", 0, left), "deleted");
            }, ct);
            deleted = true;
        }
        finally
        {
            if (!deleted)
            {
                await db.WriteAsync(async tx =>
                {
                    if (await tx.ExecuteAsync("UPDATE automation_automations SET deleting_since = NULL WHERE id = @id AND deleting_since = @since", new { id, since }) > 0) events.PublishAfter(tx, AutomationTopics.Automations, new { id, change = "updated" });
                }, CancellationToken.None);
            }
        }
    }

    /// <summary>Wartet, bis der Ablauf der Automatik ruht; danach fasst niemand sonst ihre Dateien an.</summary>
    private async Task<ILease> AloneAsync(string id, CancellationToken ct)
    {
        for (var waited = 0; ; waited++)
        {
            if (await leases.TryAcquireAsync(AutomationEngine.LeaseOf(id), ct) is { } lease) return lease;
            if (waited >= 400) throw AutomationErrors.WrongState.With(("state", EnumText.Of(AutomationState.Stopped)));
            await Task.Delay(100, ct);
        }
    }

    private static async Task RequireDeletingAsync(DbTx tx, string id, DateTimeOffset since)
    {
        // Wer sie in diesem Augenblick wieder gestartet hat, gewinnt.
        if (await tx.ExecuteAsync("UPDATE automation_automations SET enabled = 0 WHERE id = @id AND enabled = 0 AND deleting_since = @since", new { id, since }) == 0) throw CommonErrors.Changed.Error();
    }

    /// <summary>
    /// Legt wartende Dateien zurück und räumt weg, was schon fertig ist. Zuerst gelten die wartenden Eingaben als abgebrochen: Bricht das Zurücklegen
    /// mittendrin ab, druckt niemand mehr eine Datei, die schon wieder im Eingang liegt.
    /// </summary>
    private async Task<(int Returned, int Left)> ReturnFilesAsync(ILease lease, Row row, DateTimeOffset since, bool leaveFiles, CancellationToken ct)
    {
        if (row.Active is null) return (0, 0);
        var definition = SetzereiJson.Read<AutomationDefinition>(row.Active)!;
        var folder = definition.Source.Folder ?? new FolderSource();
        var open = await db.ReadAsync(r => r.QueryAsync<RunRow>("SELECT * FROM automation_runs WHERE automation_id = @Id AND acknowledged = 0 AND source_ref IS NOT NULL AND delivery_key LIKE 'file:%' ORDER BY number", new { row.Id }), ct);
        var paths = open.Select(r => r.SourceRef!).ToHashSet(StringComparer.Ordinal);
        object? problem = null;
        if (definition.Source.Kind == SourceKind.Folder)
        {
            // Auch was verschoben, aber noch nicht angenommen war.
            try
            {
                var (_, work) = InputFiles.Locate(await settings.GetAsync<AutomationAccessSettings>(ct), folder, row.Id);
                if (Directory.Exists(work)) paths.UnionWith(Directory.EnumerateFiles(work));
            }
            catch (Exception ex) when (IsFileProblem(ex))
            {
                problem = InputFiles.Reason(ex);
            }
        }
        var left = new List<(string Path, object Detail)>();
        foreach (var work in paths.GroupBy(p => Path.GetDirectoryName(p)!))
        {
            try
            {
                await files.CheckAsync(work.First(), ct);
            }
            catch (Exception ex) when (IsFileProblem(ex))
            {
                left.AddRange(work.Select(p => (p, InputFiles.Reason(ex))));
            }
        }
        Refuse();
        var waiting = await db.WriteAsync(async tx =>
        {
            await lease.AssertHeldAsync(tx);
            await RequireDeletingAsync(tx, row.Id, since);
            var queued = await tx.QueryAsync<RunRow>("SELECT * FROM automation_runs WHERE automation_id = @Id AND is_open = 1 AND state = 'queued'", new { row.Id });
            foreach (var run in queued) await runs.FinishAsync(tx, run, new Outcome(RunState.Canceled, 0, null), [ReplyKinds.Source]);
            return queued.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        }, ct);
        var returned = 0;
        foreach (var path in paths.Except(left.Select(l => l.Path)).Order(StringComparer.Ordinal))
        {
            var of = open.Where(r => r.SourceRef == path).ToList();
            try
            {
                if (of.All(r => waiting.Contains(r.Id))) returned += await files.ReturnAsync(path, of.FirstOrDefault()?.InputName, ct) ? 1 : 0;
                else await files.SettleAsync(folder, path, of[0].InputName, of.Any(r => r.RunState is RunState.Done or RunState.Empty or RunState.Duplicate), null, ct);
            }
            catch (Exception ex) when (IsFileProblem(ex))
            {
                left.Add((path, InputFiles.Reason(ex)));
            }
        }
        Refuse();
        foreach (var work in paths.Select(p => Path.GetDirectoryName(p)!).Distinct()) InputFiles.RemoveEmpty(work);
        return (returned, left.Count);

        void Refuse()
        {
            if (left.Count > 0 && !leaveFiles) throw AutomationErrors.FilesNotReturned.With(("count", left.Count), ("path", Path.GetDirectoryName(left[0].Path)), ("detail", left[0].Detail));
            if (problem is not null && !leaveFiles && paths.Count == 0 && row.Waiting > 0) throw AutomationErrors.FilesNotReturned.With(("count", row.Waiting), ("path", Path.Join(folder.Root, folder.Path)), ("detail", problem));
        }
    }

    private static bool IsFileProblem(Exception ex) => ex is IOException or UnauthorizedAccessException or NotSupportedException or ApiException;

    /// <summary>Kopiert den Entwurf. Kennwort und Schlüssel bleiben beim Original.</summary>
    public async Task<AutomationDetail> CopyAsync(IAccess access, string id, string? name, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationManage);
        var newId = Ids.New();
        await db.WriteAsync(async tx =>
        {
            var old = await LoadAsync(tx, id, null);
            var row = Apply(new Row { Id = newId, Draft = old.Draft, Description = old.Description, Version = 1 }, new AutomationInput { Name = new(name, true) }, creating: true);
            (row.SampleSha256, row.SampleName) = (old.SampleSha256, old.SampleName);
            await RequireAllowedAsync(tx, access, old, row);
            await RequireFreeNameAsync(tx, row);
            await InsertAsync(tx, access, row);
            await RecordAsync(tx, access, "automation.created", row, new AuditChanges().Add("name", null, row.Name).Add("copyOf", null, old.Name), "created");
        }, ct);
        return await GetAsync(access, newId, ct);
    }

    /// <summary>Verwirft Änderungen am Entwurf.</summary>
    public async Task<AutomationDetail> DiscardAsync(IAccess access, string id, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationManage);
        await db.WriteAsync(async tx =>
        {
            var row = await LoadAsync(tx, id, version);
            if (row.Active is null) throw AutomationErrors.NotRunning.Error();
            await tx.ExecuteOneAsync("UPDATE automation_automations SET draft = active, draft_password = active_password, draft_changed = 0, source_kind = @kind, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @id",
                new { id, kind = KindOf(row.Active), now = clock.Now, by = access.Actor.ToRef().ToColumn() });
            await RecordAsync(tx, access, "automation.discarded", row, new AuditChanges(), "updated");
        }, ct);
        return await GetAsync(access, id, ct);
    }

    // ---- Betrieb ----

    /// <summary>Macht den Entwurf zum aktiven Stand und startet.</summary>
    /// <param name="access">Handelnder.</param>
    /// <param name="id">Automatik.</param>
    /// <param name="version">Fassung, die der Handelnde gesehen hat.</param>
    /// <param name="trial">Im Probebetrieb starten.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<AutomationDetail> ActivateAsync(IAccess access, string id, int version, bool trial, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationManage);
        var row = await db.ReadAsync(r => LoadAsync(r, id, version), ct);
        var problems = await ProblemsAsync(row, ct);
        if (problems.Count > 0) throw new ApiException(AutomationErrors.Incomplete.Status, AutomationErrors.Incomplete.Code, AutomationErrors.Incomplete.Key) { Fields = problems };
        await db.WriteAsync(async tx =>
        {
            var current = await LoadAsync(tx, id, version);
            await RequireAllowedAsync(tx, access, current, current);
            await RequireFreeSourceAsync(tx, current.Id, SetzereiJson.Read<AutomationDefinition>(current.Draft)!);
            await active.ClearProblemAsync(tx, new NamedRef(id, current.Name));
            var now = clock.Now;
            var by = access.Actor.ToRef().ToColumn();
            var changed = current.Active is null || current.Active != current.Draft || current.ActivePassword != current.DraftPassword;
            var number = current.ActiveNumber + (changed ? 1 : 0);
            if (changed) await tx.ExecuteAsync("INSERT INTO automation_versions (automation_id, number, definition, created_at, created_by) VALUES (@id, @number, @Draft, @now, @by)", new { id, number, current.Draft, now, by });
            await tx.ExecuteOneAsync(
                """
                UPDATE automation_automations SET active = draft, active_password = draft_password, active_number = @number, activated_at = @now, activated_by = @by, draft_changed = 0, enabled = 1, trial = @trial, deleting_since = NULL, version = version + 1
                WHERE id = @id
                """, new { id, number, now, by, trial });
            await RecordAsync(tx, access, "automation.activated", current, new AuditChanges().Add("activeNumber", current.ActiveNumber, number).Add("trial", current.Enabled && current.Trial, trial), "started");
        }, ct);
        return await GetAsync(access, id, ct);
    }

    /// <summary>Startet den aktiven Stand, oder wechselt zwischen Betrieb und Probebetrieb.</summary>
    public async Task<AutomationDetail> StartAsync(IAccess access, string id, bool trial, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationControl);
        await db.WriteAsync(async tx =>
        {
            var row = await LoadAsync(tx, id, null);
            if (row.Active is null) throw AutomationErrors.NotRunning.Error();
            if (row.Enabled && row.Trial == trial) return;
            await RequireFreeSourceAsync(tx, id, SetzereiJson.Read<AutomationDefinition>(row.Active)!);
            await active.ClearProblemAsync(tx, new NamedRef(id, row.Name));
            await tx.ExecuteOneAsync("UPDATE automation_automations SET enabled = 1, trial = @trial, deleting_since = NULL, version = version + 1 WHERE id = @id", new { id, trial });
            await RecordAsync(tx, access, "automation.started", row, new AuditChanges().Add("trial", row.Enabled && row.Trial, trial), "started");
        }, ct);
        return await GetAsync(access, id, ct);
    }

    /// <summary>Hält an: Es wird nichts mehr abgeholt; was der Drucker schon hat, läuft zu Ende, Wartendes wartet bis zum nächsten Start.</summary>
    public async Task<AutomationDetail> StopAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationControl);
        await db.WriteAsync(async tx =>
        {
            var row = await LoadAsync(tx, id, null);
            if (!row.Enabled) return;
            await active.ClearProblemAsync(tx, new NamedRef(id, row.Name));
            await tx.ExecuteOneAsync("UPDATE automation_automations SET enabled = 0, version = version + 1 WHERE id = @id", new { id });
            await RecordAsync(tx, access, "automation.stopped", row, new AuditChanges(), "stopped");
        }, ct);
        return await GetAsync(access, id, ct);
    }

    /// <summary>Setzt den Fehlerzähler zurück: Jemand hat sich gekümmert.</summary>
    public async Task<AutomationDetail> AcknowledgeAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationControl);
        await db.WriteAsync(async tx =>
        {
            var row = await LoadAsync(tx, id, null);
            if (row.ErrorCount == 0) return;
            await tx.ExecuteOneAsync("UPDATE automation_automations SET error_count = 0 WHERE id = @id", new { id });
            await RecordAsync(tx, access, "automation.acknowledged", row, new AuditChanges().Add("errors", row.ErrorCount, 0), "acknowledged");
        }, ct);
        return await GetAsync(access, id, ct);
    }

    public Task<BulkResult> BulkAsync(IAccess access, string action, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(action == "delete" ? Permissions.AutomationManage : Permissions.AutomationControl);
        return action switch
        {
            "start" => BulkResult.RunAsync(ids, async id => await StartAsync(access, id, (await db.ReadAsync(r => LoadAsync(r, id, null), ct)).Trial, ct)),
            "stop" => BulkResult.RunAsync(ids, id => StopAsync(access, id, ct)),
            "acknowledge" => BulkResult.RunAsync(ids, id => AcknowledgeAsync(access, id, ct)),
            "delete" => BulkResult.RunAsync(ids, id => DeleteAsync(access, id, null, ct: ct)),
            _ => throw BulkInput.UnknownAction(),
        };
    }

    /// <summary>So lange darf der alte Schlüssel neben dem neuen höchstens noch gelten.</summary>
    public const int MaxGraceHours = 720;

    /// <summary>Neuer Schlüssel für den HTTP-Eingang. Der alte gilt sofort nicht mehr, oder auf Wunsch noch eine Weile, bis alle Absender den neuen kennen.</summary>
    /// <param name="access">Handelnder.</param>
    /// <param name="id">Automatik.</param>
    /// <param name="graceHours">So viele Stunden gilt der alte weiter; 0 = gar nicht.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<AutomationKey> RenewKeyAsync(IAccess access, string id, int graceHours = 0, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationManage);
        var validation = new Validation();
        validation.Range("graceHours", graceHours, 0, MaxGraceHours);
        validation.ThrowIfInvalid();
        var key = SecretKeys.New(SecretKeys.InputPrefix);
        await db.WriteAsync(async tx =>
        {
            var row = await LoadAsync(tx, id, null);
            // Der Schlüssel lässt jeden unter dem Konto der Automatik drucken.
            await RequireAllowedAsync(tx, access, row, row);
            var now = clock.Now;
            var until = row.KeyHash is not null && graceHours > 0 ? now.AddHours(graceHours) : (DateTimeOffset?)null;
            await tx.ExecuteOneAsync(
                """
                UPDATE automation_automations SET old_key_hash = CASE WHEN @keep = 1 THEN key_hash END, old_key_start = CASE WHEN @keep = 1 THEN key_start END, old_key_used_at = CASE WHEN @keep = 1 THEN key_used_at END, old_key_until = @until,
                    key_hash = @hash, key_start = @start, key_created_at = @now, key_used_at = NULL, version = version + 1
                WHERE id = @id
                """, new { id, hash = SecretKeys.Hash(key), start = key[..10], now, until, keep = until is not null });
            await RecordAsync(tx, access, "automation.keyRenewed", row, new AuditChanges().Secret("key").Add("graceHours", 0, until is null ? 0 : graceHours), "updated");
        }, ct);
        return new AutomationKey(key, await GetAsync(access, id, ct));
    }

    // ---- Stände ----

    public async Task<IReadOnlyList<AutomationVersion>> VersionsAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationView);
        return await db.ReadAsync(async r =>
        {
            var row = await LoadAsync(r, id, null);
            var versions = await r.QueryAsync<VersionRow>("SELECT number, created_at, created_by FROM automation_versions WHERE automation_id = @id ORDER BY number DESC LIMIT 200", new { id });
            return (IReadOnlyList<AutomationVersion>)[.. versions.Select(v => new AutomationVersion(v.Number, v.CreatedAt, PrincipalRef.FromColumn(v.CreatedBy), v.Number == row.ActiveNumber))];
        }, ct);
    }

    /// <summary>Holt einen früheren Stand in den Entwurf; aktiv wird er erst beim Aktivieren.</summary>
    public async Task<AutomationDetail> RestoreAsync(IAccess access, string id, int number, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationManage);
        var json = await db.ReadAsync(r => r.FirstAsync<string>("SELECT definition FROM automation_versions WHERE automation_id = @id AND number = @number", new { id, number }), ct) ?? throw CommonErrors.NotFound.Error();
        return await UpdateAsync(access, id, new AutomationInput { Definition = new(SetzereiJson.Read<AutomationDefinition>(json), true) }, version, ct);
    }

    // ---- Beispiel ----

    public async Task SetSampleAsync(IAccess access, string id, string? name, byte[] bytes, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationManage);
        if (bytes.Length > MaxSampleBytes) throw AutomationErrors.InputTooLarge.With(("megabytes", bytes.Length / 1048576), ("max", MaxSampleBytes / 1048576));
        var prepared = content.Prepare(bytes);
        await db.WriteAsync(async tx =>
        {
            await LoadAsync(tx, id, null);
            var sha = await content.PutAsync(tx, prepared);
            await tx.ExecuteOneAsync("UPDATE automation_automations SET sample_sha256 = @sha, sample_name = @name WHERE id = @id", new { id, sha, name = name is null ? null : ServerFolders.SafeName(name) });
        }, ct);
    }

    public async Task<(string? Name, byte[] Bytes)> SampleAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.AutomationManage);
        var row = await db.ReadAsync(r => LoadAsync(r, id, null), ct);
        return row.SampleSha256 is { } sha && await content.GetAsync(sha, ct) is { } bytes ? (row.SampleName, bytes) : throw CommonErrors.NotFound.Error();
    }

    // ---- Prüfen ----

    /// <summary>
    /// Verlangt, was der Handelnde für diesen Inhalt braucht: Das Konto darf nicht mehr können als er selbst, und neue Datenverbindungen darf nur
    /// eintragen, wer sie verwaltet – die Automatik liest dort alles, was das Konto der Verbindung sieht.
    /// </summary>
    private async Task RequireAllowedAsync(DbTx tx, IAccess access, Row? old, Row row)
    {
        var definition = SetzereiJson.Read<AutomationDefinition>(row.Draft)!;
        if (definition.RunAs is { } account && account.Id != access.Actor.Id)
        {
            if (account.Kind is not (PrincipalKind.User or PrincipalKind.ApiClient)) throw new Validation().Add("definition.runAs", "common.unknownValue").ToException();
            var exists = await tx.ScalarAsync<long>(account.Kind == PrincipalKind.User ? "SELECT COUNT(*) FROM security_users WHERE id = @Id" : "SELECT COUNT(*) FROM security_api_clients WHERE id = @Id", new { account.Id });
            if (exists == 0) throw new Validation().Add("definition.runAs", "common.unknownReference").ToException();
            await rights.RequireCoversAsync(tx, access, account.Kind, account.Id);
        }
        RequireConnections(access, definition, [SetzereiJson.Read<AutomationDefinition>(old?.Draft), SetzereiJson.Read<AutomationDefinition>(old?.Active)]);
    }

    /// <summary>Neue Tabellen oder Verbindungen brauchen das Recht, Datenverbindungen zu verwalten.</summary>
    public static void RequireConnections(IAccess access, AutomationDefinition definition, IEnumerable<AutomationDefinition?> known)
    {
        if (access.Has(Permissions.VariablesConnections)) return;
        var before = known.OfType<AutomationDefinition>().SelectMany(Tables).ToHashSet();
        if (Tables(definition).Any(t => !before.Contains(t))) access.Require(Permissions.VariablesConnections);
    }

    private static IEnumerable<(string, string, bool)> Tables(AutomationDefinition definition)
    {
        if (definition.Source is { Kind: SourceKind.Database, Database: { ConnectionId.Length: > 0 } database })
        {
            yield return (database.ConnectionId, database.Table, false);
            if (database.Selection != RowSelection.Key) yield return (database.ConnectionId, database.Table, true);
        }
        if (definition.Source is { Kind: SourceKind.Schedule, Schedule: { ConnectionId.Length: > 0 } schedule }) yield return (schedule.ConnectionId, schedule.Table ?? "", false);
        if (definition.Reply.Database is { ConnectionId.Length: > 0 } reply) yield return (reply.ConnectionId, reply.Table, true);
    }

    /// <summary>Was zum Aktivieren fehlt, auch Verweise auf Dinge, die es nicht (mehr) gibt.</summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<FieldError>>> ProblemsAsync(Row row, CancellationToken ct)
    {
        var definition = SetzereiJson.Read<AutomationDefinition>(row.Draft) ?? new AutomationDefinition();
        var v = new Validation();
        DefinitionRules.Check(definition, await settings.GetAsync<AutomationAccessSettings>(ct), v);
        if (definition.Source is { Kind: SourceKind.Mail } && row.DraftPassword is null) v.Add("password", "common.required");
        if (definition.Source.Kind == SourceKind.Http && row.KeyHash is null) v.Add("source.http", "automation.keyRequired");
        IAccess? account = null;
        if (definition.RunAs is { Id.Length: > 0 } runAs)
        {
            account = runAs.Kind == PrincipalKind.User ? await accounts.ForUserAsync(runAs.Id, ct) : await accounts.ForApiClientAsync(runAs.Id, ct);
            if (account is null) v.Add("runAs", "automation.accountUnavailable");
            else if (!account.Has(Permissions.PrintSubmit)) v.Add("runAs", "automation.accountCannotPrint");
        }
        await ConnectionProblemsAsync(definition, v, ct);
        if (account?.Has(Permissions.PrintSubmit) == true) await StepProblemsAsync(definition, account, v, ct);
        if (definition.Reply.Webhook is { WebhookId.Length: > 0 } webhook && (await webhooks.NamesAsync(ct)).All(w => w.Id != webhook.WebhookId)) v.Add("reply.webhook.webhookId", "common.unknownReference");
        return v.Fields;
    }

    private async Task ConnectionProblemsAsync(AutomationDefinition definition, Validation v, CancellationToken ct)
    {
        var wanted = new List<(string Field, string Id, bool Write)>();
        if (definition.Source is { Kind: SourceKind.Database, Database: { ConnectionId.Length: > 0 } database }) wanted.Add(("source.database.connectionId", database.ConnectionId, database.Selection != RowSelection.Key));
        if (definition.Source is { Kind: SourceKind.Schedule, Schedule: { ConnectionId.Length: > 0 } schedule }) wanted.Add(("source.schedule.connectionId", schedule.ConnectionId, false));
        if (definition.Reply.Database is { ConnectionId.Length: > 0 } reply) wanted.Add(("reply.database.connectionId", reply.ConnectionId, true));
        if (wanted.Count == 0) return;
        var known = connections is null ? [] : await db.ReadAsync(r => r.QueryAsync<ConnectionOption>("SELECT id, name, kind, allow_writes FROM variables_connections WHERE enabled = 1 AND id {IN ids}", new { ids = JsonList.Of(wanted.Select(w => w.Id)) }), ct);
        foreach (var (field, id, write) in wanted)
        {
            if (known.FirstOrDefault(c => c.Id == id) is not { } connection) v.Add(field, "common.unknownReference");
            else if (write && !connection.AllowWrites) v.Add(field, "variables.writesNotAllowed", ("name", connection.Name));
        }
    }

    /// <summary>Feste Vorlagen und Drucker lassen sich vorher prüfen, mit den Rechten des Kontos.</summary>
    private async Task StepProblemsAsync(AutomationDefinition definition, IAccess account, Validation v, CancellationToken ct)
    {
        var tables = await db.ReadAsync(r => r.QueryAsync<NamedRef>("SELECT id, name_key AS name FROM variables_replacements WHERE enabled = 1 AND purpose = 'values'"), ct);
        for (var i = 0; i < definition.Steps.Count; i++)
        {
            var step = definition.Steps[i];
            var path = $"steps[{i}]";
            foreach (var (field, rule) in DefinitionRules.Rules(step)) if (rule.Replacements is { Length: > 0 } table && !tables.Any(t => t.Id == table || t.Name == NameKey.Of(table))) v.Add($"{path}.{field}", "variables.replacementsUnknown", ("name", table));
            if (DefinitionRules.Fixed(step.Template) is { Length: > 0 } template)
            {
                try
                {
                    var form = await forms.GetAsync(account, template, null, ct);
                    foreach (var name in step.Values.Keys.Where(n => !form.Fields.Any(f => f.Name.Equals(n, StringComparison.OrdinalIgnoreCase)))) v.Add($"{path}.values.{name}", "automation.labelFieldUnknown", ("name", name));
                    if (form.PrinterId is null && (step.Printer is null || DefinitionRules.Fixed(step.Printer) == "")) v.Add($"{path}.printer", "automation.printer.none");
                }
                catch (ApiException error)
                {
                    var ex = error.Code == CommonErrors.NotFound.Code && library is not null ? await library.HiddenProblemAsync(account, template, ct) ?? error : error;
                    v.Add($"{path}.template", ex.Key, [.. ex.Args.Select(a => (a.Key, a.Value))]);
                }
            }
            if (DefinitionRules.Fixed(step.Printer) is not { Length: > 0 } printer || printers is null) continue;
            try
            {
                await printers.FindAsync(account, printer, PrinterRight.Print, ct);
            }
            catch (ApiException ex)
            {
                v.Add($"{path}.printer", ex.Key == CommonErrors.NotFound.Key ? "common.unknownReference" : ex.Key, [.. ex.Args.Select(a => (a.Key, a.Value))]);
            }
        }
    }

    /// <summary>Zwei laufende Automatiken dürfen sich nicht um dieselben Eingaben streiten.</summary>
    private static async Task RequireFreeSourceAsync(DbTx tx, string id, AutomationDefinition definition)
    {
        var kind = EnumText.Of(definition.Source.Kind);
        if (definition.Source.Kind is SourceKind.Http or SourceKind.Schedule) return;
        // Sperrt die laufenden Automatiken gleicher Art, damit zwei gleichzeitige Starts einander sehen.
        await tx.ExecuteAsync("UPDATE automation_automations SET enabled = 1 WHERE enabled = 1");
        foreach (var other in await tx.QueryAsync<Row>("SELECT * FROM automation_automations WHERE enabled = 1 AND id <> @id AND active IS NOT NULL", new { id }))
        {
            var source = SetzereiJson.Read<AutomationDefinition>(other.Active)!.Source;
            if (EnumText.Of(source.Kind) == kind && Overlap(definition.Source, source)) throw AutomationErrors.SourceInUse.With(("name", other.Name));
        }
    }

    private static bool Overlap(SourceDefinition a, SourceDefinition b) => (a, b) switch
    {
        ({ Folder: { } x }, { Folder: { } y }) when a.Kind == SourceKind.Folder => ServerFolders.Same(Path.Join(x.Root, x.Path), Path.Join(y.Root, y.Path)) && ServerFolders.Overlap(x.Pattern, y.Pattern),
        ({ Tcp: { } x }, { Tcp: { } y }) when a.Kind == SourceKind.Tcp => x.Port == y.Port,
        // Wer nur nach einem Schlüssel liest, nimmt niemandem etwas weg.
        ({ Database: { } x }, { Database: { } y }) when a.Kind == SourceKind.Database => x.ConnectionId == y.ConnectionId && x.Table.Equals(y.Table, StringComparison.OrdinalIgnoreCase)
            && (x.Selection == RowSelection.Delete || y.Selection == RowSelection.Delete || (x.Selection == RowSelection.Flag && y.Selection == RowSelection.Flag && x.FlagColumn.Equals(y.FlagColumn, StringComparison.OrdinalIgnoreCase) && x.FlagNew == y.FlagNew)),
        ({ Mail: { } x }, { Mail: { } y }) when a.Kind == SourceKind.Mail => x.Host.Equals(y.Host, StringComparison.OrdinalIgnoreCase) && x.UserName.Equals(y.UserName, StringComparison.OrdinalIgnoreCase) && x.Folder.Equals(y.Folder, StringComparison.OrdinalIgnoreCase)
            && x.Senders.Any(s => y.Senders.Any(t => s.Equals(t, StringComparison.OrdinalIgnoreCase) || (s.StartsWith('@') && t.EndsWith(s, StringComparison.OrdinalIgnoreCase)) || (t.StartsWith('@') && s.EndsWith(t, StringComparison.OrdinalIgnoreCase)))),
        _ => false,
    };

    // ---- Hilfen ----

    private static AutomationDefinition Default(IAccess access) => new()
    {
        Steps = [new PrintStep()],
        RunAs = access.Actor is { Id: { } id, Kind: ActorKind.User or ActorKind.ApiClient } actor ? new RunAsAccount(actor.Kind == ActorKind.User ? PrincipalKind.User : PrincipalKind.ApiClient, id) : null,
    };

    private Row Apply(Row old, AutomationInput input, bool creating)
    {
        var v = new Validation();
        var row = old with
        {
            Name = input.Name.HasValue || creating ? v.Required("name", input.Name.Value, 100) : old.Name,
            Description = input.Description.HasValue ? v.Text("description", input.Description.Value, 1000, multiline: true) : old.Description,
        };
        if (input.Definition.HasValue && input.Definition.Value is null) v.Add("definition", "common.required");
        v.ThrowIfInvalid();
        if (input.Definition.Value is { } definition)
        {
            DefinitionRules.RequireSane(definition);
            row.Draft = SetzereiJson.Write(definition);
        }
        row.SourceKind = KindOf(row.Draft);
        if (input.Password.HasValue) row.DraftPassword = string.IsNullOrEmpty(input.Password.Value) ? null : secrets.Protect(ActiveStore.PasswordPurpose, v.Text("password", input.Password.Value, 500) ?? "");
        else if (row.DraftPassword is not null)
        {
            // Ohne Postfach gehört das Kennwort zu keinem Ziel mehr: Bliebe es liegen, ginge es an das nächste, das jemand einträgt.
            if (MailOf(row.Draft) is not { } mail) row.DraftPassword = null;
            else if (!Keeps(old.Draft, mail)) v.Add("password", "mail.passwordAgain");
        }
        v.ThrowIfInvalid();
        return row;
    }

    /// <summary>Das gespeicherte Kennwort geht nie an ein Ziel, für das es niemand eingegeben hat.</summary>
    internal static bool Keeps(string? storedDefinition, MailSource next) => MailOf(storedDefinition) is { } stored && MailSettings.KeepsPassword(Of(stored), Of(next));

    private static MailSource? MailOf(string? definition) => SetzereiJson.Read<AutomationDefinition>(definition)?.Source is { Kind: SourceKind.Mail } source ? source.Mail : null;

    private static MailSettings Of(MailSource source) => new() { Host = source.Host, Port = source.Port, UserName = source.UserName, Security = source.Security };

    private static string KindOf(string definition) => EnumText.Of(SetzereiJson.Read<AutomationDefinition>(definition)!.Source.Kind);

    private static void Differences(AuditChanges changes, AutomationDefinition? old, AutomationDefinition? current) => changes
        .Add("source", old?.Source, current?.Source).Add("format", old?.Format, current?.Format).Add("prints", old?.Steps, current?.Steps).Add("allSteps", old?.AllSteps, current?.AllSteps).Add("skipUnmatched", old?.SkipUnmatched, current?.SkipUnmatched)
        .Add("repeats", old?.Repeats, current?.Repeats).Add("repeatHours", old?.RepeatHours, current?.RepeatHours).Add("attempts", old?.Attempts, current?.Attempts).Add("reply", old?.Reply, current?.Reply).Add("runAs", old?.RunAs, current?.RunAs);

    private async Task InsertAsync(DbTx tx, IAccess access, Row row) => await tx.ExecuteAsync(
        """
        INSERT INTO automation_automations (id, name, name_key, description, source_kind, enabled, trial, draft, draft_changed, draft_password, active_number, sample_sha256, sample_name, problem_told, error_count, run_count, created_at, created_by, updated_at, updated_by, version)
        VALUES (@Id, @Name, @nameKey, @Description, @SourceKind, 0, 0, @Draft, 0, @DraftPassword, 0, @SampleSha256, @SampleName, 0, 0, 0, @now, @by, @now, @by, 1)
        """, new { row.Id, row.Name, nameKey = NameKey.Of(row.Name), row.Description, row.SourceKind, row.Draft, row.DraftPassword, row.SampleSha256, row.SampleName, now = clock.Now, by = access.Actor.ToRef().ToColumn() });

    private static async Task RequireFreeNameAsync(DbTx tx, Row row)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM automation_automations WHERE name_key = @key AND id <> @Id", new { key = NameKey.Of(row.Name), row.Id }) > 0) throw CommonErrors.NameTaken.ForField("name");
    }

    private async Task RecordAsync(DbTx tx, IAccess access, string action, Row row, AuditChanges changes, string change)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("automation", action) { Target = new AuditTarget("automation", row.Id, row.Name), Changes = changes.Items });
        events.PublishAfter(tx, AutomationTopics.Automations, new { id = row.Id, change });
    }

    private static async Task<Row> LoadAsync(DbSession session, string id, int? version)
    {
        var row = await session.FirstAsync<Row>(
            """
            SELECT a.*, (SELECT COUNT(*) FROM automation_runs r WHERE r.automation_id = a.id AND r.is_open = 1) AS waiting,
                CASE WHEN a.active IS NULL THEN 'draft' WHEN a.enabled = 0 THEN 'stopped' WHEN a.problem IS NOT NULL THEN 'problem' ELSE 'running' END AS state
            FROM automation_automations a WHERE a.id = @id
            """, new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || row.Version == version ? row : throw CommonErrors.Changed.With(("version", row.Version));
    }

    private async Task<DateTimeOffset> TodayAsync(CancellationToken ct)
    {
        var zone = (await settings.GetAsync<GeneralSettings>(ct)).Zone();
        var local = TimeZoneInfo.ConvertTime(clock.Now, zone);
        return local.AddTicks(-local.TimeOfDay.Ticks);
    }

    private static async Task<IReadOnlyDictionary<string, AutomationToday>> CountAsync(DbSession session, IReadOnlyList<string> ids, DateTimeOffset since)
    {
        var rows = await session.QueryAsync<TodayRow>(
            """
            SELECT automation_id, COUNT(*) AS runs, COALESCE(SUM(printed), 0) AS labels, SUM(CASE WHEN state IN ('failed', 'unclear') THEN 1 ELSE 0 END) AS failed
            FROM automation_runs WHERE received_at >= @since AND automation_id {IN ids} GROUP BY automation_id
            """, new { since, ids = JsonList.Of(ids) });
        return rows.ToDictionary(r => r.AutomationId, r => new AutomationToday((int)r.Runs, r.Labels, (int)r.Failed));
    }

    private async Task<AutomationDetail> DetailAsync(Row row, bool values, CancellationToken ct)
    {
        var since = await TodayAsync(ct);
        var item = Item(row, await db.ReadAsync(r => CountAsync(r, [row.Id], since), ct), values);
        var definition = SetzereiJson.Read<AutomationDefinition>(row.Draft) ?? new AutomationDefinition();
        var (names, runAs) = await db.ReadAsync(r => NamesAsync(r, definition), ct);
        return new AutomationDetail
        {
            Id = item.Id, Name = item.Name, Description = item.Description, Source = item.Source, SourceText = item.SourceText, State = item.State, Trial = item.Trial, HasChanges = item.HasChanges, ActiveNumber = item.ActiveNumber, ActivatedAt = item.ActivatedAt,
            ActivatedBy = item.ActivatedBy, Problem = item.Problem, ProblemAt = item.ProblemAt, Errors = item.Errors, Waiting = item.Waiting, Today = item.Today, LastRunAt = item.LastRunAt, CreatedAt = item.CreatedAt, UpdatedAt = item.UpdatedAt,
            UpdatedBy = item.UpdatedBy, Version = item.Version,
            Definition = definition, Active = SetzereiJson.Read<AutomationDefinition>(row.Active), Problems = await ProblemsAsync(row, ct), HasPassword = row.DraftPassword is not null, KeyStart = row.KeyStart, KeyCreatedAt = row.KeyCreatedAt, KeyUsedAt = row.KeyUsedAt,
            OldKey = row is { OldKeyHash: not null, OldKeyUntil: { } until } && until > clock.Now ? new OldAutomationKey(row.OldKeyStart ?? "", until, row.OldKeyUsedAt) : null,
            SampleName = row.SampleSha256 is null ? null : row.SampleName ?? "", RunAsName = runAs, Names = names,
        };
    }

    /// <summary>Namen zu Kennungen, die im Entwurf stehen; wer die Dinge selbst nicht sehen darf, sieht hier trotzdem, was die Automatik benutzt.</summary>
    private static async Task<(IReadOnlyDictionary<string, string>, string?)> NamesAsync(DbSession session, AutomationDefinition definition)
    {
        var ids = new[] { definition.Source.Database?.ConnectionId, definition.Source.Schedule?.ConnectionId, definition.Reply.Database?.ConnectionId, definition.Reply.Webhook?.WebhookId }
            .Concat(definition.Steps.SelectMany(s => DefinitionRules.Rules(s).SelectMany(r => new[] { r.Rule.Replacements, r.Field is "template" or "printer" ? DefinitionRules.Fixed(r.Rule) : null }))).OfType<string>().Where(i => i.Length > 0).Distinct().ToList();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ids.Count > 0)
        {
            foreach (var sql in new[]
            {
                "SELECT id, name FROM variables_connections WHERE id {IN ids}", "SELECT id, name FROM webhooks WHERE id {IN ids}", "SELECT id, name FROM variables_replacements WHERE id {IN ids}", "SELECT id, name FROM printers WHERE id {IN ids}",
                "SELECT id, name FROM library_files WHERE id {IN ids}",
            })
            {
                foreach (var found in await session.QueryAsync<NamedRef>(sql, new { ids = JsonList.Of(ids) })) names[found.Id] = found.Name;
            }
        }
        var runAs = definition.RunAs is not { } account ? null : await session.FirstAsync<string>(account.Kind == PrincipalKind.User
            ? "SELECT display_name FROM security_users WHERE id = @Id AND status = 'active'" : "SELECT name FROM security_api_clients WHERE id = @Id AND status = 'active'", new { account.Id });
        return (names, runAs);
    }

    private static AutomationState StateOf(Row row) => EnumText.Parse<AutomationState>(row.State);

    private static AutomationItem Item(Row row, IReadOnlyDictionary<string, AutomationToday> today, bool values)
    {
        // Eine Störung kann einen Dateinamen oder den Schlüssel einer Zeile nennen.
        var problem = SetzereiJson.Read<ErrorInfo>(row.Problem);
        var shown = SetzereiJson.Read<AutomationDefinition>(row.Active ?? row.Draft)!.Source;
        return new AutomationItem
        {
            Id = row.Id, Name = row.Name, Description = row.Description, Source = shown.Kind, SourceText = Describe(shown), State = StateOf(row), Trial = row.Enabled && row.Trial, HasChanges = row.DraftChanged, ActiveNumber = row.ActiveNumber,
            ActivatedAt = row.ActivatedAt, ActivatedBy = PrincipalRef.FromColumn(row.ActivatedBy), Problem = values ? problem : RunError.WithoutValues(problem), ProblemAt = row.ProblemAt, Errors = row.ErrorCount, Waiting = (int)row.Waiting,
            Today = today.GetValueOrDefault(row.Id) ?? new AutomationToday(0, 0, 0), LastRunAt = row.LastRunAt, CreatedAt = row.CreatedAt, UpdatedAt = row.UpdatedAt, UpdatedBy = PrincipalRef.FromColumn(row.UpdatedBy), Version = row.Version,
        };
    }

    private static string? Describe(SourceDefinition source) => source switch
    {
        { Kind: SourceKind.Folder, Folder: { Root.Length: > 0 } f } => Path.Join(f.Root, f.Path, f.Pattern),
        { Kind: SourceKind.Tcp, Tcp: { Port: > 0 } t } => t.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        { Kind: SourceKind.Database, Database: { Table.Length: > 0 } d } => d.Table,
        { Kind: SourceKind.Schedule, Schedule: { Kind: ScheduleKind.Times, Times.Count: > 0 } s } => string.Join(", ", s.Times),
        { Kind: SourceKind.Mail, Mail: { UserName.Length: > 0 } m } => m.UserName,
        _ => null,
    };

    private sealed class VersionRow
    {
        public int Number { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
    }

    private sealed class TodayRow
    {
        public string AutomationId { get; set; } = "";
        public long Runs { get; set; }
        public long Labels { get; set; }
        public long Failed { get; set; }
    }

    private sealed record Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string SourceKind { get; set; } = "";
        public string State { get; set; } = "";
        public bool Enabled { get; set; }
        public bool Trial { get; set; }
        public string Draft { get; set; } = "";
        public bool DraftChanged { get; set; }
        public string? DraftPassword { get; set; }
        public string? Active { get; set; }
        public string? ActivePassword { get; set; }
        public int ActiveNumber { get; set; }
        public DateTimeOffset? ActivatedAt { get; set; }
        public string? ActivatedBy { get; set; }
        public string? KeyHash { get; set; }
        public string? KeyStart { get; set; }
        public DateTimeOffset? KeyCreatedAt { get; set; }
        public DateTimeOffset? KeyUsedAt { get; set; }
        public string? OldKeyHash { get; set; }
        public string? OldKeyStart { get; set; }
        public DateTimeOffset? OldKeyUntil { get; set; }
        public DateTimeOffset? OldKeyUsedAt { get; set; }
        public string? SampleSha256 { get; set; }
        public string? SampleName { get; set; }
        public string? Problem { get; set; }
        public DateTimeOffset? ProblemAt { get; set; }
        public int ErrorCount { get; set; }
        public DateTimeOffset? LastRunAt { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
        public long Waiting { get; set; }
        public int Version { get; set; }
    }
}
