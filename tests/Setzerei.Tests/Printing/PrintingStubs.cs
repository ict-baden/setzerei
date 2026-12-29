// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Data;
using Plakette.Core.Format;
using Plakette.Core.Model;
using Plakette.Core.Printing;
using Plakette.Core.Production;
using Plakette.Core.Rendering;
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;
using SkiaSharp;
using ApprovalState = Setzerei.Core.Approval.ApprovalState;

namespace Setzerei.Tests.Printing;

/// <summary>
/// Kleine Attrappen der Module, von denen der Druck lebt: Ablage, Freigabe, Drucker, Variablen. Alles im Speicher, mit denselben Regeln für
/// Rechte wie in den Verträgen. Zwei Knoten eines Tests teilen sich ein Exemplar, wie sie sich sonst die Datenbank teilen.
/// </summary>
internal sealed class PrintingStubs
{
    public PrintingStubs() => Library = new StubLibrary(Variables);

    public StubLibrary Library { get; }

    public StubGate Gate { get; } = new();

    public StubPrinters Printers { get; } = new();

    public StubVariables Variables { get; } = new();

    /// <summary>Meldet die Attrappen an, vor allem anderen des Tests.</summary>
    public void AddTo(IServiceCollection services)
    {
        services.AddSingleton<ILibrary>(Library);
        services.AddSingleton<ITemplateGuard>(Library);
        services.AddSingleton<IPreviewRenderer>(Library);
        services.AddSingleton<IApprovalGate>(Gate);
        services.AddSingleton<IPrinterDirectory>(Printers);
        services.AddSingleton<IPrinterStatusSource>(Printers);
        services.AddSingleton<IPrinterControl>(sp => new StubPrinters.Control(Printers, sp.GetRequiredService<IEventHub>()));
        services.AddSingleton<IGlobalVariables>(Variables);
    }
}

/// <summary>Ablage mit Vorlagen im Speicher.</summary>
internal sealed class StubLibrary(StubVariables variables) : ILibrary, ITemplateGuard, IPreviewRenderer
{
    private readonly ConcurrentDictionary<string, TemplateFile> _files = new(StringComparer.Ordinal);

    /// <summary>Grenzen, die für jede Vorlage gelten.</summary>
    public TemplateLimits Limits { get; set; } = new();

    /// <summary>Legt eine Vorlage an; dieselbe Stelle noch einmal ergibt eine neue Revision.</summary>
    public TemplateFile Add(string path, LabelDocument document, bool published = true, string? folderId = null)
    {
        var content = LabelFile.SerializeToUtf8(document);
        var old = _files.Values.FirstOrDefault(f => f.File.Path == path + ".plakette");
        var number = old is null ? 1 : int.Parse(old.Revision.Split('.')[0], CultureInfo.InvariantCulture) + 1;
        var revision = published ? $"{number}.0" : $"{number - 1}.1";
        var file = new TemplateFile
        {
            File = new LibraryFileRef
            {
                Id = old?.File.Id ?? Ids.New(), Name = path.Split('/')[^1] + ".plakette", Path = path + ".plakette", Kind = LibraryFileKind.Template, FolderId = folderId, Revision = revision,
                PublishedRevision = published ? revision : null,
            },
            RevisionId = Ids.New(),
            Revision = revision,
            Published = published,
            ContentSha256 = ContentHash.Of(content),
            TemplateHash = TemplateHash.Of(document),
            Content = content,
        };
        _files[file.File.Id] = file;
        return file;
    }

    /// <summary>Löscht eine Vorlage.</summary>
    public void Remove(string fileId) => _files.TryRemove(fileId, out _);

    public Task<TemplateFile> GetForPrintAsync(IAccess access, string fileIdOrPath, string? revision = null, TemplateUse use = TemplateUse.Print, CancellationToken ct = default)
    {
        var path = fileIdOrPath.Replace('\\', '/');
        if (!path.EndsWith(".plakette", StringComparison.OrdinalIgnoreCase)) path += ".plakette";
        var file = _files.GetValueOrDefault(fileIdOrPath) ?? _files.Values.FirstOrDefault(f => string.Equals(f.File.Path, path, StringComparison.OrdinalIgnoreCase)) ?? throw CommonErrors.NotFound.Error();
        access.RequireFolder(file.File.FolderId, use == TemplateUse.Print ? FolderRight.Print : FolderRight.Read);
        if (revision is not null && revision != "latest" && revision != file.Revision) throw CommonErrors.NotFound.Error();
        return Task.FromResult(file);
    }

    public Task<Page<LibraryFileRef>> TemplatesAsync(IAccess access, string? query = null, string? folderId = null, int limit = 100, string? cursor = null, CancellationToken ct = default, string? sort = null) =>
        Task.FromResult(new Page<LibraryFileRef>([.. _files.Values.Select(f => f.File).Where(f => access.HasFolder(f.FolderId, FolderRight.Print) && (query is null || f.Path.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Take(limit)], null, _files.Count));

    public async Task<LibraryFileRef> FindAsync(IAccess access, string fileIdOrPath, CancellationToken ct = default) => (await GetForPrintAsync(access, fileIdOrPath, null, TemplateUse.Preview, ct)).File;

    public Task<RevisionRef?> RevisionAsync(DbSession session, string revisionId) => Task.FromResult(_files.Values.FirstOrDefault(f => f.RevisionId == revisionId) is { } file
        ? new RevisionRef(file.File.Id, file.RevisionId, file.File.FolderId, file.ContentSha256, null) : null);

    public Task<IReadOnlyDictionary<string, LibraryFileRef>> GetAsync(IReadOnlyCollection<string> fileIds, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, LibraryFileRef>>(_files.Where(f => fileIds.Contains(f.Key)).ToDictionary(f => f.Key, f => f.Value.File));

    public Task<TemplateReport> InspectAsync(byte[] content, string? folderId, CancellationToken ct = default) => Task.FromResult(new TemplateReport([], []));

    public Task<GuardedTemplate> OpenAsync(IAccess access, TemplateFile template, TemplateUse use, CancellationToken ct = default) => Task.FromResult(new GuardedTemplate
    {
        Source = template,
        Document = Read(template),
        ReadFile = name => throw new IOException($"{name} fehlt"),
        Limits = Limits,
    });

    public Task<PreviewImage> RenderAsync(IAccess access, PreviewRequest request, CancellationToken ct = default) => Task.Run(() =>
    {
        var quantity = Math.Max(request.Copy + 1, request.Quantity ?? 1);
        var document = Read(request.Template);
        var prompts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var starts = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in request.Values)
        {
            if (document.Variables.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)) is CounterVariable)
            {
                if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var start)) starts[name] = start;
            }
            else prompts[name] = value;
        }
        var engine = LabelDataEngine.ForJob(new PrintJob(document, quantity, 1, prompts, starts) { Data = new DataContext { ReadFile = _ => throw new IOException(), Globals = variables.All(request.Globals) } }, SystemClock.Instance);
        var errors = engine.Validate(quantity);
        if (errors.Count > 0) throw new Validation().Add($"values.{errors[0].VariableName}", "printing.data", ("message", errors[0].Message)).ToException();
        var setup = document.Setup;
        var longest = Math.Max(setup.WidthMm, setup.HeightMm) * setup.Dpi / 25.4;
        using var bitmap = LabelRenderer.Render(document, engine.Resolve(request.Copy), new RenderOptions { Scale = request.MaxSize is { } max ? Math.Min(2, max / longest) : 1 });
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var png = data.ToArray();
        return new PreviewImage(png, bitmap.Width, bitmap.Height, ContentHash.Of(png)[..32]);
    }, ct);

    private static LabelDocument Read(TemplateFile template) => LabelFile.Deserialize(global::System.Text.Encoding.UTF8.GetString(template.Content));
}

/// <summary>Prüfsumme wie im Inhaltsspeicher.</summary>
internal static class ContentHash
{
    public static string Of(byte[] data) => Convert.ToHexStringLower(global::System.Security.Cryptography.SHA256.HashData(data));
}

/// <summary>Freigabe, die einzelne Revisionen sperrt.</summary>
internal sealed class StubGate : IApprovalGate
{
    public static readonly ErrorCode NotApproved = new(409, "SET-9001", "common.forbidden");
    public static readonly ErrorCode Withdrawn = new(409, "SET-9002", "common.forbidden");

    /// <summary>Revisionen, deren Freigabe zurückgezogen ist.</summary>
    public ConcurrentDictionary<string, bool> WithdrawnRevisions { get; } = new();

    /// <summary>Revisionen, die nie freigegeben waren.</summary>
    public ConcurrentDictionary<string, bool> UnapprovedRevisions { get; } = new();

    public Task RequirePrintableAsync(DbSession session, IAccess access, RevisionRef revision) =>
        UnapprovedRevisions.ContainsKey(revision.RevisionId) ? Task.FromException(NotApproved.Error()) : Task.CompletedTask;

    public Task<ErrorInfo?> WithdrawnAsync(DbSession session, RevisionRef revision, bool acceptedAsPublished) =>
        Task.FromResult(acceptedAsPublished && WithdrawnRevisions.ContainsKey(revision.RevisionId) ? Withdrawn.Error().ToInfo() : null);

    public Task<string?> WorkflowOfAsync(DbSession session, string? folderId) => Task.FromResult<string?>(null);

    public Task<ApprovalState?> RevisionCreatedAsync(DbTx tx, IAccess access, RevisionRef revision) => Task.FromResult<ApprovalState?>(null);

    public Task RequireEditableAsync(DbSession session, IAccess access, RevisionRef latest) => Task.CompletedTask;

    public Task<IReadOnlyDictionary<string, ApprovalState>> StatesAsync(DbSession session, IReadOnlyCollection<string> revisionIds) =>
        Task.FromResult<IReadOnlyDictionary<string, ApprovalState>>(new Dictionary<string, ApprovalState>());

    public Task<IReadOnlyList<string>> FilesMovedAsync(DbTx tx, IAccess access, IReadOnlyCollection<string> fileIds, string? targetFolderId) => Task.FromResult<IReadOnlyList<string>>([]);

    public Task FilesPurgedAsync(DbTx tx, IReadOnlyCollection<string> fileIds) => Task.CompletedTask;
}

/// <summary>Druckerverzeichnis mit Zustand im Speicher.</summary>
internal sealed class StubPrinters : IPrinterDirectory, IPrinterStatusSource
{
    private readonly ConcurrentDictionary<string, PrinterInfo> _printers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PrinterStatusInfo> _states = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _offline = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _connections = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<(string PrinterId, PrinterHealth Health, string? Reason)> _reports = new();

    /// <summary>Was der Sender über die Geräte gemeldet hat.</summary>
    public IReadOnlyList<(string PrinterId, PrinterHealth Health, string? Reason)> Reports => [.. _reports];

    /// <summary>Alle Drucker.</summary>
    public IReadOnlyList<PrinterInfo> All => [.. _printers.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>Legt einen Drucker an.</summary>
    public PrinterInfo Add(string name, string address, PrinterConnection connection = PrinterConnection.Network, PrinterLanguage language = PrinterLanguage.Zpl, int dpi = 203, string? groupId = null)
    {
        var printer = new PrinterInfo
        {
            Id = Ids.New(), Name = name, Address = address, Connection = connection, Language = language, Dpi = dpi, GroupId = groupId, Enabled = true, Held = false, Version = 1,
            Definition = new PrinterDefinition("x", name, PrinterKind.Network, address, dpi) { Language = language },
        };
        _printers[printer.Id] = printer;
        return printer;
    }

    /// <summary>Legt einen Verbund an.</summary>
    public PrinterInfo AddGroup(string name, PrinterGroupMode mode, params PrinterInfo[] members)
    {
        var group = Add(name, "", PrinterConnection.Group, members[0].Language, members[0].Dpi);
        return Change(group.Id, g => g with { MemberIds = [.. members.Select(m => m.Id)], GroupMode = mode });
    }

    /// <summary>Ändert einen Drucker.</summary>
    public PrinterInfo Change(string id, Func<PrinterInfo, PrinterInfo> change) => _printers[id] = change(_printers[id]) with { Version = _printers[id].Version + 1 };

    /// <summary>Löscht einen Drucker.</summary>
    public void Remove(string id) => _printers.TryRemove(id, out _);

    /// <summary>Setzt den Zustand, als hätte die Abfrage ihn gemeldet.</summary>
    public void SetStatus(string id, PrinterHealth health, params string[] reasons)
    {
        if (health == PrinterHealth.Offline && _states.GetValueOrDefault(id)?.Health != health) _offline[id] = DateTimeOffset.UtcNow;
        _states[id] = new PrinterStatusInfo { PrinterId = id, Health = health, Reasons = reasons, CheckedAt = DateTimeOffset.UtcNow, Since = DateTimeOffset.UtcNow };
    }

    /// <summary>Belegt die Verbindung eines Druckers, wie es eine Zustandsabfrage täte.</summary>
    public async Task<IDisposable> OccupyAsync(string id)
    {
        var gate = _connections.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        return new Holder(gate);
    }

    public Task<PrinterInfo> FindAsync(IAccess access, string idOrName, PrinterRight right, CancellationToken ct = default)
    {
        var printer = _printers.GetValueOrDefault(idOrName) ?? _printers.Values.FirstOrDefault(p => string.Equals(p.Name, idOrName, StringComparison.OrdinalIgnoreCase)) ?? throw CommonErrors.NotFound.Error();
        access.RequirePrinterGroup(printer.GroupId, right);
        return Task.FromResult(printer);
    }

    public Task<IReadOnlyList<PrinterInfo>> ListAsync(IAccess access, PrinterRight right, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PrinterInfo>>([.. All.Where(p => p.Enabled && access.HasPrinterGroup(p.GroupId, right))]);

    public Task<IReadOnlyDictionary<string, PrinterInfo>> GetAsync(DbSession session, IReadOnlyCollection<string> ids) =>
        Task.FromResult<IReadOnlyDictionary<string, PrinterInfo>>(ids.Distinct().Where(_printers.ContainsKey).ToDictionary(id => id, id => _printers[id]));

    public Task<IReadOnlyList<PrinterInfo>> QueuesAsync(DbSession session) => Task.FromResult<IReadOnlyList<PrinterInfo>>([.. All.Where(p => p.Connection != PrinterConnection.Group)]);

    public Task<IReadOnlyDictionary<string, PrinterStatusInfo>> GetAsync(IReadOnlyCollection<string> printerIds, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, PrinterStatusInfo>>(printerIds.Distinct().Where(_states.ContainsKey).ToDictionary(id => id, id => _states[id]));

    public Task<DateTimeOffset?> LastOfflineAsync(string printerId, CancellationToken ct = default) => Task.FromResult(_offline.TryGetValue(printerId, out var at) ? at : (DateTimeOffset?)null);

    public Task ReportAsync(string printerId, PrinterHealth health, string? reasonKey, CancellationToken ct = default)
    {
        _reports.Enqueue((printerId, health, reasonKey));
        SetStatus(printerId, health, reasonKey is null ? [] : [reasonKey]);
        return Task.CompletedTask;
    }

    public async Task<IDisposable?> TryConnectAsync(ILease lease, string printerId, TimeSpan wait, CancellationToken ct = default)
    {
        Assert.Equal(PrinterLease.NameOf(printerId), lease.Name);
        var gate = _connections.GetOrAdd(printerId, _ => new SemaphoreSlim(1, 1));
        return await gate.WaitAsync(wait, ct) ? new Holder(gate) : null;
    }

    private sealed class Holder(SemaphoreSlim gate) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) gate.Release();
        }
    }

    /// <summary>Anhalten und Fortsetzen; meldet wie das echte Modul das Thema <c>printers</c>.</summary>
    internal sealed class Control(StubPrinters owner, IEventHub events) : IPrinterControl
    {
        public async Task SetHeldAsync(IAccess access, string printerId, bool held, string? reason = null, CancellationToken ct = default)
        {
            var printer = await owner.FindAsync(access, printerId, PrinterRight.Control, ct);
            owner.Change(printer.Id, p => p with { Held = held, ControlReason = held ? reason : null });
            events.Publish("printers", new { id = printer.Id }, new EventScope { PrinterGroupId = printer.GroupId ?? "" });
        }
    }
}

/// <summary>Globale Variablen im Speicher.</summary>
internal sealed class StubVariables : IGlobalVariables
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, GlobalVariable> _values = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Zahl der Reservierungen.</summary>
    public int Reservations { get; private set; }

    /// <summary>Legt einen Zähler an.</summary>
    public void AddCounter(string name, long next)
    {
        lock (_gate) _values[name] = new GlobalVariable { Id = Ids.New(), Name = name, Kind = GlobalVariableKind.Counter, Value = next.ToString(CultureInfo.InvariantCulture), Allowed = AllowedCharacters.Digits };
    }

    /// <summary>Aktueller Stand.</summary>
    public string Value(string name)
    {
        lock (_gate) return _values[name].Value;
    }

    /// <summary>Alle Werte, für die Vorschau.</summary>
    public IReadOnlyDictionary<string, GlobalVariable> All(IReadOnlyDictionary<string, string>? replaced)
    {
        lock (_gate)
        {
            var all = Pick(_values.Keys);
            foreach (var (name, value) in replaced ?? new Dictionary<string, string>()) if (all.TryGetValue(name, out var variable)) variable.Value = value;
            return all;
        }
    }

    public Task<IReadOnlyDictionary<string, GlobalVariable>> ReadAsync(IReadOnlyCollection<string> names, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(Pick(names));
    }

    public Task<GlobalReservation> ReserveAsync(DbTx tx, Actor actor, IReadOnlyCollection<string> names, Func<IReadOnlyDictionary<string, GlobalVariable>, IReadOnlyDictionary<string, GlobalVariable>> advance)
    {
        lock (_gate)
        {
            var before = Pick(names);
            var after = advance(before);
            foreach (var (name, value) in after) _values[name] = value;
            Reservations++;
            return Task.FromResult(new GlobalReservation(before, after));
        }
    }

    public Task SetAsync(DbTx tx, IAccess access, string name, string value)
    {
        lock (_gate) _values[name].Value = value;
        return Task.CompletedTask;
    }

    private IReadOnlyDictionary<string, GlobalVariable> Pick(IReadOnlyCollection<string> names) =>
        names.Where(_values.ContainsKey).ToDictionary(n => n, n => Copy(_values[n]), StringComparer.OrdinalIgnoreCase);

    private static GlobalVariable Copy(GlobalVariable value) => SetzereiJson.Read<GlobalVariable>(SetzereiJson.Write(value))!;
}
