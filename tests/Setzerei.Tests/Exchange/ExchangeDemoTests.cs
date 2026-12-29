// SPDX-License-Identifier: MIT
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Exchange;

namespace Setzerei.Tests.Exchange;

/// <summary>Beispieldaten der Demo.</summary>
public sealed class ExchangeDemoTests
{
    [DbTheory]
    public async Task The_demo_shows_a_sync_that_needs_a_decision_and_an_open_import(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartEmptyAsync(kind);
        await using var simulators = new DemoPrinters();
        var context = new DemoContext(server.Services, simulators);
        foreach (var seeder in new IDemoSeeder[] { new SecurityDemo(), new LibraryDemo(), new PrintersDemo(), new VariablesDemo(), new WebAppsDemo(), new ExchangeDemo() }) await seeder.SeedAsync(context, CancellationToken.None);

        var source = Assert.Single((await server.Get<SourceService>().ListAsync(server.System, new ListQuery())).Items);
        Assert.Equal((4, 1, 1, 3), (source.Files, source.Gone, source.Withdrawn, source.Unmapped));
        Assert.Single((await server.Get<PartnerService>().ListAsync(server.System, new ListQuery())).Items);
        var runs = server.Get<SyncService>();
        var all = (await runs.ListAsync(server.System, new ListQuery())).Items;
        Assert.Equal([SyncRunState.Ready, SyncRunState.Done], all.Select(r => r.State));
        Assert.Equal([SyncConflict.NameTaken, SyncConflict.Unmapped, SyncConflict.Withdrawn], (await runs.EntriesAsync(server.System, all[0].Id, new ListQuery())).Items.Select(e => e.Conflict).OfType<SyncConflict>().Order());

        var imports = (await server.Get<ImportService>().ListAsync(await context.AsAsync(DemoAccounts.Administrator, CancellationToken.None), new ListQuery())).Items;
        var open = imports.Single(i => i.State == ImportState.Ready).Summary!;
        Assert.Equal((2, 2, 2, 1, 1), (open.Templates, open.Printers, open.Errors, open.Variables, open.MissingFiles));
        Assert.Equal(2, imports.Single(i => i.State == ImportState.Done).Done);
    }
}
