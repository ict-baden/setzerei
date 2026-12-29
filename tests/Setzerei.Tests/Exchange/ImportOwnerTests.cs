// SPDX-License-Identifier: MIT
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Exchange;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Tests.Library;

namespace Setzerei.Tests.Exchange;

/// <summary>Eine Übernahme sieht und ändert nur, wer sie begonnen hat.</summary>
public sealed class ImportOwnerTests
{
    [DbTheory]
    public async Task Nobody_else_reads_or_touches_an_import(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var (secret, other) = (await server.FolderAsync("Geheim"), await server.FolderAsync("Anderes"));
        var (anna, a) = await server.AccountAsync([], [Permissions.LibraryImport], (secret, Samples.Editor));
        var (berta, b) = await server.AccountAsync([], [Permissions.LibraryImport], (other, Samples.Editor));
        var imports = server.Get<ImportService>();
        using var heard = server.Get<EventHub>().Subscribe(new HashSet<string> { ExchangeTopics.Imports });
        var import = await imports.CreateAsync(a, new ImportCreate { Name = "Vertraulich", Options = new StockOptions { TargetFolderId = secret } });
        await imports.UploadAsync(a, import.Id, "Preise.txt", new MemoryStream([65]));
        await imports.CheckAsync(a, import.Id);
        import = await ReadyAsync(imports, a, import.Id);

        var entry = Assert.Single((await imports.EntriesAsync(a, import.Id, new ListQuery())).Items);
        Assert.Empty((await imports.ListAsync(b, new ListQuery())).Items);
        await imports.GetAsync(b, import.Id).Throws(CommonErrors.NotFound);
        await imports.EntriesAsync(b, import.Id, new ListQuery()).Throws(CommonErrors.NotFound);
        await imports.ExportAsync(b, import.Id, new ListQuery(), _ => Task.CompletedTask).Throws(CommonErrors.NotFound);
        await imports.UploadAsync(b, import.Id, "Untergeschoben.txt", new MemoryStream([66])).Throws(CommonErrors.NotFound);
        await imports.CheckAsync(b, import.Id).Throws(CommonErrors.NotFound);
        await imports.UpdateAsync(b, import.Id, new ImportChange { Options = new StockOptions { TargetFolderId = other } }, import.Version).Throws(CommonErrors.NotFound);
        await imports.SelectAsync(b, import.Id, [entry.Id], false).Throws(CommonErrors.NotFound);
        await imports.StartAsync(b, import.Id, import.Version).Throws(CommonErrors.NotFound);
        await imports.CancelAsync(b, import.Id).Throws(CommonErrors.NotFound);
        await imports.DeleteAsync(b, import.Id).Throws(CommonErrors.NotFound);
        Assert.Equal(CommonErrors.NotFound.Code, Assert.Single((await imports.BulkAsync(b, "delete", [import.Id])).Results).Error!.Code);
        await imports.GetAsync(server.System, import.Id).Throws(CommonErrors.NotFound); // auch wer sonst alles darf

        // Dasselbe über die Schnittstelle.
        var client = await server.SignInAsync(berta);
        Assert.Empty((await client.GetAsync("/imports").Ok())["items"]!.AsArray());
        await client.GetAsync($"/imports/{import.Id}").Fails(CommonErrors.NotFound);
        await client.GetAsync($"/imports/{import.Id}/items").Fails(CommonErrors.NotFound);
        await client.GetAsync($"/imports/{import.Id}/items/export?format=csv").Fails(CommonErrors.NotFound);
        Assert.Single((await (await server.SignInAsync(anna)).GetAsync("/imports").Ok())["items"]!.AsArray());

        await imports.StartAsync(a, import.Id, import.Version);
        for (var i = 0; (import = await imports.GetAsync(a, import.Id)).State == ImportState.Running && i < 600; i++) await Task.Delay(50);
        Assert.Equal((ImportState.Done, 1), (import.State, import.Done));
        Assert.Equal(secret, (await server.Files().FindAsync(server.System, "Geheim/Preise.txt")).FolderId);

        // Auch die Meldungen gehen nur an die eine Person.
        var messages = new List<EventMessage>();
        while (heard.TryRead(out var message)) messages.Add(message);
        Assert.NotEmpty(messages);
        Assert.All(messages, m => Assert.Equal((true, false), (m.Scope!.Allows(a), m.Scope.Allows(b))));
    }

    [DbTheory]
    public async Task A_new_name_does_not_lock_the_owner_out(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var (_, a) = await server.AccountAsync(Samples.Editor, [Permissions.LibraryImport]);
        var import = await server.Get<ImportService>().CreateAsync(a, new ImportCreate { Name = "Meine" });
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE security_users SET display_name = 'Anders' WHERE id = @Id", new { a.Actor.Id }));
        await server.RestartAsync();
        var again = (await server.Get<IAccessFactory>().ForUserAsync(a.Actor.Id!))!;
        Assert.Equal("Anders", again.Actor.DisplayName);
        Assert.Equal("Meine", (await server.Get<ImportService>().GetAsync(again, import.Id)).Name);
    }

    private static async Task<ImportItem> ReadyAsync(ImportService imports, IAccess access, string id)
    {
        for (var i = 0; ; i++)
        {
            var import = await imports.GetAsync(access, id);
            if (import.State == ImportState.Ready) return import;
            if (i > 600) Assert.Fail($"Übernahme ist {import.State}.");
            await Task.Delay(50);
        }
    }
}
