// SPDX-License-Identifier: MIT
using Setzerei.Core;
using Setzerei.Core.Computers;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Tests.Printers;

namespace Setzerei.Tests.Computers;

/// <summary>Beispieldaten der Demo: Standorte mit Computern in jedem Zustand, gedruckt wird nur auf Simulatoren.</summary>
public sealed class ComputersDemoTests
{
    [DbTheory]
    public async Task The_demo_prints_through_its_computers(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartEmptyAsync(kind, services: AgentBench.Services()); // wie die Demo: ohne eingerichtetes Konto
        await server.SetMonitoringAsync(m => m with { Enabled = false });
        await using var simulators = new DemoPrinters();
        await new ComputersDemo().SeedAsync(new DemoContext(server.Services, simulators), CancellationToken.None);

        var computers = server.Get<ComputerService>();
        await AgentBench.UntilAsync(async () => (await computers.SummaryAsync(server.System)).Connected == 2, "verbunden");
        var counts = await computers.SummaryAsync(server.System);
        Assert.Equal((4, 1, 1), (counts.Total, counts.Disconnected, counts.Pending));
        Assert.Equal(3, (await server.Get<SiteService>().ListAsync(server.System)).Count);
        Assert.Contains(await computers.DriversAsync(server.System), d => d.Versions.Count > 1);

        var printers = (await server.Get<PrinterService>().ExportAsync(server.System, new ListQuery(), null, 100)).ToDictionary(p => p.Name);
        Assert.Equal(4, printers.Count);
        Assert.All(printers.Values, p => Assert.True(p.ViaComputer));
        foreach (var name in new[] { "Packtisch 2", "Rampe Nordhafen", "Versand Talstadt" })
        {
            var job = await server.Get<IPrintService>().SubmitRawAsync(server.System, new RawPrintRequest { Printer = printers[name].Id, Data = "^XA^FDDemo^FS^XZ"u8.ToArray(), JobName = "Probe", Source = PrintSource.Api });
            await AgentBench.UntilAsync(async () => (await server.Get<IPrintService>().GetAsync(server.System, job.Id)).State is PrintJobState.Printed or PrintJobState.Sent, name);
        }
        Assert.Equal(3, simulators.All.Sum(s => s.Jobs.Count));
    }
}
