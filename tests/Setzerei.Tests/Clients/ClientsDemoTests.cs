// SPDX-License-Identifier: MIT
using Setzerei.Core;
using Setzerei.Core.Clients;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using Setzerei.Tests.Library;

namespace Setzerei.Tests.Clients;

/// <summary>Beispieldaten der Demo.</summary>
public sealed class ClientsDemoTests
{
    [DbTheory]
    public async Task The_demo_shows_devices_saves_and_news(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartEmptyAsync(kind);
        await using var simulators = new DemoPrinters();
        var context = new DemoContext(server.Services, simulators);
        foreach (var seeder in new IDemoSeeder[] { new SecurityDemo(), new LibraryDemo(), new ApprovalDemo(), new ClientsDemo() }) await seeder.SeedAsync(context, CancellationToken.None);

        var greta = await context.AsAsync(DemoAccounts.Designer, default);
        Assert.Equal(["Notebook Gestaltung", "Rechner im Musterraum"], (await server.Get<DeviceKeyService>().OfUserAsync(greta, greta.Actor.UserId!)).Select(d => d.Name).Order());
        var file = await server.Files().FindAsync(server.System, "Versand/International/Ausfuhretikett.plakette");
        var newest = (await server.Files().RevisionsAsync(server.System, file.Id))[0];
        Assert.Equal((RevisionOrigin.Saved, 2), (newest.Origin, newest.Saves));
        var refusal = Assert.Single((await server.Get<ClientService>().StatusAsync(greta)).Refusals);
        Assert.Contains("Paketliste.plakette", refusal.Path, StringComparison.Ordinal);
        Assert.NotEqual(0, (await server.Get<WatchService>().NewsAsync(greta)).Unseen);
    }
}
