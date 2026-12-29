// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Library;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Printing;

/// <summary>Server mit Attrappen der übrigen Module, einem simulierten Drucker und kurzen Wartezeiten.</summary>
internal sealed class PrintServer : IAsyncDisposable
{
    public static readonly QueueTimes FastTimes = new()
    {
        Poll = TimeSpan.FromMilliseconds(200), LeaseRetry = TimeSpan.FromMilliseconds(20), Linger = TimeSpan.FromMilliseconds(100), Connect = TimeSpan.FromSeconds(2), Progress = TimeSpan.FromSeconds(5),
        CloseGrace = TimeSpan.FromSeconds(1), FirstRetry = TimeSpan.FromMilliseconds(150), MaxRetry = TimeSpan.FromMilliseconds(400), FirstConfirm = TimeSpan.FromMilliseconds(50), StatusAnswer = TimeSpan.FromSeconds(5), // nur eine Grenze: Wer sie reißt, wird nicht noch einmal gefragt
    };

    private readonly List<PrinterSimulator> _simulators = [];

    private PrintServer(SetzereiFixture server, PrintingStubs stubs, QueueTimes times)
    {
        Server = server;
        Stubs = stubs;
        Times = times;
    }

    public SetzereiFixture Server { get; }

    public PrintingStubs Stubs { get; }

    public QueueTimes Times { get; }

    public IPrintService Service => Server.Get<IPrintService>();

    public PrintQueueService Queues => Server.Get<PrintQueueService>();

    public IAccess System => Server.System;

    /// <summary>Erster Drucker.</summary>
    public PrinterInfo Printer { get; private set; } = null!;

    /// <summary>Sein Gerät.</summary>
    public PrinterSimulator Device => _simulators[0];

    /// <summary>Vorlage mit dem Pflichtfeld <c>Artikel</c>.</summary>
    public TemplateFile Template { get; private set; } = null!;

    public static async Task<PrintServer> StartAsync(DatabaseKind kind = DatabaseKind.Sqlite, QueueTimes? times = null, Action<IServiceCollection>? services = null)
    {
        var stubs = new PrintingStubs();
        times ??= FastTimes;
        var server = await SetzereiFixture.StartAsync(kind, null, Register(stubs, times, services));
        var result = new PrintServer(server, stubs, times);
        (result.Printer, _) = result.AddPrinter("Versand 1");
        result.Template = stubs.Library.Add("Test/Artikel", StubTemplates.Simple());
        return result;
    }

    public static Action<IServiceCollection> Register(PrintingStubs stubs, QueueTimes times, Action<IServiceCollection>? services = null) => s =>
    {
        stubs.AddTo(s);
        s.AddSingleton(times);
        s.AddSingleton(new PrintingOptions { AllowFiles = true });
        services?.Invoke(s);
    };

    /// <summary>Richtet einen Drucker mit eigenem Simulator ein.</summary>
    public (PrinterInfo Printer, PrinterSimulator Device) AddPrinter(string name, int dpi = 203)
    {
        var device = PrinterSimulator.Start(name);
        _simulators.Add(device);
        return (Stubs.Printers.Add(name, device.Address, dpi: dpi), device);
    }

    /// <summary>Druckwunsch für <see cref="Template"/>.</summary>
    public PrintRequest Request(string article = "4711", int quantity = 1, string? printer = null) => new()
    {
        Template = Template.File.Id, Printer = printer ?? Printer.Id, Quantity = quantity, Values = new Dictionary<string, string> { ["Artikel"] = article }, Source = PrintSource.Web,
    };

    /// <summary>Druckt als Server.</summary>
    public Task<PrintJobInfo> PrintAsync(string article = "4711", int quantity = 1, string? printer = null) => Service.SubmitAsync(System, Request(article, quantity, printer));

    /// <summary>Wartet, bis ein Auftrag einen der Zustände hat.</summary>
    public async Task<PrintJobInfo> UntilAsync(string jobId, params PrintJobState[] states)
    {
        PrintJobInfo job = null!;
        for (var i = 0; i < 600; i++)
        {
            job = await Service.GetAsync(System, jobId);
            if (states.Contains(job.State)) return job;
            await Task.Delay(25);
        }
        throw new Xunit.Sdk.XunitException($"Auftrag bleibt bei {job.State} ({job.Error?.Key}), erwartet {string.Join("/", states)}");
    }

    /// <summary>Fertige Druckdaten eines Auftrags.</summary>
    public async Task<byte[]> DataAsync(string jobId)
    {
        var sha = await Server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT data_sha256 FROM print_jobs WHERE id = @jobId", new { jobId }));
        return await Server.Get<IContentStore>().GetAsync(sha!) ?? throw new InvalidOperationException("Druckdaten fehlen");
    }

    /// <summary>Vorgänge im Verlauf eines Auftrags.</summary>
    public async Task<IReadOnlyList<string>> HistoryAsync(string jobId) => [.. (await Queues.GetAsync(System, jobId)).Events.Select(e => e.Action)];

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        foreach (var simulator in _simulators) await simulator.DisposeAsync();
    }
}
