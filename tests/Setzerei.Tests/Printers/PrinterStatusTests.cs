// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Printers;

/// <summary>Zustand der Geräte, nur gegen Simulatoren auf dem eigenen Rechner.</summary>
public sealed class PrinterStatusTests
{
    [DbTheory]
    public async Task Checking_a_printer_finds_its_state_and_records_changes(DatabaseKind kind)
    {
        var log = new MemoryEventLog();
        await using var server = await PrinterTestData.StartQuietAsync(kind, s => s.AddSingleton<IEventLog>(log));
        await using var device = PrinterSimulator.Start();
        var admin = await server.SignInAsync();
        var printer = await server.AddPrinterAsync("A", device.Address);
        async Task<(string Health, string[] Reasons)> Check()
        {
            var status = (await admin.PostAsync($"/printers/{printer.Id}/check").Ok())["status"]!;
            return ((string)status["health"]!, [.. status["reasons"]!.AsArray().Select(r => ((string)r!)["printers.reason.".Length..])]);
        }

        Assert.Equal(("ready", 0), (await Check()) is var one ? (one.Health, one.Reasons.Length) : default);
        device.MaterialLow = true;
        var warning = await Check();
        Assert.Equal("warning", warning.Health);
        Assert.Equal(["paperLow"], warning.Reasons);
        (device.PaperOut, device.HeadOpen, device.MaterialLow) = (true, true, false);
        var error = await Check();
        Assert.Equal("error", error.Health);
        Assert.Contains("paperOut", error.Reasons);
        Assert.Contains("headOpen", error.Reasons);
        device.Mode = SimulatorMode.Refuse;
        Assert.Equal("offline", (await Check()).Health);
        (device.PaperOut, device.HeadOpen, device.Mode, device.AnswersStatus) = (false, false, SimulatorMode.Normal, false);
        // Erreichbar, aber stumm: nie „bereit“ behaupten.
        var silent = await Check();
        Assert.Equal("unknown", silent.Health);
        Assert.Equal(["noStatusAnswer"], silent.Reasons);
        Assert.Empty(device.Jobs); // Eine Abfrage druckt nie.

        var history = (await admin.GetAsync($"/printers/{printer.Id}/history?limit=10").Ok())["items"]!.AsArray();
        Assert.Equal(["unknown", "offline", "error", "warning", "ready"], history.Select(h => (string)h!["to"]!));
        Assert.Equal(["printer.warning", "printer.recovered", "printer.error", "printer.recovered", "printer.offline", "printer.online"], log.Entries.Select(e => e.Type));
        Assert.All(log.Entries.Where(e => e.Resolved), e => Assert.Contains(log.Entries, b => !b.Resolved && b.ConditionKey == e.ConditionKey));
    }

    [DbTheory]
    public async Task The_monitor_notices_a_failure_and_the_return_and_tells_only_those_who_may_see_it(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await using var device = PrinterSimulator.Start();
        var (nord, sued) = (await server.AddPrinterGroupAsync("Nord"), await server.AddPrinterGroupAsync("Süd"));
        var viewer = await server.SignInForGroupsAsync([], (nord, [PrinterRight.See]));
        using var events = await viewer.EventsAsync("printers");
        await using var hidden = PrinterSimulator.Start();
        var unseen = await server.AddPrinterAsync("Unsichtbar", hidden.Address, sued);
        var printer = await server.AddPrinterAsync("A", device.Address, nord);

        async Task<string> NextHealth()
        {
            while (true)
            {
                var data = await events.NextAsync("printers");
                Assert.NotEqual(unseen.Id, (string?)data["id"]);
                if ((string?)data["type"] == "status") return (string)data["health"]!;
            }
        }

        Assert.Equal("ready", await NextHealth());
        device.Mode = SimulatorMode.Refuse;
        server.Time.Advance(TimeSpan.FromSeconds(31));
        // Der erste Fehlschlag zählt noch nicht als Ausfall; nach einem zweiten Blick schon.
        await WaitAsync(server, printer.Id, s => s.Failures == 1);
        Assert.Equal("ready", (await StatusAsync(server, printer.Id)).Health);
        server.Time.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal("offline", await NextHealth());
        device.Mode = SimulatorMode.Normal;
        server.Time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal("ready", await NextHealth());
    }

    [Fact]
    public void The_distance_grows_while_a_printer_is_unreachable()
    {
        var monitoring = new PrinterMonitoringSettings { IntervalSeconds = 30, OfflineIntervalSeconds = 300 };
        Assert.Equal([30, 30, 60, 120, 240, 300, 300], new[] { 1, 2, 3, 4, 5, 6, 100 }.Select(f => (int)PrinterStatusService.Next(monitoring, PrinterHealth.Offline, f).TotalSeconds));
        Assert.Equal(15, PrinterStatusService.Next(monitoring, PrinterHealth.Error, 0).TotalSeconds);
        Assert.Equal(30, PrinterStatusService.Next(monitoring, PrinterHealth.Ready, 0).TotalSeconds);
    }

    [DbTheory]
    public async Task An_old_report_counts_as_unknown_everywhere(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        await using var device = PrinterSimulator.Start();
        var admin = await server.SignInAsync();
        var printer = await server.AddPrinterAsync("A", device.Address);
        await admin.PostAsync($"/printers/{printer.Id}/check").Ok();
        Assert.Equal(1, (int)(await admin.GetAsync("/printers/summary").Ok())["ready"]!);
        server.Time.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(1, (int)(await admin.GetAsync("/printers/summary").Ok())["unknown"]!);
        Assert.Equal(["A"], (await admin.GetAsync("/printers?filter.health=unknown").Ok()).Names());
        var status = (await admin.GetAsync($"/printers/{printer.Id}").Ok())["status"]!;
        Assert.Equal(("unknown", "printers.reason.notMonitored"), ((string)status["health"]!, (string)status["reasons"]![0]!));
        Assert.Equal(PrinterHealth.Unknown, (await server.Get<IPrinterStatusSource>().GetAsync([printer.Id]))[printer.Id].Health);
    }

    [DbTheory]
    public async Task Reports_of_the_sender_change_the_state_at_once(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        await using var device = PrinterSimulator.Start();
        var source = server.Get<IPrinterStatusSource>();
        var printer = await server.AddPrinterAsync("A", device.Address);
        await source.ReportAsync(printer.Id, PrinterHealth.Ready, null);
        Assert.Equal("ready", (await StatusAsync(server, printer.Id)).Health);
        await source.ReportAsync(printer.Id, PrinterHealth.Offline, PrinterReasons.Refused);
        var offline = (await source.GetAsync([printer.Id]))[printer.Id];
        Assert.Equal(PrinterHealth.Offline, offline.Health);
        Assert.False(offline.CanReceive);
        await source.ReportAsync(printer.Id, PrinterHealth.Error, PrinterReasons.TlsFailed);
        await source.ReportAsync(printer.Id, PrinterHealth.Ready, null); // „angenommen“ widerlegt keine Störung am Gerät
        Assert.Equal("error", (await StatusAsync(server, printer.Id)).Health);
        await source.ReportAsync("weg", PrinterHealth.Offline, null);
    }

    [DbTheory]
    public async Task A_pool_shows_the_state_of_its_members(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        await using var one = PrinterSimulator.Start();
        await using var two = PrinterSimulator.Start();
        var admin = await server.SignInAsync();
        var (a, b) = (await server.AddPrinterAsync("A", one.Address), await server.AddPrinterAsync("B", two.Address));
        var pool = (await server.Get<PrinterService>().CreateAsync(server.System, new PrinterInput { Name = "V", Connection = PrinterConnection.Group, MemberIds = new Optional<IReadOnlyList<string>>([a.Id, b.Id], true) })).Id;
        async Task<string> Health() => (string)(await admin.PostAsync($"/printers/{pool}/check").Ok())["status"]!["health"]!;

        Assert.Equal("ready", await Health());
        one.PaperOut = true;
        Assert.Equal("warning", await Health());
        two.Mode = SimulatorMode.Refuse;
        Assert.Equal("error", await Health());
        one.Mode = SimulatorMode.Refuse;
        Assert.Equal("offline", await Health());
        (one.Mode, two.Mode, one.PaperOut) = (SimulatorMode.Normal, SimulatorMode.Normal, false);
        Assert.Equal("ready", await Health());
        await admin.PostAsync($"/printers/{a.Id}/control", new { action = "hold" }).Ok();
        Assert.Equal("warning", (string)(await admin.GetAsync($"/printers/{pool}").Ok())["status"]!["health"]!);
    }

    [Fact]
    public async Task The_status_query_never_opens_a_second_connection_while_the_sender_uses_the_device()
    {
        await using var server = await PrinterTestData.StartQuietAsync();
        await using var device = PrinterSimulator.Start();
        var admin = await server.SignInAsync();
        var printer = await server.AddPrinterAsync("A", device.Address);
        var source = server.Get<IPrinterStatusSource>();
        await using (var lease = (await server.Get<ILeases>().TryShareAsync(PrinterLease.NameOf(printer.Id)))!)
        {
            await Assert.ThrowsAsync<ArgumentException>(() => source.TryConnectAsync(lease, "anderer", TimeSpan.Zero));
            using (await source.TryConnectAsync(lease, printer.Id, TimeSpan.Zero))
            {
                Assert.Null(await source.TryConnectAsync(lease, printer.Id, TimeSpan.Zero));
                await admin.PostAsync($"/printers/{printer.Id}/check").Fails(PrinterErrors.Busy);
                await admin.PostAsync("/printers/test", new { address = device.Address }).Fails(PrinterErrors.Busy);
                Assert.Equal(0, device.MostConnections);
            }
            // Zwischen zwei Aufträgen teilen sich Sender und Abfrage das Alleinrecht.
            Assert.Equal("ready", (string)(await admin.PostAsync($"/printers/{printer.Id}/check").Ok())["status"]!["health"]!);
        }
        Assert.Equal(1, device.MostConnections);
    }

    [DbTheory]
    public async Task A_shared_lease_ends_with_its_last_holder(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var leases = server.Get<ILeases>();
        var one = (await leases.TryShareAsync("test.geteilt"))!;
        var two = (await leases.TryShareAsync("test.geteilt"))!;
        Assert.Equal(one.Fence, two.Fence);
        Assert.Null(await leases.TryAcquireAsync("test.geteilt")); // allein geht es nicht, solange geteilt wird
        await one.DisposeAsync();
        await one.DisposeAsync(); // zweimal freigeben nimmt dem anderen nichts weg
        await server.Db.WriteAsync(two.AssertHeldAsync);
        Assert.False(two.Lost.IsCancellationRequested);
        await two.DisposeAsync();
        await using var alone = await leases.TryAcquireAsync("test.geteilt");
        Assert.NotNull(alone);
        if (kind != DatabaseKind.PostgreSql) return;
        await using var second = await server.StartNodeAsync();
        Assert.Null(await second.Get<ILeases>().TryShareAsync("test.geteilt"));
    }

    [DbTheory]
    public async Task Two_nodes_query_a_printer_one_after_the_other(DatabaseKind kind)
    {
        if (kind != DatabaseKind.PostgreSql) return;
        await using var server = await SetzereiFixture.StartAsync(kind);
        await using var second = await server.StartNodeAsync();
        await using var device = PrinterSimulator.Start();
        device.ReadDelay = TimeSpan.FromMilliseconds(100);
        // Der Simulator bemerkt das Ende einer Verbindung später als der Server; ohne Warten zählte er unter Last die nächste schon mit.
        async Task ClosedAsync()
        {
            for (var i = 0; i < 1000 && device.OpenConnections > 0; i++) await Task.Delay(10);
        }
        var printer = await server.AddPrinterAsync("A", device.Address);
        await WaitAsync(server, printer.Id, s => s.Health == "ready");
        await ClosedAsync();
        for (var i = 0; i < 3; i++)
        {
            var before = (await StatusAsync(server, printer.Id)).CheckedAt;
            server.Time.Advance(TimeSpan.FromSeconds(31));
            await WaitAsync(server, printer.Id, s => s.CheckedAt > before);
            await ClosedAsync();
        }
        // Hält der andere Knoten das Alleinrecht, bestellt „Jetzt prüfen“ die Abfrage dort oder meldet, dass das Gerät belegt ist.
        await using (await second.Get<ILeases>().TryShareAsync(PrinterLease.NameOf(printer.Id)))
        {
            var checking = server.Get<PrinterService>().CheckAsync(server.System, printer.Id);
            Assert.Equal(PrinterHealth.Ready, (await checking).Status.Health);
        }
        Assert.Equal(1, device.MostConnections);
    }

    [DbTheory]
    public async Task Old_changes_are_removed_and_a_restore_forgets_states(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        await using var device = PrinterSimulator.Start();
        var printer = await server.AddPrinterAsync("A", device.Address);
        var service = server.Get<PrinterService>();
        await service.CheckAsync(server.System, printer.Id);
        server.Time.Advance(TimeSpan.FromDays(91));
        device.PaperOut = true;
        await service.CheckAsync(server.System, printer.Id);
        await server.Services.GetServices<IScheduledTask>().OfType<PrinterHistoryCleanup>().Single().RunAsync(default);
        Assert.Equal(PrinterHealth.Error, Assert.Single((await service.HistoryAsync(server.System, printer.Id, new ListQuery())).Items).To);
        await server.Db.WriteAsync(tx => server.Services.GetServices<IRestoreCleanup>().OfType<PrinterRestoreCleanup>().Single().RunAsync(tx, default));
        Assert.Null((await service.GetAsync(server.System, printer.Id)).Status.CheckedAt);
    }

    private static async Task<StatusRow> StatusAsync(SetzereiFixture server, string id) =>
        (await server.Db.ReadAsync(r => r.FirstAsync<StatusRow>("SELECT * FROM printer_status WHERE printer_id = @id", new { id })))!;

    private static async Task WaitAsync(SetzereiFixture server, string id, Func<StatusRow, bool> condition)
    {
        var until = Environment.TickCount64 + 20_000;
        while (!condition(await StatusAsync(server, id)))
        {
            Assert.True(Environment.TickCount64 < until, "Zustand nicht rechtzeitig erreicht.");
            await Task.Delay(50);
        }
    }

    private sealed class MemoryEventLog : IEventLog
    {
        private readonly List<OperationalEvent> _entries = [];

        public IReadOnlyList<OperationalEvent> Entries
        {
            get
            {
                lock (_entries) return [.. _entries.Where(e => e.Source == "printers")];
            }
        }

        public Task<string> AppendAsync(DbTx tx, OperationalEvent entry)
        {
            lock (_entries) _entries.Add(entry);
            return Task.FromResult("e");
        }

        public Task<string> WriteAsync(OperationalEvent entry, CancellationToken ct = default) => AppendAsync(null!, entry);
    }
}
