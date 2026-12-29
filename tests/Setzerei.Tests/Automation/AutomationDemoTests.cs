// SPDX-License-Identifier: MIT
using Setzerei.Core;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;

namespace Setzerei.Tests.Automation;

/// <summary>Beispieldaten der Demo.</summary>
public sealed class AutomationDemoTests
{
    [DbTheory]
    public async Task The_demo_shows_automations_in_every_state(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartEmptyAsync(kind);
        await using var simulators = new DemoPrinters();
        var context = new DemoContext(server.Services, simulators);
        foreach (var seeder in new IDemoSeeder[] { new SecurityDemo(), new LibraryDemo(), new PrintersDemo(), new VariablesDemo(), new AutomationDemo() }) await seeder.SeedAsync(context, CancellationToken.None);

        var service = server.Get<AutomationService>();
        var runs = server.Get<RunService>();
        var all = (await service.ListAsync(server.System, new ListQuery())).Items;
        Assert.Equal(5, all.Count);
        Assert.Equal([AutomationState.Draft, AutomationState.Stopped, AutomationState.Running], all.Select(a => a.State).Distinct().Order());
        foreach (var automation in all.Where(a => a.State != AutomationState.Draft)) Assert.Empty((await service.GetAsync(server.System, automation.Id)).Problems);

        // Die wartenden Eingaben druckt der Server von selbst; eine Datei ist fehlerhaft.
        var line = all.Single(a => a.Name == AutomationDemo.LineName);
        await AutomationServer.UntilAsync(async () => (await runs.ListAsync(server.System, new ListQuery().With("automation", line.Id))).Items.Select(r => r.State).Order().SequenceEqual([RunState.Done, RunState.Failed]), "zwei Dateien");
    }
}
