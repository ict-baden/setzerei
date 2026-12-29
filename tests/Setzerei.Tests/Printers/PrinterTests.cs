// SPDX-License-Identifier: MIT
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Printers;

/// <summary>Hilfen für Tests mit Druckern.</summary>
internal static class PrinterTestData
{
    /// <summary>Server ohne Abfrage im Takt: Kein Test spricht dann ungewollt eine Adresse an.</summary>
    public static async Task<SetzereiFixture> StartQuietAsync(DatabaseKind kind = DatabaseKind.Sqlite, Action<IServiceCollection>? services = null)
    {
        var server = await SetzereiFixture.StartAsync(kind, services: services);
        await server.SetMonitoringAsync(m => m with { Enabled = false });
        return server;
    }

    /// <summary>Ändert die Einstellungen der Abfrage.</summary>
    public static Task SetMonitoringAsync(this SetzereiFixture server, Func<PrinterMonitoringSettings, PrinterMonitoringSettings> change) =>
        server.Db.WriteAsync(tx => server.Get<ISettings>().UpdateAsync(tx, server.System.Actor, change));

    /// <summary>Drucker, den es nicht gibt: Port 9 auf dem eigenen Rechner.</summary>
    public static Task<PrinterDetail> AddPrinterAsync(this SetzereiFixture server, string name, string? address = null, string? groupId = null, PrinterInput? more = null) =>
        server.Get<PrinterService>().CreateAsync(server.System, (more ?? new PrinterInput()) with { Name = name, Address = address ?? $"127.0.0.1:{Interlocked.Increment(ref _port)}", GroupId = groupId });

    public static async Task<string> AddPrinterGroupAsync(this SetzereiFixture server, string name, string? parentId = null) =>
        (await server.Get<PrinterGroupService>().CreateAsync(server.System, new PrinterGroupInput { Name = name, ParentId = parentId })).Id;

    /// <summary>Angemeldeter Browser mit Rechten an einzelnen Druckergruppen.</summary>
    public static async Task<TestClient> SignInForGroupsAsync(this SetzereiFixture server, string[] permissions, params (string Id, PrinterRight[] Rights)[] groups)
    {
        var name = "g" + Guid.NewGuid().ToString("N")[..10];
        var user = await server.CreateUserAsync(name);
        await server.Get<RoleService>().CreateAsync(server.System, new RoleInput
        {
            Name = $"Rolle {name}", Permissions = new Optional<IReadOnlyList<string>>(permissions, true),
            PrinterGroupRights = new RoleTree<PrinterRight>([], [.. groups.Select(g => new RoleOverride<PrinterRight>(g.Id, null, g.Rights))]),
            Members = new Optional<IReadOnlyList<MemberRef>>([new MemberRef(PrincipalKind.User, user.Id)], true),
        });
        return await server.SignInAsync(name);
    }

    public static string[] Names(this Answer answer) => [.. answer["items"]!.AsArray().Select(i => (string)i!["name"]!)];

    // Unterhalb der Ports, die das System selbst vergibt; dort hört niemand.
    private static int _port = 20_000;
}

/// <summary>Drucker anlegen, ändern, finden, steuern.</summary>
public sealed class PrinterTests
{
    [DbTheory]
    public async Task A_printer_is_created_changed_found_and_deleted(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        var admin = await server.SignInAsync();
        var halle = await server.AddPrinterGroupAsync("Halle 1");
        var created = await admin.PostAsync("/printers", new
        {
            name = "Versand 1", address = "LocalHost", language = "zpl", deviceProfile = (string?)null, dpi = 300, groupId = halle, tags = new[] { "Palette", "palette", "Kühl" }, location = "Tor 4",
            settingsSource = "own", settings = new { darkness = 12, topShiftMm = -1.5 }, loadedMedia = new { widthMm = 100, lengthMm = 150, media = "gap", name = "Rolle A" },
        }).Ok(HttpStatusCode.Created);
        var id = (string)created["id"]!;
        Assert.Equal("LocalHost", (string)created["address"]!);
        Assert.Equal(["Kühl", "Palette"], created["tags"]!.AsArray().Select(t => (string)t!));
        Assert.Equal(12, (int)created["effectiveSettings"]!["darkness"]!);
        Assert.Equal("unknown", (string)created["status"]!["health"]!);
        Assert.Equal("Halle 1", (string)created["group"]!["name"]!);
        Assert.Equal("Rolle A", (string)created["loadedMedia"]!["name"]!);

        await admin.PostAsync("/printers", new { name = "versand 1", address = "127.0.0.1" }).Fails(CommonErrors.NameTaken);
        var taken = await admin.PostAsync("/printers", new { name = "Versand 2", address = "LOCALHOST:9100" }).Fails(PrinterErrors.AddressTaken);
        Assert.Contains("Versand 1", taken.Text);

        var changed = await admin.PatchAsync($"/printers/{id}", new { name = "Versand A", description = "Neu", version = 1 }).Ok();
        Assert.Equal(2, (int)changed["version"]!);
        Assert.Equal(300, (int)changed["dpi"]!); // Nicht genannte Felder bleiben.
        await admin.PatchAsync($"/printers/{id}", new { name = "Zu spät", version = 1 }).Fails(CommonErrors.Changed);
        await admin.PatchAsync($"/printers/{id}", new { name = "Ohne" }).Fails(CommonErrors.VersionRequired);
        var same = await admin.PatchAsync($"/printers/{id}", new { name = "Versand A", version = 2 }).Ok();
        Assert.Equal(2, (int)same["version"]!);

        Assert.Equal(["Versand A"], (await admin.GetAsync("/printers?q=tor").Ok()).Names());
        Assert.Equal(["Versand A"], (await admin.GetAsync("/printers?filter.tag=PALETTE").Ok()).Names());
        Assert.Empty((await admin.GetAsync("/printers?filter.tag=Palett").Ok()).Names());
        Assert.Equal(["Versand A"], (await admin.GetAsync($"/printers?group={halle}&filter.health=unknown&filter.connection=network&sort=attention").Ok()).Names());
        Assert.Empty((await admin.GetAsync("/printers?group=none").Ok()).Names());
        await admin.GetAsync("/printers?unsinn=1").Fails(CommonErrors.BadRequest);
        Assert.Equal(["Kühl", "Palette"], (await admin.GetAsync("/printers/tags").Ok())["items"]!.AsArray().Select(t => (string)t!["tag"]!));

        await admin.DeleteAsync($"/printers/{id}?version=2").Ok(HttpStatusCode.NoContent);
        await admin.GetAsync($"/printers/{id}").Fails(CommonErrors.NotFound);
        var audit = await admin.GetAsync("/audit?filter.area=printers&sort=number").Ok();
        Assert.Equal(["settings.updated", "printerGroup.created", "printer.created", "printer.updated", "printer.deleted"], audit["items"]!.AsArray().Select(e => (string)e!["action"]!));
    }

    [Fact]
    public async Task Wrong_entries_are_reported_at_their_field()
    {
        await using var server = await PrinterTestData.StartQuietAsync();
        var admin = await server.SignInAsync();
        async Task<IReadOnlyList<string>> Errors(string field, object body) => (await admin.PostAsync("/printers", body).Fails(CommonErrors.Invalid)).FieldErrors(field);

        Assert.Equal(["common.required"], await Errors("name", new { address = "127.0.0.1" }));
        Assert.Equal(["common.required"], await Errors("address", new { name = "A" }));
        Assert.Equal(["printers.addressInvalid"], await Errors("address", new { name = "A", address = "127.0.0.1:99999" }));
        Assert.Equal(["printers.addressLprInvalid"], await Errors("address", new { name = "A", connection = "lpr", address = "127.0.0.1" }));
        Assert.Equal(["printers.addressFileInvalid"], await Errors("address", new { name = "A", connection = "file", address = "../geheim.txt" }));
        Assert.Equal(["printers.certificateRequired"], await Errors("certificateSha256", new { name = "A", connection = "tls", address = "127.0.0.1" }));
        Assert.Equal(["printers.certificateInvalid"], await Errors("certificateSha256", new { name = "A", connection = "tls", address = "127.0.0.1", certificateSha256 = "abc" }));
        Assert.Equal(["printers.rasterOnlySystem"], await Errors("language", new { name = "A", address = "127.0.0.1", language = "raster" }));
        Assert.Equal(["printers.deviceProfileMismatch"], await Errors("deviceProfile", new { name = "A", address = "127.0.0.1", deviceProfile = "gibt-es-nicht" }));
        Assert.Equal(["common.outOfRange"], await Errors("settings.darkness", new { name = "A", address = "127.0.0.1", settings = new { darkness = 99 } }));
        Assert.Equal(["common.required"], await Errors("printProfileId", new { name = "A", address = "127.0.0.1", settingsSource = "profile" }));
        Assert.Equal(["common.unknownReference"], await Errors("groupId", new { name = "A", address = "127.0.0.1", groupId = "weg" }));
        Assert.Equal(["printers.tagInvalid"], await Errors("tags", new { name = "A", address = "127.0.0.1", tags = new[] { "a,b" } }));
        Assert.Equal(["printers.membersRequired"], await Errors("memberIds", new { name = "A", connection = "group" }));
        // Datei-Drucker sind für Tests: im Produktivbetrieb verschwänden Aufträge unbemerkt.
        Assert.Equal(["printers.fileOnlyForTests"], await Errors("connection", new { name = "A", connection = "file", address = "a.txt" }));
    }

    [DbTheory]
    public async Task Rights_follow_the_printer_group(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        var (nord, sued) = (await server.AddPrinterGroupAsync("Nord"), await server.AddPrinterGroupAsync("Süd"));
        var linie = await server.AddPrinterGroupAsync("Linie 1", nord);
        var (a, b, c) = (await server.AddPrinterAsync("A", groupId: linie), await server.AddPrinterAsync("B", groupId: sued), await server.AddPrinterAsync("C"));

        var viewer = await server.SignInForGroupsAsync([], (nord, [PrinterRight.See]));
        Assert.Equal(["A"], (await viewer.GetAsync("/printers").Ok()).Names());
        Assert.Equal(1, (int)(await viewer.GetAsync("/printers/summary").Ok())["total"]!);
        Assert.Equal(["Nord", "Linie 1"], (await viewer.GetAsync("/printer-groups").Ok()).Names());
        await viewer.GetAsync($"/printers/{b.Id}").Fails(CommonErrors.NotFound);
        await viewer.GetAsync($"/printers/{c.Id}/history").Fails(CommonErrors.NotFound);
        await viewer.PostAsync($"/printers/{a.Id}/control", new { action = "hold" }).Fails(CommonErrors.Forbidden);
        await viewer.PatchAsync($"/printers/{a.Id}", new { description = "x", version = 1 }).Fails(CommonErrors.Forbidden);

        var foreman = await server.SignInForGroupsAsync([], (nord, [PrinterRight.Control]));
        Assert.True((bool)(await foreman.PostAsync($"/printers/{a.Id}/control", new { action = "hold", reason = "Wartung" }).Ok())["held"]!);
        await foreman.PatchAsync($"/printers/{a.Id}", new { description = "x", version = 2 }).Fails(CommonErrors.Forbidden);

        // Verwalten der Gruppe: Einstellungen ja, Verbindung und Umzug nein.
        var manager = await server.SignInForGroupsAsync([], (nord, [PrinterRight.Manage]));
        await manager.PatchAsync($"/printers/{a.Id}", new { description = "Neben dem Tor", version = 2 }).Ok();
        await manager.PatchAsync($"/printers/{a.Id}", new { address = "127.0.0.1:19011", version = 3 }).Fails(CommonErrors.Forbidden);
        await manager.PatchAsync($"/printers/{a.Id}", new { groupId = nord, version = 3 }).Fails(CommonErrors.Forbidden);
        await manager.PostAsync("/printers", new { name = "X", address = "127.0.0.1:19012", groupId = nord }).Fails(CommonErrors.Forbidden);

        var technician = await server.SignInForGroupsAsync([Permissions.PrintersManage, Permissions.PrintersManageGroups], (nord, [PrinterRight.Manage]), (sued, [PrinterRight.See]));
        Assert.Equal(["printers.groupRequired"], (await technician.PostAsync("/printers", new { name = "X", address = "127.0.0.1:19012" }).Fails(CommonErrors.Invalid)).FieldErrors("groupId"));
        Assert.Equal(["printers.groupForbidden"], (await technician.PostAsync("/printers", new { name = "X", address = "127.0.0.1:19012", groupId = sued }).Fails(CommonErrors.Invalid)).FieldErrors("groupId"));
        await technician.PostAsync("/printers", new { name = "X", address = "127.0.0.1:19012", groupId = nord }).Ok(HttpStatusCode.Created);
        // Der Name eines unsichtbaren Druckers bleibt geheim.
        var hidden = await technician.PostAsync("/printers", new { name = "Y", address = c.Address, groupId = nord }).Fails(PrinterErrors.AddressTaken);
        Assert.False((bool)hidden["error"]!["args"]!["known"]!);
        await technician.PatchAsync($"/printers/{a.Id}", new { groupId = nord, version = 3 }).Ok();
        await technician.DeleteAsync($"/printers/{b.Id}?version=1").Fails(CommonErrors.Forbidden);
    }

    /// <summary>Umleitungen und Verbünde reichen über Druckergruppen hinweg; wer die andere Gruppe nicht sieht, erfährt nur, dass es sie gibt.</summary>
    [DbTheory]
    public async Task Linked_printers_of_other_groups_stay_unnamed(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        var (nord, sued) = (await server.AddPrinterGroupAsync("Nord"), await server.AddPrinterGroupAsync("Süd"));
        var (a, b) = (await server.AddPrinterAsync("A", groupId: nord), await server.AddPrinterAsync("Geheim 1", groupId: sued));
        var (c, d) = (await server.AddPrinterAsync("C", groupId: nord), await server.AddPrinterAsync("Geheim 2", groupId: sued));
        var service = server.Get<PrinterService>();
        await service.ControlAsync(server.System, a.Id, new PrinterControl { Action = PrinterControlAction.Redirect, TargetId = b.Id });
        await service.ControlAsync(server.System, d.Id, new PrinterControl { Action = PrinterControlAction.Redirect, TargetId = c.Id });
        async Task<string> Pool(string name, string group, params string[] members) => (await service.CreateAsync(server.System, new PrinterInput
        {
            Name = name, Connection = PrinterConnection.Group, GroupId = group, MemberIds = new Optional<IReadOnlyList<string>>(members, true),
        })).Id;
        var pool = await Pool("Verbund", nord, d.Id, a.Id, b.Id, c.Id);
        await Pool("Geheimer Verbund", sued, c.Id, b.Id);

        var user = await server.SignInForGroupsAsync([Permissions.PrintersManage, Permissions.PrintSubmit], (nord, [PrinterRight.See, PrinterRight.Print, PrinterRight.Control, PrinterRight.Manage]));
        foreach (var path in new[] { $"/printers/{a.Id}", $"/printers/{c.Id}", $"/printers/{pool}", "/printers", "/print/queues", "/print/printers" })
        {
            var text = (await user.GetAsync(path).Ok()).Text;
            Assert.DoesNotContain("Geheim", text);
            Assert.DoesNotContain(b.Id, text);
            Assert.DoesNotContain(d.Id, text);
        }
        Assert.True((bool)(await user.GetAsync($"/printers/{a.Id}"))["redirected"]!);
        Assert.All(new[] { "/print/queues", "/print/printers" }, path => Assert.Contains("\"redirected\":true", user.GetAsync(path).Result.Text));
        var target = await user.GetAsync($"/printers/{c.Id}").Ok();
        Assert.Equal((1, 1), ((int)target["hidden"]!["redirectedFrom"]!, (int)target["hidden"]!["memberOf"]!));
        Assert.Equal("Verbund", (string)Assert.Single(target["memberOf"]!.AsArray())!["name"]!);
        var seen = await user.GetAsync($"/printers/{pool}").Ok();
        Assert.Equal(["A", "C"], seen["members"]!.AsArray().Select(m => (string)m!["name"]!));
        Assert.Equal(2, (int)seen["hidden"]!["members"]!);

        // Auch Meldungen nennen nur, was sichtbar ist.
        foreach (var refused in new[] { await user.PatchAsync($"/printers/{c.Id}", new { enabled = false, version = 1 }).Fails(PrinterErrors.InUse), await user.PatchAsync($"/printers/{c.Id}", new { dpi = 300, version = 1 }).Fails(PrinterErrors.Incompatible),
            await user.DeleteAsync($"/printers/{c.Id}?version=1").Fails(PrinterErrors.InUse) }) Assert.DoesNotContain("Geheim", refused.Text);

        // Wer die sichtbaren Mitglieder umordnet, entfernt damit nicht unbemerkt die unsichtbaren.
        await user.PatchAsync($"/printers/{pool}", new { memberIds = new[] { c.Id, a.Id }, version = 1 }).Ok();
        var admin = await server.SignInAsync();
        var all = await admin.GetAsync($"/printers/{pool}").Ok();
        Assert.Equal(["Geheim 2", "C", "Geheim 1", "A"], all["members"]!.AsArray().Select(m => (string)m!["name"]!));
        Assert.Equal(0, (int)all["hidden"]!["members"]!);
        Assert.Equal("Geheim 1", (string)(await admin.GetAsync($"/printers/{a.Id}").Ok())["redirectTo"]!["name"]!);
    }

    [DbTheory]
    public async Task Redirection_leads_exactly_one_step_to_a_matching_printer(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        var admin = await server.SignInAsync();
        var (a, b, c) = (await server.AddPrinterAsync("A"), await server.AddPrinterAsync("B"), await server.AddPrinterAsync("C"));
        var other = await server.AddPrinterAsync("D", more: new PrinterInput { Dpi = 300 });
        async Task<string> Refused(string from, string to) => Assert.Single((await admin.PostAsync($"/printers/{from}/control", new { action = "redirect", targetId = to }).Fails(CommonErrors.Invalid)).FieldErrors("targetId"));

        Assert.Equal("printers.redirectSelf", await Refused(a.Id, a.Id));
        Assert.Equal("printers.redirectDiffers", await Refused(a.Id, other.Id));
        Assert.Equal("common.unknownReference", await Refused(a.Id, "weg"));
        var redirected = await admin.PostAsync($"/printers/{a.Id}/control", new { action = "redirect", targetId = b.Id, reason = "Defekt" }).Ok();
        Assert.Equal("B", (string)redirected["redirectTo"]!["name"]!);
        Assert.Equal("Defekt", (string)redirected["controlReason"]!);
        Assert.Equal("Anna Admin", (string)redirected["controlledBy"]!["name"]!);
        Assert.Equal("printers.redirectChain", await Refused(b.Id, c.Id));
        Assert.Equal("printers.redirectChain", await Refused(c.Id, a.Id));
        Assert.Equal("A", (string)(await admin.GetAsync($"/printers/{b.Id}").Ok())["redirectedFrom"]![0]!["name"]!);

        await admin.PatchAsync($"/printers/{b.Id}", new { enabled = false, version = 1 }).Fails(PrinterErrors.InUse);
        await admin.PatchAsync($"/printers/{b.Id}", new { dpi = 300, version = 1 }).Fails(PrinterErrors.Incompatible);
        await admin.DeleteAsync($"/printers/{b.Id}?version=1").Fails(PrinterErrors.InUse);
        Assert.Null((await admin.PostAsync($"/printers/{a.Id}/control", new { action = "endRedirect" }).Ok())["controlReason"]);
        await admin.DeleteAsync($"/printers/{b.Id}?version=1").Ok();
    }

    [DbTheory]
    public async Task Opposite_redirections_at_the_same_time_never_form_a_circle(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        var admin = await server.SignInAsync();
        var ids = new List<string>();
        for (var i = 0; i < 4; i++) ids.Add((await server.AddPrinterAsync($"P{i}")).Id);
        var answers = await Task.WhenAll(ids.Select((id, i) => Task.Run(() => admin.PostAsync($"/printers/{id}/control", new { action = "redirect", targetId = ids[(i + 1) % ids.Count] }))));
        Assert.All(answers, a => Assert.True(a.Status is HttpStatusCode.OK || a.Code == CommonErrors.Invalid.Code, a.Text));
        var targets = (await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT redirect_to_id FROM printers WHERE redirect_to_id IS NOT NULL"))).ToList();
        Assert.NotEmpty(targets);
        Assert.Equal(0, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM printers a JOIN printers b ON b.id = a.redirect_to_id WHERE b.redirect_to_id IS NOT NULL")));
    }

    [DbTheory]
    public async Task A_pool_has_members_that_understand_the_same_data(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        var admin = await server.SignInAsync();
        var (a, b) = (await server.AddPrinterAsync("A"), await server.AddPrinterAsync("B"));
        var other = await server.AddPrinterAsync("C", more: new PrinterInput { Language = PrinterLanguage.Epl2 });
        Assert.Equal(["printers.membersDiffer"], (await admin.PostAsync("/printers", new { name = "V", connection = "group", memberIds = new[] { a.Id, other.Id } }).Fails(CommonErrors.Invalid)).FieldErrors("memberIds"));
        var pool = await admin.PostAsync("/printers", new { name = "Verbund", connection = "group", groupMode = "roundRobin", memberIds = new[] { b.Id, a.Id } }).Ok(HttpStatusCode.Created);
        var id = (string)pool["id"]!;
        Assert.Equal(["B", "A"], pool["members"]!.AsArray().Select(m => (string)m!["name"]!));
        Assert.Equal(["printers.memberIsPool"], (await admin.PostAsync("/printers", new { name = "W", connection = "group", memberIds = new[] { id } }).Fails(CommonErrors.Invalid)).FieldErrors("memberIds"));
        Assert.Equal("Verbund", (string)(await admin.GetAsync($"/printers/{a.Id}").Ok())["memberOf"]![0]!["name"]!);
        await admin.PostAsync($"/printers/{id}/control", new { action = "hold" }).Fails(PrinterErrors.NoQueue);
        await admin.PostAsync($"/printers/{id}/control", new { action = "blockAutomation" }).Ok();
        await admin.DeleteAsync($"/printers/{a.Id}?version=1").Fails(PrinterErrors.InUse);
        await admin.PatchAsync($"/printers/{a.Id}", new { language = "epl2", version = 1 }).Fails(PrinterErrors.Incompatible);
        await admin.PatchAsync($"/printers/{id}", new { memberIds = new[] { a.Id }, version = 2 }).Ok();
        // Als einziges Mitglied darf A die Sprache wechseln, der Verbund folgt.
        await admin.PatchAsync($"/printers/{a.Id}", new { language = "epl2", version = 1 }).Ok();
        Assert.Equal("epl2", (string)(await admin.GetAsync($"/printers/{id}").Ok())["language"]!);

        var directory = server.Get<IPrinterDirectory>();
        var info = await directory.FindAsync(server.System, "VERBUND", PrinterRight.Print);
        Assert.Equal((PrinterConnection.Group, Plakette.Core.Printing.PrinterGroupMode.RoundRobin), (info.Connection, info.GroupMode));
        Assert.Equal([a.Id], info.MemberIds);
        Assert.DoesNotContain(await server.Db.ReadAsync(r => directory.QueuesAsync(r)), p => p.Id == id);
    }

    [DbTheory]
    public async Task Several_printers_are_changed_at_once(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        var admin = await server.SignInAsync();
        var group = await server.AddPrinterGroupAsync("Halle");
        var ids = new List<string>();
        for (var i = 0; i < 3; i++) ids.Add((await server.AddPrinterAsync($"P{i}", more: new PrinterInput { Tags = new Optional<IReadOnlyList<string>>(["alt"], true) })).Id);
        async Task<JsonArray> Bulk(object body) => (await admin.PostAsync("/printers/bulk", body).Ok())["results"]!.AsArray();

        Assert.All(await Bulk(new { action = "addTags", ids, tags = new[] { "Neu" } }), r => Assert.True((bool)r!["ok"]!));
        Assert.All(await Bulk(new { action = "removeTags", ids, tags = new[] { "ALT" } }), r => Assert.True((bool)r!["ok"]!));
        await Bulk(new { action = "move", ids, groupId = group });
        await Bulk(new { action = "hold", ids, reason = "Inventur" });
        var printer = await admin.GetAsync($"/printers/{ids[0]}").Ok();
        Assert.Equal(["Neu"], printer["tags"]!.AsArray().Select(t => (string)t!));
        Assert.Equal((group, true, "Inventur"), ((string)printer["group"]!["id"]!, (bool)printer["held"]!, (string)printer["controlReason"]!));
        await admin.PostAsync($"/printers/{ids[0]}/control", new { action = "redirect", targetId = ids[1] }).Ok();
        var deleted = await Bulk(new { action = "delete", ids = new[] { ids[1], ids[2] } });
        Assert.Equal([false, true], deleted.Select(r => (bool)r!["ok"]!));
        Assert.Equal(PrinterErrors.InUse.Code, (string)deleted[0]!["error"]!["code"]!);
        await admin.PostAsync("/printers/bulk", new { action = "sprengen", ids }).Fails(CommonErrors.Invalid);
    }

    [DbTheory]
    public async Task Print_profiles_apply_to_their_printers_and_stay_while_used(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        var admin = await server.SignInAsync();
        var profile = await admin.PostAsync("/printer-profiles", new { name = "Folie", language = "zpl", settings = new { darkness = 20, printMode = "cutter" } }).Ok(HttpStatusCode.Created);
        var profileId = (string)profile["id"]!;
        var printer = await server.AddPrinterAsync("A");
        await admin.PatchAsync($"/printers/{printer.Id}", new { settingsSource = "profile", printProfileId = profileId, version = 1 }).Ok();
        var info = (await server.Get<IPrinterDirectory>().FindAsync(server.System, printer.Id, PrinterRight.See)).Settings!;
        Assert.Equal((20, PrintMode.Cutter), (info.Darkness, info.PrintMode));
        Assert.Equal("A", (string)(await admin.GetAsync($"/printer-profiles/{profileId}").Ok())["printers"]![0]!["name"]!);
        Assert.Contains("A", (await admin.DeleteAsync($"/printer-profiles/{profileId}?version=1").Fails(PrinterErrors.ProfileInUse)).Text);
        await admin.PatchAsync($"/printer-profiles/{profileId}", new { settings = new { darkness = 5 }, version = 1 }).Ok();
        Assert.Equal(5, (int)(await admin.GetAsync($"/printers/{printer.Id}").Ok())["effectiveSettings"]!["darkness"]!);
        await admin.PatchAsync($"/printers/{printer.Id}", new { settingsSource = "label", version = 2 }).Ok();
        Assert.Null((await server.Get<IPrinterDirectory>().FindAsync(server.System, printer.Id, PrinterRight.See)).Settings);
        await admin.DeleteAsync($"/printer-profiles/{profileId}?version=2").Ok();
        await (await server.SignInWithAsync()).GetAsync("/printer-profiles").Fails(CommonErrors.Forbidden);
    }

    [DbTheory]
    public async Task The_directory_hides_what_the_caller_may_not_see(DatabaseKind kind)
    {
        await using var server = await PrinterTestData.StartQuietAsync(kind);
        var group = await server.AddPrinterGroupAsync("Nord");
        var (a, b) = (await server.AddPrinterAsync("A", groupId: group), await server.AddPrinterAsync("B"));
        var off = await server.AddPrinterAsync("Aus", groupId: group, more: new PrinterInput { Enabled = false });
        await server.SignInForGroupsAsync([], (group, [PrinterRight.Print]));
        var userId = await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT id FROM security_users WHERE user_name <> 'admin'"));
        var access = (await server.Get<IAccessFactory>().ForUserAsync(userId!))!;
        var directory = server.Get<IPrinterDirectory>();
        Assert.Equal(["A"], (await directory.ListAsync(access, PrinterRight.Print)).Select(p => p.Name));
        Assert.Empty(await directory.ListAsync(access, PrinterRight.Manage));
        await directory.FindAsync(access, "B", PrinterRight.Print).Throws(CommonErrors.NotFound);
        await directory.FindAsync(access, "a", PrinterRight.Control).Throws(CommonErrors.Forbidden);
        Assert.Equal(a.Id, (await directory.FindAsync(access, "a", PrinterRight.Print)).Id);
        var all = await server.Db.ReadAsync(r => directory.GetAsync(r, [a.Id, b.Id, off.Id, "weg"]));
        Assert.Equal(3, all.Count);
    }
}
