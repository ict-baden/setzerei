// SPDX-License-Identifier: MIT
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Printers;

namespace Setzerei.Tests.Printers;

/// <summary>Beispieldaten der Demo: Drucker in jedem Zustand, nur auf dem eigenen Rechner.</summary>
public sealed class PrintersDemoTests
{
    [DbTheory]
    public async Task The_demo_shows_every_state_on_simulators_only(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartEmptyAsync(kind); // wie die Demo: ohne eingerichtetes Konto
        await server.SetMonitoringAsync(m => m with { Enabled = false });
        await using var simulators = new DemoPrinters();
        var context = new DemoContext(server.Services, simulators);
        await new SecurityDemo().SeedAsync(context, CancellationToken.None);
        await new PrintersDemo().SeedAsync(context, CancellationToken.None);

        var service = server.Get<PrinterService>();
        var printers = await service.ExportAsync(server.System, new ListQuery(), null, 100);
        Assert.Equal(3, (await server.Get<PrinterGroupService>().ListAsync(server.System)).Count);
        Assert.InRange(printers.Count, 11, 14);
        Assert.All(printers.Where(p => p.Connection != PrinterConnection.Group), p => Assert.StartsWith("127.0.0.1:", p.Address, StringComparison.Ordinal));
        foreach (var printer in printers.Where(p => p.Enabled && p.Connection != PrinterConnection.Group)) await service.CheckAsync(server.System, printer.Id);

        var counts = await service.SummaryAsync(server.System);
        Assert.All([counts.Ready, counts.Warning, counts.Error, counts.Offline, counts.Unknown, counts.Disabled, counts.Held], n => Assert.True(n > 0));
        Assert.All(simulators.All, s => Assert.Empty(s.Jobs)); // nur abgefragt, nichts gedruckt

        // Die Suche findet genau die Geräte, die noch fehlen.
        var found = await server.Get<PrinterDiscoveryService>().DiscoverAsync(server.System, new DiscoveryRequest { Network = "127.0.0.1/32" }, CancellationToken.None);
        Assert.Equal(3, found.Count);
        Assert.All(found, d => Assert.False(d.Known));
    }
}
