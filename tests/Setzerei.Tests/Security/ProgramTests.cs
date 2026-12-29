// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Security;

/// <summary>Anmeldung von Programmen mit dem Konto einer Person.</summary>
public sealed class ProgramTests
{
    [DbTheory]
    public async Task A_program_signs_in_after_the_user_confirmed_the_code(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var browser = await server.SignInAsync();
        var program = server.Anonymous("10.2.0.7");
        var start = await program.PostAsync("/client/sign-in", new { program = "Plakette", version = "2.0", device = "PC-17" }).Ok();
        var (device, code) = ((string)start["deviceCode"]!, (string)start["userCode"]!);
        Assert.Matches("^[B-Z]{4}-[B-Z]{4}$", code);
        Assert.Equal($"http://localhost/#/geraet/{code}", (string)start["verificationUrlComplete"]!);
        Assert.Equal("pending", (string)(await program.PostAsync("/client/token", new { deviceCode = device }).Ok())["status"]!);

        await program.GetAsync($"/client/requests/{code}").Fails(SecurityErrors.SignInRequired);
        var request = await browser.GetAsync($"/client/requests/{code.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant()}").Ok(); // auch abgetippt
        Assert.Equal(("Plakette", "PC-17", "10.2.0.7"), ((string)request["program"]!, (string)request["device"]!, (string)request["address"]!));
        await browser.PostAsync($"/client/requests/{code}/approve").Ok();
        await browser.PostAsync($"/client/requests/{code}/approve").Fails(SecurityErrors.ProgramCodeUnknown);

        var token = await program.PostAsync("/client/token", new { deviceCode = device }).Ok();
        Assert.Equal(("approved", server.AdminId), ((string)token["status"]!, (string)token["user"]!["id"]!));
        await program.PostAsync("/client/token", new { deviceCode = device }).Fails(SecurityErrors.ProgramExpired); // genau einmal
        program.Bearer = (string)token["accessToken"]!;
        var me = await program.GetAsync("/me").Ok();
        Assert.Equal(server.AdminId, (string)me["id"]!);

        // Auch beim Verwalter: Der Schlüssel am Arbeitsplatz verändert weder Konten noch Server.
        Assert.False((bool)me["administrator"]!);
        var permissions = me["permissions"]!.AsArray().Select(p => (string)p!).ToList();
        Assert.Contains(Permissions.ClientDesign, permissions);
        Assert.DoesNotContain(permissions, p => Permissions.Find(p)!.Elevated);
        await program.GetAsync("/providers").Fails(CommonErrors.Forbidden);
        await program.GetAsync($"/client/requests/{code}").Fails(SecurityErrors.BrowserOnly);

        var own = await browser.GetAsync("/me/programs").Ok();
        var item = Assert.Single(own["items"]!.AsArray())!;
        Assert.Equal(("PC-17", "10.2.0.7", false), ((string)item["device"]!, (string)item["address"]!, (bool)item["current"]!));
        Assert.True((bool)(await program.GetAsync("/me/programs").Ok())["items"]![0]!["current"]!);
        Assert.Single((await browser.GetAsync("/programs?q=PC-17").Ok())["items"]!.AsArray());
        Assert.Single((await browser.GetAsync($"/users/{server.AdminId}/programs").Ok())["items"]!.AsArray());

        var stored = await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT access_hash || refresh_hash FROM security_programs"));
        Assert.DoesNotContain(stored, s => s.Contains(program.Bearer, StringComparison.Ordinal));
        await browser.DeleteAsync($"/me/programs/{(string)item["id"]!}").Ok();
        await program.GetAsync("/me").Fails(SecurityErrors.ProgramSignInRequired);
        program.Bearer = null;
        await program.PostAsync("/client/refresh", new { refreshToken = (string)token["refreshToken"]! }).Fails(SecurityErrors.ProgramSignInRequired);
    }

    [DbTheory]
    public async Task Tokens_are_renewed_and_a_copied_one_ends_the_access(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var browser = await server.SignInAsync();
        var program = server.Anonymous();
        var first = await SignInAsync(program, browser);
        server.Time.Advance(TimeSpan.FromMinutes(61));
        await With(program, first).GetAsync("/me").Fails(SecurityErrors.ProgramSignInRequired);
        var second = await RefreshAsync(program, first).Ok();
        await With(program, second).GetAsync("/me").Ok();

        // Antwort verloren: kurz danach darf der alte noch einmal kommen; die inzwischen ausgegebenen sind dann tot.
        var third = await RefreshAsync(program, first).Ok();
        await With(program, second).GetAsync("/me").Fails(SecurityErrors.ProgramSignInRequired);
        await With(program, third).GetAsync("/me").Ok();

        // Der alte taucht viel später wieder auf, obwohl die neuen benutzt werden: jemand hat ihn kopiert.
        server.Time.Advance(TimeSpan.FromMinutes(10));
        await RefreshAsync(program, first).Fails(SecurityErrors.ProgramSignInRequired);
        await With(program, third).GetAsync("/me").Fails(SecurityErrors.ProgramSignInRequired);
        await RefreshAsync(program, third).Fails(SecurityErrors.ProgramSignInRequired);
        Assert.Contains("reused", (await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT COALESCE(details, '') FROM audit_log WHERE action = 'program.revoked'"))).Single());

        // Neue Schlüssel nie benutzt: Die Antwort ging verloren, auch wenn das länger her ist.
        browser = await server.SignInAsync();
        var lost = await SignInAsync(program, browser);
        await RefreshAsync(program, lost).Ok();
        server.Time.Advance(TimeSpan.FromHours(3));
        await With(program, await RefreshAsync(program, lost).Ok()).GetAsync("/me").Ok();
    }

    [Fact]
    public async Task Parallel_renewals_leave_one_valid_access()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var browser = await server.SignInAsync();
        var program = server.Anonymous();
        var start = await SignInAsync(program, browser);
        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => server.Anonymous().PostAsync("/client/refresh", new { refreshToken = (string)start["refreshToken"]! })));
        var valid = 0;
        foreach (var answer in answers.Where(a => (int)a.Status == 200))
        {
            var client = server.Anonymous();
            client.Bearer = (string)answer["accessToken"]!;
            if ((int)(await client.GetAsync("/me")).Status == 200) valid++;
        }
        Assert.Equal(1, valid);
    }

    [Fact]
    public async Task Everything_that_ends_an_account_ends_its_programs()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var admin = await server.SignInAsync();
        var user = await server.CreateUserAsync("paula", Permissions.ClientConnect);
        var ends = new List<Func<Task>>
        {
            () => admin.PostAsync("/users/bulk", new { action = "lock", ids = new[] { user.Id } }).Ok(),
            async () => { await admin.PostAsync("/users/bulk", new { action = "unlock", ids = new[] { user.Id } }).Ok(); await admin.PutAsync($"/users/{user.Id}/password", new { password = "Neues-Kennwort-77", passwordChangeRequired = false }).Ok(); },
            () => admin.PostAsync("/programs/bulk", new { action = "revoke", ids = new[] { server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT id FROM security_programs")).Result } }).Ok(),
            () => admin.DeleteAsync($"/users/{user.Id}", ("If-Match", $"\"{server.Get<UserService>().GetAsync(server.System, user.Id).Result.Version}\"")).Ok(),
        };
        var password = SetzereiFixture.Password;
        foreach (var end in ends)
        {
            if (ends.IndexOf(end) == 1) await admin.PostAsync("/users/bulk", new { action = "unlock", ids = new[] { user.Id } }).Ok();
            var program = server.Anonymous();
            var token = await SignInAsync(program, await server.SignInAsync("paula", password));
            await With(program, token).GetAsync("/me").Ok();
            using var events = await program.EventsAsync("me");
            await end();
            await program.GetAsync("/me").Fails(SecurityErrors.ProgramSignInRequired);
            if (ends.IndexOf(end) == 1) password = "Neues-Kennwort-77";
        }
    }

    [Fact]
    public async Task Limits_rights_and_the_switch_apply_at_once()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var admin = await server.SignInAsync();
        await server.CreateUserAsync("ohne", Permissions.OverviewView);
        var program = server.Anonymous();
        var start = await program.PostAsync("/client/sign-in", new { program = "Plakette", device = "PC" }).Ok();
        var other = await server.SignInAsync("ohne");
        await other.PostAsync($"/client/requests/{(string)start["userCode"]!}/approve").Fails(CommonErrors.Forbidden);
        await admin.PostAsync($"/client/requests/{(string)start["userCode"]!}/deny").Ok();
        await program.PostAsync("/client/token", new { deviceCode = (string)start["deviceCode"]! }).Fails(SecurityErrors.ProgramDenied);
        await program.PostAsync("/client/sign-in", new { program = "", device = "PC" }).Fails(CommonErrors.Invalid);

        start = await program.PostAsync("/client/sign-in", new { program = "Plakette", device = "PC" }).Ok();
        server.Time.Advance(TimeSpan.FromMinutes(11));
        await admin.GetAsync($"/client/requests/{(string)start["userCode"]!}").Fails(SecurityErrors.ProgramCodeUnknown);
        await program.PostAsync("/client/token", new { deviceCode = (string)start["deviceCode"]! }).Fails(SecurityErrors.ProgramExpired);

        // eine neue Anmeldung am selben Rechner löst die alte ab
        var old = await SignInAsync(program, admin);
        var token = await SignInAsync(program, admin);
        await With(program, old).GetAsync("/me").Fails(SecurityErrors.ProgramSignInRequired);
        await With(program, token).GetAsync("/me").Ok();
        var settings = server.Get<ISettings>();
        await server.Db.WriteAsync(tx => settings.UpdateAsync<ProgramSettings>(tx, Actor.System(), s => s with { Enabled = false }));
        await program.GetAsync("/me").Fails(SecurityErrors.ProgramSignInRequired);
        program.Bearer = null;
        await program.PostAsync("/client/sign-in", new { program = "Plakette", device = "PC" }).Fails(SecurityErrors.ProgramsDisabled);
        await server.Db.WriteAsync(tx => settings.UpdateAsync<ProgramSettings>(tx, Actor.System(), s => s with { Enabled = true, IdleDays = 10 }));
        server.Time.Advance(TimeSpan.FromDays(11));
        await RefreshAsync(program, token).Fails(SecurityErrors.ProgramSignInRequired);
        await server.Services.GetServices<IScheduledTask>().Single(t => t.Name == "security.sessions.cleanup").RunAsync(default);
        Assert.Equal(0, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM security_programs")));
    }

    private static TestClient With(TestClient program, Answer token)
    {
        program.Bearer = (string)token["accessToken"]!;
        return program;
    }

    private static Task<Answer> RefreshAsync(TestClient program, Answer token)
    {
        program.Bearer = null;
        return program.PostAsync("/client/refresh", new { refreshToken = (string)token["refreshToken"]! });
    }

    private static async Task<Answer> SignInAsync(TestClient program, TestClient browser)
    {
        program.Bearer = null;
        var start = await program.PostAsync("/client/sign-in", new { program = "Plakette", device = "PC" }).Ok();
        await browser.PostAsync($"/client/requests/{(string)start["userCode"]!}/approve").Ok();
        return await program.PostAsync("/client/token", new { deviceCode = (string)start["deviceCode"]! }).Ok();
    }
}
