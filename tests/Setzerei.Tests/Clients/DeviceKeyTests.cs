// SPDX-License-Identifier: MIT
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Tests.Library;

namespace Setzerei.Tests.Clients;

/// <summary>Eigene Zugänge für Geräte: anlegen, ansehen, entziehen, auslaufen.</summary>
public sealed class DeviceKeyTests
{
    [DbTheory]
    public async Task A_person_creates_and_revokes_access_for_single_devices(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var (name, access) = await server.AccountAsync(Samples.Editor, [Permissions.ClientConnect]);
        var browser = await server.SignInAsync(name);
        await browser.PostAsync("/me/devices", new { name = " " }).Fails(CommonErrors.Invalid);
        var made = await browser.PostAsync("/me/devices", new { name = "Notebook" }).Ok();
        await browser.PostAsync("/me/devices", new { name = "Werkbank" }).Ok();
        Assert.Matches("^[A-Z2-9]{5}(-[A-Z2-9]{5}){4}$", (string)made["key"]!);
        Assert.Equal(name, (string)made["userName"]!);

        var drive = new Drive(server.Anonymous("127.0.0.9"), name, ((string)made["key"]!).ToLowerInvariant().Replace("-", " ", StringComparison.Ordinal)); // abgetippt
        await drive.NamesAsync("/");
        var devices = (await browser.GetAsync("/me/devices").Ok())["items"]!.AsArray();
        var used = devices.Single(d => (string)d!["name"]! == "Notebook")!;
        Assert.Equal((2, "127.0.0.9"), (devices.Count, (string)used["address"]!));
        Assert.DoesNotContain((string)made["key"]!, (await browser.GetAsync("/me/devices").Ok()).Text, StringComparison.Ordinal);
        var stored = await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT secret_hash FROM security_device_keys"));
        Assert.DoesNotContain(stored, s => s.Contains(((string)made["key"]!).Replace("-", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase));

        // Der Schlüssel gilt nur am Netzlaufwerk, nicht an der Programmschnittstelle.
        await server.Anonymous().GetAsync("/me", ("Authorization", drive.Authorization)).Fails(SecurityErrors.ApiKeyInvalid);

        var other = await server.SignInAsync((await server.AccountAsync(Samples.Editor, [Permissions.ClientConnect])).UserName);
        await other.DeleteAsync($"/me/devices/{(string)used["id"]!}").Fails(CommonErrors.NotFound);
        await other.GetAsync("/devices").Fails(CommonErrors.Forbidden);
        await browser.DeleteAsync($"/me/devices/{(string)used["id"]!}").Ok();
        Assert.Equal(401, (int)(await drive.SendAsync("PROPFIND", "/", null, ("Depth", "0"))).Status);
        Assert.Equal(["device.created", "device.created", "device.revoked"], await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT action FROM audit_log WHERE action LIKE 'device.%' ORDER BY number")));
        Assert.True(access.Has(Permissions.ClientConnect));
    }

    [DbTheory]
    public async Task Programs_get_the_public_address_if_there_is_one(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var browser = await server.SignInAsync();
        Assert.Null((await browser.GetAsync("/me/drive").Ok())["address"]);
        await server.ChangeAsync<GeneralSettings>(s => s with { PublicUrl = "https://etiketten.example/" });
        Assert.Equal("https://etiketten.example", (string)(await browser.GetAsync("/me/drive").Ok())["address"]!);
    }

    [DbTheory]
    public async Task Administrators_see_and_end_all_devices(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var (drive, access) = await Drive.ConnectAsync(server, device: "Messe-Laptop");
        await Drive.OfAsync(server, drive.UserName, access, "Zuhause");
        var admin = await server.SignInAsync();
        var found = (await admin.GetAsync("/devices?q=messe").Ok())["items"]!.AsArray();
        Assert.Equal(access.Actor.UserId, (string)Assert.Single(found)!["user"]!["id"]!);
        Assert.Equal(2, (await admin.GetAsync($"/users/{access.Actor.UserId}/devices").Ok())["items"]!.AsArray().Count);
        Assert.Equal(2, (await admin.GetAsync($"/devices?filter.user={access.Actor.UserId}").Ok())["items"]!.AsArray().Count);
        var done = await admin.PostAsync("/devices/bulk", new { action = "revoke", ids = new[] { (string)found[0]!["id"]!, "gibt-es-nicht" } }).Ok();
        Assert.Equal([true, false], done["results"]!.AsArray().Select(r => (bool)r!["ok"]!));
        Assert.Equal(401, (int)(await drive.SendAsync("PROPFIND", "/", null, ("Depth", "0"))).Status);
        await admin.DeleteAsync($"/devices/{(string)found[0]!["id"]!}").Fails(CommonErrors.NotFound);
    }

    [DbTheory]
    public async Task Unused_and_old_devices_lose_access(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await server.ChangeAsync<DeviceKeySettings>(s => s with { IdleDays = 10, MaxDays = 15 });
        var (used, access) = await Drive.ConnectAsync(server);
        var idle = await Drive.OfAsync(server, used.UserName, access, "Vergessen");
        async Task<int> StatusAsync(Drive drive) => (int)(await drive.SendAsync("PROPFIND", "/", null, ("Depth", "0"))).Status;

        server.Time.Advance(TimeSpan.FromDays(8));
        Assert.Equal(207, await StatusAsync(used));
        server.Time.Advance(TimeSpan.FromDays(3));
        Assert.Equal((207, 401), (await StatusAsync(used), await StatusAsync(idle)));
        server.Time.Advance(TimeSpan.FromDays(5));
        Assert.Equal(401, await StatusAsync(used)); // benutzt, aber zu alt
        await server.RunAsync("security.sessions.cleanup");
        Assert.Empty(await server.Get<DeviceKeyService>().OfUserAsync(server.System, access.Actor.UserId!));
    }

    [Fact]
    public async Task There_is_a_limit_and_a_program_cannot_create_access()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var (name, access) = await server.AccountAsync(Samples.Editor, [Permissions.ClientConnect]);
        for (var i = 0; i < 20; i++) await server.Get<DeviceKeyService>().CreateAsync(access, new DeviceKeyInput($"Gerät {i}"));
        await server.Get<DeviceKeyService>().CreateAsync(access, new DeviceKeyInput("Eines zu viel")).Throws(SecurityErrors.TooManyDevices);
        var reader = await server.SignInAsync((await server.AccountAsync(Samples.Reader, [])).UserName);
        await reader.PostAsync("/me/devices", new { name = "Ohne Recht" }).Fails(CommonErrors.Forbidden);

        var program = server.Anonymous();
        var start = await program.PostAsync("/client/sign-in", new { program = "Plakette", version = "1.6.0", device = "PC-1" }).Ok();
        await (await server.SignInAsync(name)).PostAsync($"/client/requests/{(string)start["userCode"]!}/approve").Ok();
        program.Bearer = (string)(await program.PostAsync("/client/token", new { deviceCode = (string)start["deviceCode"]! }).Ok())["accessToken"]!;
        await program.PostAsync("/me/devices", new { name = "Heimlich" }).Fails(SecurityErrors.BrowserOnly);
    }
}
