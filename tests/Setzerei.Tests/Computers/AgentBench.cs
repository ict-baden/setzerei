// SPDX-License-Identifier: MIT
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Plakette.Core.Devices;
using Plakette.Core.Platform;
using Setzerei.Agent;
using Setzerei.Core;
using Setzerei.Core.Computers;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Tests.Printers;
using Setzerei.Tests.Printing;

namespace Setzerei.Tests.Computers;

/// <summary>Warteschlangen eines erfundenen Computers. Nichts davon erreicht die Drucker des Rechners, auf dem die Tests laufen.</summary>
internal sealed class FakeQueues : IPrinterProvider, IPrinterDriverSettings
{
    private readonly List<(string Queue, byte[] Data, string Name)> _sent = [];

    public Dictionary<string, PrinterDriverInfo> Queues { get; } = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<(string Queue, byte[] Data, string Name)> Sent
    {
        get
        {
            lock (_sent) return [.. _sent];
        }
    }

    /// <summary>Läuft statt des Sendens, z. B. um hängen zu bleiben oder zu scheitern.</summary>
    public Func<CancellationToken, Task>? OnSend { get; set; }

    public bool IsSupported => true;

    public string? UnsupportedReason => null;

    public string? DefaultPrinterName => Queues.Keys.FirstOrDefault();

    public string DriverDataFormat => "";

    public bool HasDialog => false;

    public FakeQueues Add(string name, string port = "USB001", string driver = "Musterdruck 203 dpi")
    {
        Queues[name] = new PrinterDriverInfo(name, driver, null, port, driver);
        return this;
    }

    public IReadOnlyList<SystemPrinter> List() => [.. Queues.Keys.Select(q => new SystemPrinter(q, q == DefaultPrinterName, null))];

    public PrinterDriverInfo? DriverInfo(string queueName) => Queues.GetValueOrDefault(queueName);

    public async Task SendRawAsync(string queueName, byte[] data, string jobName, CancellationToken ct)
    {
        lock (_sent) _sent.Add((queueName, data, jobName));
        if (OnSend is { } wait) await wait(ct);
    }

    public byte[]? ShowDialog(string queueName, byte[]? current, nint owner) => throw new NotSupportedException();

    public bool ShowPrinterProperties(string queueName, nint owner) => throw new NotSupportedException();

    public IReadOnlyList<DriverOption> Options(string queueName) => [];

    public byte[]? ApplyOptions(string queueName, IReadOnlyDictionary<string, string> options) => throw new NotSupportedException();
}

/// <summary>Leitung zum Testserver, die an jeder Stelle reißen kann.</summary>
internal sealed class Wire
{
    /// <summary>Die Leitung ist tot: Nichts geht hin oder zurück.</summary>
    public volatile bool Down;

    /// <summary>Verwirft die Anfrage, bevor der Server sie sieht.</summary>
    public Func<string, bool> LoseRequest { get; set; } = _ => false;

    /// <summary>Verwirft die Antwort: Der Server hat gehandelt, der Agent erfährt es nicht. Bekommt Weg und Text der Antwort.</summary>
    public Func<string, string, bool> LoseAnswer { get; set; } = (_, _) => false;

    /// <summary>Verändert die Antwort.</summary>
    public Func<string, byte[], byte[]> Change { get; set; } = (_, bytes) => bytes;

    /// <summary>Die Druckdaten kommen höchstens so schnell; 0 heißt ungebremst.</summary>
    public int BytesPerSecond { get; set; }

    /// <summary>Nach so vielen Bytes Druckdaten reißt jede einzelne Übertragung ab; 0 heißt nie.</summary>
    public int BreakAfter { get; set; }

    /// <summary>So viele Bytes Druckdaten kamen beim Agenten an, über alle Versuche.</summary>
    public long DataBytes => Interlocked.Read(ref _dataBytes);

    private long _dataBytes;

    public HttpMessageHandler Open(Func<HttpMessageHandler> server) => new Handler(this, server);

    private sealed class Handler(Wire wire, Func<HttpMessageHandler> server) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (wire.Down || wire.LoseRequest(path)) throw new HttpRequestException("Leitung unterbrochen");
            using var inner = new HttpMessageInvoker(server());
            using var cut = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var answer = inner.SendAsync(request, cut.Token);
            while (await Task.WhenAny(answer, Task.Delay(20, CancellationToken.None)) != answer)
            {
                if (!wire.Down) continue;
                await cut.CancelAsync();
                throw new HttpRequestException("Leitung unterbrochen");
            }
            var response = await answer;
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (wire.Down || wire.LoseAnswer(path, System.Text.Encoding.UTF8.GetString(bytes))) throw new HttpRequestException("Leitung unterbrochen");
            var (range, changed) = (response.Content.Headers.ContentRange, wire.Change(path, bytes));
            var slow = path.EndsWith("/data", StringComparison.Ordinal) && response.IsSuccessStatusCode;
            response.Content = slow ? new StreamContent(new SlowStream(wire, changed)) : new ByteArrayContent(changed);
            response.Content.Headers.ContentRange = range;
            response.Content.Headers.ContentLength = changed.Length;
            return response;
        }
    }

    private sealed class SlowStream(Wire wire, byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (wire.Down || (wire.BreakAfter > 0 && Position >= wire.BreakAfter)) throw new IOException("Leitung unterbrochen");
            var count = wire.BytesPerSecond > 0 ? Math.Max(1, wire.BytesPerSecond / 20) : buffer.Length;
            if (wire.BreakAfter > 0) count = Math.Min(count, wire.BreakAfter - (int)Position);
            if (wire.BytesPerSecond > 0) await Task.Delay(50, cancellationToken);
            count = Read(buffer.Span[..Math.Min(count, buffer.Length)]);
            Interlocked.Add(ref wire._dataBytes, count);
            return count;
        }
    }
}

/// <summary>Ein Computer mit laufendem Agenten, eigenem Datenordner und erfundenen Warteschlangen.</summary>
internal sealed class AgentRun : IAsyncDisposable
{
    public static readonly AgentTimes FastTimes = new()
    {
        Ready = TimeSpan.FromSeconds(3), Send = TimeSpan.FromSeconds(20), Stop = TimeSpan.FromSeconds(2), Retry = TimeSpan.FromMilliseconds(50), MaxRetry = TimeSpan.FromMilliseconds(200), Refused = TimeSpan.FromMilliseconds(200),
        Inventory = TimeSpan.FromMilliseconds(300), Progress = TimeSpan.FromMilliseconds(50), Welcome = TimeSpan.FromSeconds(5), Watch = TimeSpan.FromMilliseconds(50), Printing = PrintServer.FastTimes,
    };

    private readonly TempFolder _folder;
    private readonly AgentTimes _times;
    private AgentWorker? _worker;

    private AgentRun(AgentBench bench, TempFolder folder, FakeQueues queues, AgentTimes? times)
    {
        (Bench, _folder, Queues, _times) = (bench, folder, queues, times ?? FastTimes);
        Files = new AgentFiles(new DataFolder(folder.Path));
    }

    public AgentBench Bench { get; }

    public AgentFiles Files { get; }

    public FakeQueues Queues { get; }

    public Wire Wire { get; private set; } = new();

    public string Id { get; private set; } = "";

    /// <summary>Meldet einen Computer mit einem Code an, wie es der Befehl <c>connect</c> tut.</summary>
    public static async Task<AgentRun> ConnectAsync(AgentBench bench, string id, string code, AgentPolicy? policy = null, FakeQueues? queues = null, AgentTimes? times = null)
    {
        var run = new AgentRun(bench, new TempFolder(), queues ?? new FakeQueues().Add("Etiketten"), times) { Id = id };
        run.Files.Save(policy ?? new AgentPolicy());
        await run.EnrollAsync(code);
        return run;
    }

    public async Task<AgentEnrolled> EnrollAsync(string code)
    {
        var connection = AgentConnection.Create("http://localhost", null, false, null);
        using var link = new ServerLink(connection, null, Wire.Open(Bench.Handler));
        var enrolled = await link.EnrollAsync(new AgentEnroll { Code = code, Machine = "PC-TEST", System = "Testsystem", Version = "0.1", ProtocolMin = 1, ProtocolMax = 1 }, default);
        Files.Save(connection with { ComputerId = enrolled.ComputerId, Computer = enrolled.Name, Key = KeyProtection.Protect(enrolled.Key) });
        return enrolled;
    }

    public string Key => KeyProtection.Unprotect(Files.Connection()!.Key);

    public async Task StartAsync()
    {
        _worker = new AgentWorker(Files, _times, Bench.Server.Time, Bench.Log, () => Queues, () => Wire.Open(Bench.Handler));
        await _worker.StartAsync(default);
    }

    /// <summary>Beendet den Agenten ordentlich.</summary>
    public async Task StopAsync()
    {
        if (_worker is null) return;
        await _worker.StopAsync(default);
        _worker.Dispose();
        _worker = null;
    }

    /// <summary>
    /// Der Rechner fällt aus: Was der Agent bis hierher auf dem Datenträger hat, bleibt; seine Leitung ist sofort tot. Zurück kommt der Agent
    /// nach dem Neustart.
    /// </summary>
    public AgentRun Crash()
    {
        Wire.Down = true;
        return Copy(Queues);
    }

    /// <summary>Kopie des Rechners samt Ordner des Agenten, wie sie beim Klonen einer Maschine im Betrieb entsteht.</summary>
    public AgentRun Copy(FakeQueues queues)
    {
        var folder = new TempFolder();
        foreach (var file in new[] { AgentFiles.ConnectionFile, AgentFiles.PolicyFile, AgentFiles.JournalFile })
        {
            if (!File.Exists(Files.Folder.Path(file))) continue;
            using var source = new FileStream(Files.Folder.Path(file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var target = File.Create(folder.File(file));
            source.CopyTo(target);
        }
        return new AgentRun(Bench, folder, queues, _times) { Id = Id };
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _folder.Dispose();
    }
}

/// <summary>Server mit kurzen Fristen und echten Modulen, dazu Agenten im selben Prozess.</summary>
internal sealed class AgentBench : IAsyncDisposable
{
    public static readonly ComputerTimes FastTimes = new()
    {
        Hold = TimeSpan.FromSeconds(2), Poll = TimeSpan.FromMilliseconds(100), PickUp = TimeSpan.FromSeconds(6), Grace = TimeSpan.FromSeconds(1), Answer = TimeSpan.FromSeconds(4), Exclusive = TimeSpan.FromSeconds(3), Challenge = TimeSpan.FromSeconds(1),
    };

    private readonly List<IAsyncDisposable> _parts = [];
    private readonly LoggerFactory _logs = new();

    private AgentBench(SetzereiFixture server) => Server = server;

    public SetzereiFixture Server { get; }

    public TestClient Admin { get; private set; } = null!;

    /// <summary>Neue Sitzung, wenn die alte abgelaufen ist.</summary>
    public async Task SignInAsync() => Admin = await Server.SignInAsync();

    public ILogger<AgentWorker> Log => _logs.CreateLogger<AgentWorker>();

    /// <summary>Weg zum gerade laufenden Server; nach einem Neustart zum neuen.</summary>
    public HttpMessageHandler Handler()
    {
        try
        {
            return Server.App.GetTestServer().CreateHandler();
        }
        catch (InvalidOperationException ex)
        {
            throw new HttpRequestException("Server aus", ex);
        }
    }

    public static async Task<AgentBench> StartAsync(DatabaseKind kind = DatabaseKind.Sqlite, ComputerTimes? times = null, Action<IServiceCollection>? services = null)
    {
        var server = await PrinterTestData.StartQuietAsync(kind, Services(times, services));
        return new AgentBench(server) { Admin = await server.SignInAsync() };
    }

    public static Action<IServiceCollection> Services(ComputerTimes? times = null, Action<IServiceCollection>? services = null) => s =>
    {
        s.AddSingleton(PrintServer.FastTimes);
        s.AddSingleton(times ?? FastTimes);
        services?.Invoke(s);
    };

    /// <summary>Legt einen Computer an und startet seinen Agenten.</summary>
    public async Task<AgentRun> AddComputerAsync(string name = "Lager Nord", AgentPolicy? policy = null, FakeQueues? queues = null, string? groupId = null, string? siteId = null, bool start = true, AgentTimes? times = null)
    {
        var (id, code) = await CreateAsync(name, groupId, siteId);
        var run = Track(await AgentRun.ConnectAsync(this, id, code, policy, queues, times));
        if (start)
        {
            await run.StartAsync();
            await StateAsync(id, "connected");
            await UntilAsync(async () => (await Admin.GetAsync($"/computers/{id}").Ok())["inventoryAt"] is not null, "Warteschlangen gemeldet");
        }
        return run;
    }

    public async Task<(string Id, string Code)> CreateAsync(string name, string? groupId = null, string? siteId = null)
    {
        var id = (string)(await Admin.PostAsync("/computers", new { name, groupId, siteId }).Ok(HttpStatusCode.Created))["id"]!;
        return (id, await CodeAsync(id));
    }

    public async Task<string> CodeAsync(string id) => (string)(await Admin.PostAsync($"/computers/{id}/code", new { }).Ok())["code"]!;

    public T Track<T>(T part) where T : IAsyncDisposable
    {
        _parts.Add(part);
        return part;
    }

    public PrinterSimulator Device() => Track(PrinterSimulator.Start());

    /// <summary>Drucker, den der Agent anspricht.</summary>
    public async Task<string> AddPrinterAsync(AgentRun agent, string address, string name = "Tor 1", string connection = "system") =>
        (string)(await Admin.PostAsync("/printers", new { name, address, connection, computerId = agent.Id }).Ok(HttpStatusCode.Created))["id"]!;

    public Task<PrintJobInfo> PrintAsync(string printer, byte[]? data = null, string name = "Kiste") =>
        Server.Get<IPrintService>().SubmitRawAsync(Server.System, new RawPrintRequest { Printer = printer, Data = data ?? "^XA^FO10,10^FDKiste^FS^XZ"u8.ToArray(), JobName = name, Source = PrintSource.Api });

    /// <summary>Wartet, bis ein Auftrag einen der Zustände hat.</summary>
    public async Task<PrintJobInfo> UntilAsync(string job, params PrintJobState[] states)
    {
        PrintJobInfo info = null!;
        await UntilAsync(async () =>
        {
            info = await Server.Get<IPrintService>().GetAsync(Server.System, job);
            return states.Contains(info.State);
        }, () => $"{string.Join("/", states)}, ist {info.State} ({info.Error?.Key})");
        return info;
    }

    /// <summary>Lässt nach dem Ausfall eines Computers Zeit vergehen. Vorher läuft seine offene Anfrage beim Server aus, sonst zählte sie als Lebenszeichen nach dem Zeitsprung.</summary>
    public async Task PassAsync(TimeSpan time)
    {
        await Task.Delay(FastTimes.Hold + TimeSpan.FromSeconds(1));
        Server.Time.Advance(time);
    }

    public Task StateAsync(string computer, string state) => UntilAsync(async () => (string)(await Admin.GetAsync($"/computers/{computer}").Ok())["state"]! == state, $"Computer {state}");

    public static Task UntilAsync(Func<Task<bool>> done, string what) => UntilAsync(done, () => what);

    public static async Task UntilAsync(Func<Task<bool>> done, Func<string> what)
    {
        for (var i = 0; i < 800; i++)
        {
            if (await done()) return;
            await Task.Delay(25);
        }
        throw new Xunit.Sdk.XunitException("Nicht erreicht: " + what());
    }

    /// <summary>Stände der Aufträge an die Computer.</summary>
    public Task<IReadOnlyList<string>> OrdersAsync() => Server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT state FROM computer_orders WHERE kind = 'print' ORDER BY created_at, id"));

    public async Task<JsonNode> ComputerAsync(string id) => (await Admin.GetAsync($"/computers/{id}").Ok()).Json;

    public async ValueTask DisposeAsync()
    {
        for (var i = _parts.Count - 1; i >= 0; i--) await _parts[i].DisposeAsync();
        await Server.DisposeAsync();
        _logs.Dispose();
    }
}
