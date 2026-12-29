// SPDX-License-Identifier: MIT
using Plakette.Core.Data;
using Plakette.Core.Data.Databases;
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;

namespace Setzerei.Tests.Library;

/// <summary>Datenverbindungen, wie sie das Modul <c>variables</c> liefert.</summary>
internal sealed class FakeConnections(params DataConnectionInfo[] known) : IDataConnections
{
    /// <summary>Womit <see cref="OpenAsync"/> zuletzt aufgerufen wurde.</summary>
    public IReadOnlyCollection<string> Opened { get; private set; } = [];

    /// <summary>Zahl freigegebener Umgebungen.</summary>
    public int Closed { get; private set; }

    public Task<IReadOnlyDictionary<string, DataConnectionInfo>> FindAsync(IReadOnlyCollection<string> idsOrNames, CancellationToken ct = default)
    {
        var found = new Dictionary<string, DataConnectionInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in idsOrNames)
        {
            if (known.FirstOrDefault(k => k.Id == name || string.Equals(k.Name, name, StringComparison.OrdinalIgnoreCase)) is { } info) found[name] = info;
        }
        return Task.FromResult<IReadOnlyDictionary<string, DataConnectionInfo>>(found);
    }

    public Task<IDataConnectionScope> OpenAsync(IReadOnlyCollection<string> connectionIds, int maxRecords, CancellationToken ct = default)
    {
        Opened = connectionIds;
        return Task.FromResult<IDataConnectionScope>(new Scope(this));
    }

    private sealed class Scope(FakeConnections owner) : IDataConnectionScope
    {
        public DatabaseContext Context { get; } = new() { DataSources = new SavedDataSources(null, []) };

        public void Dispose() => owner.Closed++;
    }
}

/// <summary>Globale Variablen, wie sie das Modul <c>variables</c> liefert.</summary>
internal sealed class FakeGlobals(params GlobalVariable[] known) : IGlobalVariables
{
    public Task<IReadOnlyDictionary<string, GlobalVariable>> ReadAsync(IReadOnlyCollection<string> names, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, GlobalVariable>>(known.Where(k => names.Contains(k.Name, StringComparer.OrdinalIgnoreCase)).ToDictionary(k => k.Name, StringComparer.OrdinalIgnoreCase));

    public Task<GlobalReservation> ReserveAsync(DbTx tx, Actor actor, IReadOnlyCollection<string> names, Func<IReadOnlyDictionary<string, GlobalVariable>, IReadOnlyDictionary<string, GlobalVariable>> advance) => throw new NotSupportedException();

    public Task SetAsync(DbTx tx, IAccess access, string name, string value) => throw new NotSupportedException();
}

/// <summary>
/// Freigabe mit einem Ablauf an festen Ordnern: Neue Revisionen beginnen „in Arbeit“, <see cref="Lock"/> sperrt eine zur Prüfung.
/// </summary>
internal sealed class FakeGate(IRevisionPublishing publishing) : IApprovalGate
{
    private readonly Dictionary<string, ApprovalStatus> _states = [];

    /// <summary>Ordner mit Ablauf.</summary>
    public HashSet<string> Folders { get; } = [];

    /// <summary>Dateien, für die sich der Ablauf durch Verschieben geändert hat.</summary>
    public List<string> Moved { get; } = [];

    /// <summary>Endgültig gelöschte Dateien.</summary>
    public List<string> Purged { get; } = [];

    /// <summary>Gibt eine Revision zur Prüfung; sie lässt sich nicht mehr ändern.</summary>
    public void Lock(string revisionId) => _states[revisionId] = ApprovalStatus.Locked;

    /// <summary>Veröffentlicht eine Revision.</summary>
    public async Task<string> PublishAsync(Db db, Actor actor, string revisionId)
    {
        _states[revisionId] = ApprovalStatus.Published;
        return await db.WriteAsync(tx => publishing.PublishAsync(tx, actor, revisionId));
    }

    public Task<string?> WorkflowOfAsync(DbSession session, string? folderId) => Task.FromResult(folderId is not null && Folders.Contains(folderId) ? "ablauf" : null);

    public Task<ApprovalState?> RevisionCreatedAsync(DbTx tx, IAccess access, RevisionRef revision)
    {
        if (revision.FolderId is null || !Folders.Contains(revision.FolderId)) return Task.FromResult<ApprovalState?>(null);
        _states[revision.RevisionId] = ApprovalStatus.InWork;
        return Task.FromResult<ApprovalState?>(State(revision.RevisionId));
    }

    public Task RequireEditableAsync(DbSession session, IAccess access, RevisionRef latest) =>
        _states.GetValueOrDefault(latest.RevisionId) == ApprovalStatus.Locked ? throw CommonErrors.Forbidden.Error() : Task.CompletedTask;

    public Task RequirePrintableAsync(DbSession session, IAccess access, RevisionRef revision) =>
        _states.TryGetValue(revision.RevisionId, out var state) && state != ApprovalStatus.Published ? throw CommonErrors.Forbidden.Error() : Task.CompletedTask;

    public Task<ErrorInfo?> WithdrawnAsync(DbSession session, RevisionRef revision, bool acceptedAsPublished) => Task.FromResult<ErrorInfo?>(null);

    public Task<IReadOnlyDictionary<string, ApprovalState>> StatesAsync(DbSession session, IReadOnlyCollection<string> revisionIds) =>
        Task.FromResult<IReadOnlyDictionary<string, ApprovalState>>(revisionIds.Where(_states.ContainsKey).ToDictionary(id => id, State));

    public Task<IReadOnlyList<string>> FilesMovedAsync(DbTx tx, IAccess access, IReadOnlyCollection<string> fileIds, string? targetFolderId)
    {
        Moved.AddRange(fileIds);
        return Task.FromResult<IReadOnlyList<string>>([]);
    }

    public Task FilesPurgedAsync(DbTx tx, IReadOnlyCollection<string> fileIds)
    {
        Purged.AddRange(fileIds);
        return Task.CompletedTask;
    }

    private ApprovalState State(string id) => new("ablauf", _states[id].ToString(), _states[id].ToString(), _states[id], DateTimeOffset.UnixEpoch);
}
