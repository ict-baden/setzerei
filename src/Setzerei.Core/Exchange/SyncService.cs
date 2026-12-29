// SPDX-License-Identifier: MIT
using Setzerei.Core.Approval;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Exchange;

/// <summary>Herkunft einer Fassung.</summary>
public sealed record RevisionOriginItem
{
    /// <summary>Kennung der Fassung hier.</summary>
    public required string RevisionId { get; init; }

    /// <summary>Nummer hier.</summary>
    public required string Revision { get; init; }

    /// <summary><c>sync</c> vom Abgleich, <c>import</c> aus einem Archiv oder Bestand.</summary>
    public required string Kind { get; init; }

    /// <summary>Kennung der Quelle, solange es sie gibt.</summary>
    public string? SourceId { get; init; }

    /// <summary>Name des Servers oder Archivs.</summary>
    public required string SourceName { get; init; }

    /// <summary>Nummer dort.</summary>
    public string? Number { get; init; }

    /// <summary>Verfasser dort.</summary>
    public string? Author { get; init; }

    /// <summary>Dort angelegt.</summary>
    public DateTimeOffset? AuthoredAt { get; init; }

    /// <summary>Dort veröffentlicht von.</summary>
    public string? Publisher { get; init; }

    /// <summary>Dort veröffentlicht.</summary>
    public DateTimeOffset? PublishedAt { get; init; }

    /// <summary>Schritte der Freigabe dort.</summary>
    public required IReadOnlyList<OriginApproval> Approvals { get; init; }

    /// <summary>Hier angekommen.</summary>
    public required DateTimeOffset FetchedAt { get; init; }

    /// <summary>
    /// Von der Quelle selbst über eine angemeldete Verbindung gemeldet. <c>false</c> bei einem Archiv: Seine Angaben kann jeder geschrieben haben, der
    /// die Datei in der Hand hatte.
    /// </summary>
    public required bool Verified { get; init; }

    /// <summary>Wer das Archiv übernommen hat.</summary>
    public PrincipalRef? ImportedBy { get; init; }
}

/// <summary>Herkunft einer Datei: welche Quelle sie verwaltet und woher ihre Fassungen stammen.</summary>
public sealed record FileOrigin
{
    /// <summary>Quelle, die diese Datei abgleicht.</summary>
    public NamedRef? Source { get; init; }

    /// <summary>Von Hand hier nicht zu ändern.</summary>
    public required bool Protected { get; init; }

    /// <summary>Seit wann es die Datei an der Quelle nicht mehr gibt.</summary>
    public DateTimeOffset? GoneAt { get; init; }

    /// <summary>Seit wann die Freigabe an der Quelle zurückgenommen ist.</summary>
    public DateTimeOffset? WithdrawnAt { get; init; }

    /// <summary>Fassungen mit fremder Herkunft, neueste zuerst.</summary>
    public required IReadOnlyList<RevisionOriginItem> Revisions { get; init; }
}

/// <summary>Läufe des Abgleichs: Vorschau, Entscheidungen, Start, Anhalten, Fortsetzen, Protokoll.</summary>
internal sealed class SyncService(Db db, ExchangeSignal signal, IAuditLog audit, IEventHub events, Clock clock)
{
    private static readonly ListDefinition Runs = new ListDefinition("r.*", "exchange_runs r", "r.id")
        .Token("source", "r.source_id").Token("state", "r.state").Token("occasion", "r.occasion").Time("createdAt", "r.created_at").Time("finishedAt", "r.finished_at", nullable: true).Text("sourceName", "r.source_name").Search("r.source_name").DefaultSort("-createdAt");

    private static readonly ListDefinition Items = new ListDefinition("i.*", "exchange_run_items i", "i.id")
        .Number("position", "i.position").Token("state", "i.state").Token("kind", "i.kind").Token("action", "i.action").Token("conflict", "COALESCE(i.conflict, '')").Text("path", "i.path").Text("name", "i.name").Number("size", "i.size")
        .Search("i.path").DefaultSort("position");

    public async Task<Page<SyncRunItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return (await db.ReadAsync(r => Runs.PageAsync<RunRow>(r, query), ct)).Select(r => r.ToItem());
    }

    public async Task<SyncRunItem> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return (await db.ReadAsync(r => RunRow.LoadAsync(r, id), ct)).ToItem();
    }

    public async Task<Page<SyncEntry>> EntriesAsync(IAccess access, string id, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return await db.ReadAsync(async r =>
        {
            await RunRow.LoadAsync(r, id);
            return (await Items.PageAsync<RunItemRow>(r, query, "i.run_id = @run", new { run = id })).Select(i => i.ToEntry());
        }, ct);
    }

    /// <summary>Beginnt mit dem Vergleich. Eine Vorschau von vorhin gilt dann nicht mehr.</summary>
    public async Task<SyncRunItem> PreviewAsync(IAccess access, string sourceId, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return await db.WriteAsync(async tx => (await BeginAsync(tx, await SourceRow.LoadAsync(tx, sourceId), SyncOccasion.Manual, access.Actor)).ToItem(), ct);
    }

    /// <summary>Legt einen Lauf an; der Arbeiter nimmt ihn sich.</summary>
    public async Task<RunRow> BeginAsync(DbTx tx, SourceRow source, SyncOccasion occasion, Actor actor)
    {
        if (!source.Enabled) throw ExchangeErrors.SourceOff.With(("name", source.Name));
        await tx.ExecuteAsync("UPDATE exchange_sources SET version = version WHERE id = @Id", new { source.Id }); // je Quelle nacheinander
        if (await tx.FirstAsync<RunRow>("SELECT * FROM exchange_runs WHERE source_id = @Id AND is_open = 1 AND state <> 'ready'", new { source.Id }) is not null) throw ExchangeErrors.RunActive.With(("name", source.Name));
        await tx.ExecuteAsync("UPDATE exchange_runs SET state = 'outdated', is_open = 0, finished_at = @now WHERE source_id = @Id AND state = 'ready'", new { source.Id, now = clock.UnixMs });
        var id = Ids.New();
        await tx.ExecuteAsync("INSERT INTO exchange_runs (id, source_id, source_name, occasion, state, is_open, started_by, created_at) VALUES (@id, @source, @Name, @occasion, 'planning', 1, @by, @now)",
            new { id, source = source.Id, source.Name, occasion = EnumText.Of(occasion), by = actor.ToRef().ToColumn(), now = clock.UnixMs });
        Announce(tx, source.Id, id, "started");
        return await RunRow.LoadAsync(tx, id);
    }

    /// <summary>Entscheidungen zu Konflikten einer Vorschau; <c>null</c> nimmt eine zurück.</summary>
    public async Task<SyncRunItem> DecideAsync(IAccess access, string id, IReadOnlyList<SyncDecisionInput> decisions, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return await db.WriteAsync(async tx =>
        {
            var run = await RequireAsync(tx, id, SyncRunState.Ready);
            var items = (await tx.QueryAsync<RunItemRow>("SELECT * FROM exchange_run_items WHERE run_id = @id AND id {IN ids}", new { id, ids = JsonList.Of(decisions.Select(d => d.Id)) })).ToDictionary(i => i.Id);
            foreach (var input in decisions)
            {
                var item = items.GetValueOrDefault(input.Id) ?? throw CommonErrors.NotFound.Error();
                if (input.Decision is { } d && !RunItemRow.ChoicesFor(item.ItemKind, item.ItemConflict).Contains(d)) throw new Validation().Add("decision", "common.unknownValue").ToException();
                if (item.ItemConflict is null) continue;
                await tx.ExecuteOneAsync("UPDATE exchange_run_items SET decision = @decision, state = @state WHERE id = @Id",
                    new { item.Id, decision = input.Decision is { } chosen ? EnumText.Of(chosen) : null, state = input.Decision is null ? "waiting" : "pending" });
            }
            await CountWaitingAsync(tx, id);
            Announce(tx, run.SourceId, id, "decided");
            return (await RunRow.LoadAsync(tx, id)).ToItem();
        }, ct);
    }

    /// <summary>Übernimmt, was die Vorschau zeigt. Ohne Entscheidung bleibt ein Konflikt liegen.</summary>
    public async Task<SyncRunItem> StartAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return await db.WriteAsync(async tx =>
        {
            var run = await RequireAsync(tx, id, SyncRunState.Ready);
            if (!(await SourceRow.LoadAsync(tx, run.SourceId)).Enabled) throw ExchangeErrors.SourceOff.With(("name", run.SourceName));
            await tx.ExecuteOneAsync("UPDATE exchange_runs SET state = 'running', cancel = 0, started_at = @now, started_by = @by WHERE id = @id", new { id, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
            await RecordAsync(tx, access, "sync.approved", run);
            return (await RunRow.LoadAsync(tx, id)).ToItem();
        }, ct);
    }

    /// <summary>Hält an; was schon übernommen ist, bleibt.</summary>
    public async Task<SyncRunItem> CancelAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE exchange_runs SET cancel = cancel WHERE id = @id", new { id }); // gegen einen Vergleich, der gerade fertig wird
            var run = await RunRow.LoadAsync(tx, id);
            if (!run.IsOpen) throw ExchangeErrors.RunState.With(("state", run.State));
            // Eine Vorschau bearbeitet niemand; sie endet sofort.
            if (run.RunState == SyncRunState.Ready) await tx.ExecuteOneAsync("UPDATE exchange_runs SET state = 'outdated', is_open = 0, finished_at = @now WHERE id = @id", new { id, now = clock.UnixMs });
            else await tx.ExecuteOneAsync("UPDATE exchange_runs SET cancel = 1 WHERE id = @id", new { id });
            await RecordAsync(tx, access, "sync.canceled", run);
            return (await RunRow.LoadAsync(tx, id)).ToItem();
        }, ct);
    }

    /// <summary>Macht nach einem Abbruch beim ersten offenen Gegenstand weiter und versucht Gescheitertes noch einmal.</summary>
    public async Task<SyncRunItem> ResumeAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSync);
        return await db.WriteAsync(async tx =>
        {
            var run = await RunRow.LoadAsync(tx, id);
            if (run.RunState is not (SyncRunState.Failed or SyncRunState.Canceled or SyncRunState.Partial)) throw ExchangeErrors.RunState.With(("state", run.State));
            var source = await SourceRow.LoadAsync(tx, run.SourceId);
            if (!source.Enabled) throw ExchangeErrors.SourceOff.With(("name", source.Name));
            await tx.ExecuteAsync("UPDATE exchange_sources SET version = version WHERE id = @Id", new { source.Id });
            // Nur der jüngste Lauf: Ein älterer brächte Fassungen zurück, die inzwischen überholt sind.
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM exchange_runs WHERE source_id = @SourceId AND state <> 'outdated' AND id > @Id", new { run.SourceId, run.Id }) > 0) throw ExchangeErrors.RunState.With(("state", "superseded"));
            await tx.ExecuteAsync("UPDATE exchange_run_items SET state = 'pending', error = NULL, finished_at = NULL WHERE run_id = @id AND (state = 'failed' OR (state = 'waiting' AND conflict = 'unmapped'))", new { id });
            var open = await tx.ScalarAsync<long>("SELECT COUNT(*) FROM exchange_run_items WHERE run_id = @id AND state = 'pending'", new { id });
            // Ohne Plan beginnt es mit dem Vergleich; gibt es nichts Offenes, wäre ein neuer Lauf das Richtige.
            if (open == 0 && run.PlannedAt is not null) throw ExchangeErrors.RunState.With(("state", run.State));
            await tx.ExecuteOneAsync("UPDATE exchange_runs SET state = @state, is_open = 1, cancel = 0, error = NULL, failed = 0, finished_at = NULL WHERE id = @id", new { id, state = run.PlannedAt is null ? "planning" : "running" });
            await CountWaitingAsync(tx, id);
            await RecordAsync(tx, access, "sync.resumed", run);
            return (await RunRow.LoadAsync(tx, id)).ToItem();
        }, ct);
    }

    /// <summary>Prüft nach neuen Zuordnungen, was in einer offenen Vorschau noch fehlt.</summary>
    public async Task RemapAsync(string sourceId, CancellationToken ct = default) => await db.WriteAsync(async tx =>
    {
        if (await tx.FirstAsync<RunRow>("SELECT * FROM exchange_runs WHERE source_id = @sourceId AND state = 'ready'", new { sourceId }) is not { } run) return;
        var resolved = (await SyncMaps.ResolveAsync(tx, sourceId)).Keys.ToHashSet();
        var items = await tx.QueryAsync<RunItemRow>("SELECT * FROM exchange_run_items WHERE run_id = @Id AND kind IN ('webApp', 'automation', 'connection')", new { run.Id });
        foreach (var item in items)
        {
            var data = item.Content;
            if (data.Object is null || item.ItemConflict is not (null or SyncConflict.Unmapped)) continue;
            var planned = items.Where(i => i.Kind == "connection").Select(i => i.RemoteId).ToHashSet();
            var files = (await tx.QueryAsync<string>("SELECT remote_id FROM exchange_run_items WHERE run_id = @Id AND kind = 'file'", new { run.Id })).ToHashSet();
            var missing = data.Object.Uses.Where(u => !resolved.Contains((u.Kind, u.Id)) && !(u.Kind == ExchangeReferenceKind.Connection && planned.Contains(u.Id)) && !(u.Kind == ExchangeReferenceKind.File && files.Contains(u.Id))
                && (u.Kind != ExchangeReferenceKind.Folder || data.Missing.Contains(u))).ToList();
            var conflict = missing.Count > 0 ? SyncConflict.Unmapped : item.ItemConflict == SyncConflict.Unmapped && item.LocalId is not null && await tx.ScalarAsync<long>("SELECT COUNT(*) FROM exchange_items WHERE source_id = @sourceId AND kind = @Kind AND remote_id = @RemoteId AND local_id IS NOT NULL", new { sourceId, item.Kind, item.RemoteId }) == 0
                ? SyncConflict.NameTaken : (SyncConflict?)null;
            await tx.ExecuteOneAsync("UPDATE exchange_run_items SET conflict = @conflict, decision = NULL, state = @state, data = @data WHERE id = @Id",
                new { item.Id, conflict = conflict is { } c ? EnumText.Of(c) : null, state = conflict is null ? "pending" : "waiting", data = SetzereiJson.Write(data with { Missing = missing }) });
        }
        await CountWaitingAsync(tx, run.Id);
        Announce(tx, sourceId, run.Id, "decided");
    }, ct);

    /// <summary>Herkunft einer Datei; wer keine Entwürfe sieht, erfährt nur von der freigegebenen Fassung.</summary>
    public Task<FileOrigin> OriginAsync(IAccess access, string fileId, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var file = await FileReader.LoadAsync(r, access, fileId);
        var known = await r.FirstAsync<ManagedRow>("SELECT s.id, s.name, s.protect, i.gone_at, i.withdrawn_at FROM exchange_items i JOIN exchange_sources s ON s.id = i.source_id WHERE i.kind = 'file' AND i.local_id = @fileId", new { fileId });
        var drafts = access.HasFolder(file.FolderId, FolderRight.ReadDrafts);
        var rows = await r.QueryAsync<OriginRow>(
            $"SELECT o.*, v.major, v.minor FROM exchange_origins o JOIN library_revisions v ON v.id = o.revision_id WHERE v.file_id = @fileId{(drafts ? "" : " AND v.id = @published")} ORDER BY v.position DESC LIMIT 100", new { fileId, published = file.PublishedId });
        return new FileOrigin { Source = known is null ? null : new NamedRef(known.Id, known.Name), Protected = known?.Protect == true, GoneAt = known?.GoneAt, WithdrawnAt = known?.WithdrawnAt, Revisions = [.. rows.Select(o => o.ToItem())] };
    }, ct);

    private static async Task<RunRow> RequireAsync(DbSession session, string id, SyncRunState state)
    {
        var run = await RunRow.LoadAsync(session, id);
        return run.RunState == state ? run : throw ExchangeErrors.RunState.With(("state", run.State));
    }

    private static Task CountWaitingAsync(DbTx tx, string id) => tx.ExecuteOneAsync("UPDATE exchange_runs SET waiting = (SELECT COUNT(*) FROM exchange_run_items i WHERE i.run_id = @id AND i.state = 'waiting') WHERE id = @id", new { id });

    private async Task RecordAsync(DbTx tx, IAccess access, string action, RunRow run)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("exchange", action) { Target = new AuditTarget("source", run.SourceId, run.SourceName) });
        Announce(tx, run.SourceId, run.Id, "changed");
    }

    private void Announce(DbTx tx, string sourceId, string runId, string change)
    {
        events.PublishAfter(tx, ExchangeTopics.Sync, new { type = "run", id = runId, source = sourceId, change });
        tx.AfterCommit(signal.Wake);
    }

    private sealed class ManagedRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Protect { get; set; }
        public DateTimeOffset? GoneAt { get; set; }
        public DateTimeOffset? WithdrawnAt { get; set; }
    }

    private sealed class OriginRow
    {
        public string RevisionId { get; set; } = "";
        public string Kind { get; set; } = "";
        public string? SourceId { get; set; }
        public string SourceName { get; set; } = "";
        public string? Number { get; set; }
        public string? Author { get; set; }
        public DateTimeOffset? AuthoredAt { get; set; }
        public string? Publisher { get; set; }
        public DateTimeOffset? PublishedAt { get; set; }
        public string Approvals { get; set; } = "[]";
        public DateTimeOffset FetchedAt { get; set; }
        public string? ImportedBy { get; set; }
        public int Major { get; set; }
        public int Minor { get; set; }

        public RevisionOriginItem ToItem() => new()
        {
            RevisionId = RevisionId, Revision = RevisionRow.Format(Major, Minor), Kind = Kind, SourceId = SourceId, SourceName = SourceName, Number = Number, Author = Author, AuthoredAt = AuthoredAt, Publisher = Publisher, PublishedAt = PublishedAt,
            Approvals = SetzereiJson.Read<List<OriginApproval>>(Approvals) ?? [], FetchedAt = FetchedAt, Verified = Kind == "sync", ImportedBy = PrincipalRef.FromColumn(ImportedBy),
        };
    }
}
