// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Plakette.Core.Model;
using Plakette.Core.Printing;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Tests;

/// <summary>Druckerverwaltung und Druckerzustand als Attrappe: Halle 1 mit Linie, Halle 2.</summary>
internal sealed class FakePrinters : IPrinterDirectory, IPrinterStatusSource, IHierarchySource
{
    public ConcurrentDictionary<string, PrinterInfo> Items { get; } = new();

    public ConcurrentDictionary<string, PrinterStatusInfo> States { get; } = new();

    public FakePrinters()
    {
        Add("p1", "Drucker A", "halle1");
        Add("p2", "Drucker B", "linie");
        Add("p3", "Drucker C", "halle2");
    }

    public HierarchyKind Kind => HierarchyKind.PrinterGroup;

    public Task<IReadOnlyList<HierarchyNode>> LoadAsync(DbSession session) => Task.FromResult<IReadOnlyList<HierarchyNode>>([new("halle1", null, "Halle 1"), new("linie", "halle1", "Linie 7"), new("halle2", null, "Halle 2")]);

    public PrinterInfo Add(string id, string name, string? group, bool enabled = true) => Items[id] = new PrinterInfo
    {
        Id = id, Name = name, GroupId = group, Connection = PrinterConnection.Network, Address = "127.0.0.1:9100", Language = PrinterLanguage.Zpl, Dpi = 203, Enabled = enabled, Held = false, Version = 1,
        Definition = new PrinterDefinition(id, name, PrinterKind.Network, "127.0.0.1:9100"),
    };

    public void Set(string id, PrinterHealth health, DateTimeOffset since, string? reason = null) =>
        States[id] = new PrinterStatusInfo { PrinterId = id, Health = health, Since = since, Reasons = reason is null ? [] : [reason] };

    public Task<PrinterInfo> FindAsync(IAccess access, string idOrName, PrinterRight right, CancellationToken ct = default) =>
        Task.FromResult(Items.Values.FirstOrDefault(p => (p.Id == idOrName || p.Name == idOrName) && access.HasPrinterGroup(p.GroupId, right)) ?? throw CommonErrors.NotFound.Error());

    public Task<IReadOnlyList<PrinterInfo>> ListAsync(IAccess access, PrinterRight right, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PrinterInfo>>([.. Items.Values.Where(p => access.HasPrinterGroup(p.GroupId, right)).OrderBy(p => p.Name)]);

    public Task<IReadOnlyDictionary<string, PrinterInfo>> GetAsync(DbSession session, IReadOnlyCollection<string> ids) =>
        Task.FromResult<IReadOnlyDictionary<string, PrinterInfo>>(Items.Values.Where(p => ids.Contains(p.Id)).ToDictionary(p => p.Id));

    public Task<IReadOnlyList<PrinterInfo>> QueuesAsync(DbSession session) => Task.FromResult<IReadOnlyList<PrinterInfo>>([.. Items.Values.OrderBy(p => p.Id)]);

    public Task<IReadOnlyDictionary<string, PrinterStatusInfo>> GetAsync(IReadOnlyCollection<string> printerIds, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, PrinterStatusInfo>>(States.Where(s => printerIds.Contains(s.Key)).ToDictionary(s => s.Key, s => s.Value));

    public Task<DateTimeOffset?> LastOfflineAsync(string printerId, CancellationToken ct = default) => Task.FromResult<DateTimeOffset?>(null);

    public Task ReportAsync(string printerId, PrinterHealth health, string? reasonKey, CancellationToken ct = default) => Task.CompletedTask;

    public Task<IDisposable?> TryConnectAsync(ILease lease, string printerId, TimeSpan wait, CancellationToken ct = default) => Task.FromResult<IDisposable?>(null);
}

/// <summary>Meldet Druckaufträge so, wie es das Druckmodul tut.</summary>
internal sealed class FakePrinting(SetzereiFixture server)
{
    /// <summary>Legt einen Auftrag an und führt ihn durch die Zustände.</summary>
    public async Task<PrintJobInfo> PrintAsync(Func<PrintJobInfo, PrintJobInfo>? change = null, PrintJobRecord? record = null, params PrintJobState[] states)
    {
        var now = server.Time.GetUtcNow();
        var info = new PrintJobInfo
        {
            Id = Ids.New(now), State = PrintJobState.Queued, Name = "Versand", Printer = new NamedRef("p1", "Drucker A"), PrinterGroupId = "halle1", Template = new NamedRef("t1", "Versandetikett"), Revision = "3", Labels = 2,
            CreatedBy = new PrincipalRef(server.AdminId, "Anna Admin", ActorKind.User), CreatedAt = now, ChangedAt = now, Source = PrintSource.Web, Computer = "PC-1",
        };
        info = change?.Invoke(info) ?? info;
        await server.Db.WriteAsync(async tx =>
        {
            foreach (var observer in server.Get<IEnumerable<IPrintJobObserver>>()) await observer.ChangedAsync(tx, new PrintJobChange(info, null));
            if (record is not null) await server.Get<IPrintJobRecorder>().RecordAsync(tx, info.Id, record);
        });
        foreach (var state in states.Length > 0 ? states : [PrintJobState.Sending, PrintJobState.Sent]) info = await MoveAsync(info, state);
        return info;
    }

    public async Task<PrintJobInfo> MoveAsync(PrintJobInfo info, PrintJobState state, ErrorInfo? error = null)
    {
        var next = info with { State = state, Error = error, ChangedAt = server.Time.GetUtcNow() };
        await server.Db.WriteAsync(async tx =>
        {
            foreach (var observer in server.Get<IEnumerable<IPrintJobObserver>>()) await observer.ChangedAsync(tx, new PrintJobChange(next, info.State));
        });
        return next;
    }

    /// <summary>Etiketten mit einem Wert je Etikett.</summary>
    public static PrintJobRecord Labels(string field, params string[] values) => new()
    {
        Labels = [.. values.Select((v, i) => new PrintedLabel { Quantity = 1, Record = i, Values = new Dictionary<string, string> { [field] = v, ["Kennwort"] = "geheim" } })],
        Metadata = new Dictionary<string, string> { ["Auftrag"] = "4711" }, Material = new PrintMaterial(100, 150), HiddenFields = ["Kennwort"],
    };
}
