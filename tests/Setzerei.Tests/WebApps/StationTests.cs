// SPDX-License-Identifier: MIT
using System.Net;
using Setzerei.Core;
using Setzerei.Core.Security;
using Setzerei.Core.WebApps;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Tests.WebApps;

/// <summary>Gemeinsame Geräte: einrichten, mit Kurzcode oder Ausweis anmelden, beschränkte Sitzungen, Einmal-Links.</summary>
public sealed class StationTests
{
    [DbTheory]
    public async Task A_paired_device_signs_people_in_with_code_or_badge(DatabaseKind kind)
    {
        await using var s = await WebAppServer.StartAsync(kind);
        var id = await s.PublishAsync(s.Definition() with { Printers = new WebAppPrinters { Mode = WebAppPrinterMode.Station, PrinterIds = [s.One.Id] } });
        var other = await s.PublishAsync(s.Definition());
        var (station, device) = await PairAsync(s, new { name = "Packtisch 1", printerIds = new[] { s.Two.Id }, appIds = new[] { id }, idleSeconds = 60 });
        var info = await device.GetAsync("/webapps/station").Ok();
        Assert.Equal((true, "Packtisch 1", true), ((bool)info["paired"]!, (string)info["name"]!, (bool)info["codeSignIn"]!));

        var code = (string)(await s.Admin.PostAsync($"/webapps/codes/{s.Operator.Id}/code").Ok())["code"]!;
        Assert.Matches("^[0-9]{6}$", code);
        await s.Admin.PostAsync($"/webapps/codes/{s.Operator.Id}/badges", new { value = "AUSWEIS-0815\r\n", label = "Blau" }).Ok();
        await s.Admin.PostAsync($"/webapps/codes/{s.Server.AdminId}/badges", new { value = "AUSWEIS-0815" }).Fails(WebAppsErrors.BadgeTaken);

        foreach (var input in new[] { code, "AUSWEIS-0815\t" })
        {
            await device.PostAsync("/webapps/station/session", new { code = input }).Ok();
            var me = await device.GetAsync("/me").Ok();
            Assert.Equal(("Name olga", "webapps"), ((string)me["displayName"]!, (string)me["session"]!["purpose"]!));
            var start = await device.GetAsync("/webapps/run").Ok();
            Assert.Equal((id, "Packtisch 1", 60), ((string)start["apps"]!.AsArray().Single()!["id"]!, (string)start["station"]!["name"]!, (int)start["station"]!["idleSeconds"]!));
            Assert.Equal(["Tor 2"], WebAppServer.Names((await device.GetAsync($"/webapps/run/{id}/form?template={s.Template.Id}").Ok())["printers"]));
            var job = await s.PrintAsync(device, id, printer: s.Two.Id).Ok();
            Assert.Equal("Packtisch 1", (string)(await s.Admin.GetAsync($"/history/jobs/{(string)job["id"]!}").Ok())["job"]!["computer"]!);
            await device.GetAsync($"/webapps/run/{other}").Fails(CommonErrors.NotFound); // nur die Anwendungen des Platzes
        }

        // Ein anderes Gerät kommt mit demselben Code nicht hinein.
        await s.Server.Anonymous().PostAsync("/webapps/station/session", new { code }).Fails(WebAppsErrors.StationUnknown);
        // Ein neuer Code macht den alten ungültig, ein gelöschter Ausweis meldet ab.
        await s.Admin.PostAsync($"/webapps/codes/{s.Operator.Id}/code").Ok();
        await device.PostAsync("/webapps/station/session", new { code }).Fails(WebAppsErrors.CodeWrong);
        await device.PostAsync("/webapps/station/session", new { code = "AUSWEIS-0815" }).Ok();
        var badge = (await s.Admin.GetAsync($"/webapps/codes/{s.Operator.Id}").Ok())["items"]!.AsArray().Single(c => (string)c!["kind"]! == "badge")!;
        await s.Admin.DeleteAsync($"/webapps/codes/{s.Operator.Id}/{(string)badge["id"]!}").Ok();
        await device.GetAsync("/webapps/run").Fails(SecurityErrors.SignInRequired);

        await device.PostAsync("/webapps/station/session", new { userName = "olga", password = SetzereiFixture.Password }).Ok();
        await s.Admin.DeleteAsync($"/webapps/stations/{station}/pairing").Ok();
        await device.GetAsync("/webapps/run").Fails(SecurityErrors.SignInRequired);
        Assert.False((bool)(await device.GetAsync("/webapps/station").Ok())["paired"]!);
    }

    [Fact]
    public async Task A_session_at_a_station_reaches_nothing_but_web_apps()
    {
        await using var s = await WebAppServer.StartAsync();
        await s.PublishAsync(s.Definition(), WebAppServer.Person(s.Server.AdminId));
        var (_, device) = await PairAsync(s, new { name = "Platz" });
        await device.PostAsync("/webapps/station/session", new { userName = "admin", password = SetzereiFixture.Password }).Ok();
        // Auch ein Administrator ist hier nur Bediener.
        foreach (var path in new[] { "/users", "/printers", "/library/folders", "/webapps", "/print/printers", "/me/sessions", "/webapps/my-code" }) await device.GetAsync(path).Fails(SecurityErrors.LimitedSession);
        await device.PatchAsync("/me", new { displayName = "x" }).Fails(SecurityErrors.LimitedSession);
        Assert.Empty((await device.GetAsync("/me").Ok())["permissions"]!.AsArray());
        Assert.Single((await device.GetAsync("/webapps/run").Ok())["apps"]!.AsArray());
        await device.DeleteAsync("/session").Ok();
        await device.GetAsync("/webapps/run").Fails(SecurityErrors.SignInRequired);

        // Ein fälliges Kennwort ändert man am eigenen Rechner; am Arbeitsplatz hält es niemanden auf.
        await s.Server.Get<UserService>().SetPasswordAsync(s.Server.System, s.Operator.Id, new PasswordReset { Password = SetzereiFixture.Password + "1" });
        await device.PostAsync("/webapps/station/session", new { userName = "olga", password = SetzereiFixture.Password + "1" }).Ok();
        Assert.False((bool)(await device.GetAsync("/me").Ok())["passwordChangeRequired"]!);
        await device.GetAsync("/webapps/run").Ok();
        await (await s.Server.SignInAsync("olga", SetzereiFixture.Password + "1")).GetAsync("/webapps/run").Fails(SecurityErrors.PasswordChangeRequired);
    }

    [Fact]
    public async Task Idle_people_are_signed_out_after_the_time_of_the_station()
    {
        await using var s = await WebAppServer.StartAsync();
        await s.PublishAsync(s.Definition());
        var (_, device) = await PairAsync(s, new { name = "Platz", idleSeconds = 60 });
        await device.PostAsync("/webapps/station/session", new { userName = "olga", password = SetzereiFixture.Password }).Ok();
        for (var i = 0; i < 4; i++)
        {
            s.Server.Time.Advance(TimeSpan.FromSeconds(40));
            await device.GetAsync("/webapps/run").Ok();
        }
        s.Server.Time.Advance(TimeSpan.FromSeconds(61));
        await device.GetAsync("/webapps/run").Fails(SecurityErrors.SignInRequired);
    }

    [Fact]
    public async Task Guessing_codes_is_slowed_down_per_station()
    {
        await using var s = await WebAppServer.StartAsync();
        var (_, device) = await PairAsync(s, new { name = "Platz" });
        var code = (string)(await s.Admin.PostAsync($"/webapps/codes/{s.Operator.Id}/code").Ok())["code"]!;
        for (var i = 0; i < 10; i++) await device.PostAsync("/webapps/station/session", new { code }).Ok(); // richtige zählen nicht
        for (var i = 0; i < StationService.MaxFailures; i++) await device.PostAsync("/webapps/station/session", new { code = "00000" + i }).Fails(WebAppsErrors.CodeWrong);
        await device.PostAsync("/webapps/station/session", new { code }).Fails(WebAppsErrors.CodesLocked);
        // Mit Kennwort geht es weiter, und nach der Wartezeit auch mit Code.
        await device.PostAsync("/webapps/station/session", new { userName = "olga", password = SetzereiFixture.Password }).Ok();
        s.Server.Time.Advance(TimeSpan.FromMinutes(16));
        await device.PostAsync("/webapps/station/session", new { code }).Ok();
        Assert.Equal(5L, await s.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = 'station.signInFailed'")));
        Assert.Equal(0L, await s.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM webapps_codes WHERE code_hash = @code", new { code })));
    }

    [DbTheory]
    public async Task Codes_entered_while_a_station_is_locked_do_not_prolong_the_lock_and_somebody_can_lift_it(DatabaseKind kind)
    {
        await using var s = await WebAppServer.StartAsync(kind);
        var (id, device) = await PairAsync(s, new { name = "Platz" });
        var code = (string)(await s.Admin.PostAsync($"/webapps/codes/{s.Operator.Id}/code").Ok())["code"]!;
        async Task FailAsync() => await device.PostAsync("/webapps/station/session", new { code = "x-falsch" }).Fails(WebAppsErrors.CodeWrong);
        async Task<string?> LockedAsync() => (string?)(await s.Admin.GetAsync($"/webapps/stations/{id}").Ok())["lockedUntil"];

        for (var i = 0; i < StationService.MaxFailures; i++) await FailAsync();
        for (var i = 0; i < StationService.MaxFailuresPerDay; i++) await device.PostAsync("/webapps/station/session", new { code }).Fails(WebAppsErrors.CodesLocked);
        var refused = await device.PostAsync("/webapps/station/session", new { code }).Fails(WebAppsErrors.CodesLocked);
        Assert.InRange((int)refused["error"]!["args"]!["retryAfter"]!, 1, 15 * 60);
        Assert.NotNull(await LockedAsync());
        s.Server.Time.Advance(TimeSpan.FromMinutes(16));
        Assert.Null(await LockedAsync());
        await device.PostAsync("/webapps/station/session", new { code }).Ok();

        // Am selben Tag 50 falsche: Dann ist Schluss bis zum nächsten Tag, außer jemand mit Recht hebt die Sperre auf.
        for (var i = StationService.MaxFailures; i < StationService.MaxFailuresPerDay; i++)
        {
            if (i % StationService.MaxFailures == 0) s.Server.Time.Advance(TimeSpan.FromMinutes(16));
            await FailAsync();
        }
        s.Server.Time.Advance(TimeSpan.FromMinutes(16));
        Assert.True((int)(await device.PostAsync("/webapps/station/session", new { code }).Fails(WebAppsErrors.CodesLocked))["error"]!["args"]!["retryAfter"]! > 3600);
        await (await s.OperatorAsync()).PostAsync($"/webapps/stations/{id}/unlock").Fails(CommonErrors.Forbidden);
        var admin = await s.Server.SignInAsync(); // die Sitzung von vorhin ist über die Zeit abgelaufen
        Assert.Null((string?)(await admin.PostAsync($"/webapps/stations/{id}/unlock").Ok())["lockedUntil"]);
        await device.PostAsync("/webapps/station/session", new { code }).Ok();
        Assert.Equal(1L, await s.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = 'station.unlocked'")));
    }

    [Fact]
    public async Task Signing_in_to_the_administration_at_a_station_ends_after_the_time_of_the_station_and_can_be_switched_off()
    {
        await using var s = await WebAppServer.StartAsync();
        var (id, device) = await PairAsync(s, new { name = "Platz", idleSeconds = 60 });
        var me = await device.PostAsync("/session", new { userName = "admin", password = SetzereiFixture.Password }).Ok();
        Assert.Equal((null, 60), ((string?)me["session"]!["purpose"], (int)me["session"]!["idleSeconds"]!));
        await device.GetAsync("/users").Ok();
        s.Server.Time.Advance(TimeSpan.FromSeconds(61));
        await device.GetAsync("/users").Fails(SecurityErrors.SignInRequired);

        await device.PostAsync("/session", new { userName = "admin", password = SetzereiFixture.Password }).Ok();
        await s.Admin.PatchAsync($"/webapps/stations/{id}", new { managementSignIn = false, version = 1 }).Ok();
        await device.GetAsync("/users").Fails(SecurityErrors.SignInRequired);
        Assert.False((bool)(await device.GetAsync("/webapps/station").Ok())["managementSignIn"]!);
        await device.PostAsync("/session", new { userName = "admin", password = SetzereiFixture.Password }).Fails(WebAppsErrors.MethodOff);
        await device.PostAsync("/webapps/station/session", new { userName = "admin", password = SetzereiFixture.Password }).Ok();
        // An anderen Geräten ändert sich nichts.
        Assert.Null((await (await s.Server.SignInAsync()).GetAsync("/me").Ok())["session"]!["idleSeconds"]);
    }

    [Fact]
    public async Task Registering_a_badge_reveals_no_short_codes()
    {
        await using var s = await WebAppServer.StartAsync();
        var code = (string)(await s.Admin.PostAsync($"/webapps/codes/{s.Operator.Id}/code").Ok())["code"]!;
        // Vergebener und freier Code ergeben dieselbe Antwort.
        foreach (var value in new[] { code, "908172" }) Assert.Equal(["webapps.badgeLikeCode"], (await s.Admin.PostAsync($"/webapps/codes/{s.Server.AdminId}/badges", new { value }).Fails(CommonErrors.Invalid)).FieldErrors("value"));
        var (_, device) = await PairAsync(s, new { name = "Platz" });
        await s.Admin.PostAsync($"/webapps/codes/{s.Operator.Id}/badges", new { value = "0004711815" }).Ok(); // Ausweise aus Ziffern anderer Länge gehen
        await device.PostAsync("/webapps/station/session", new { code = "0004711815" }).Ok();

        // Abgelehnte zählen, angenommene nicht.
        for (var i = 0; i < WebAppCodes.MaxRefusedBadges - 2; i++) await s.Admin.PostAsync($"/webapps/codes/{s.Server.AdminId}/badges", new { value = "0004711815" }).Fails(WebAppsErrors.BadgeTaken);
        await s.Admin.PostAsync($"/webapps/codes/{s.Server.AdminId}/badges", new { value = "AUSWEIS-1" }).Fails(CommonErrors.TooManyRequests);
        s.Server.Time.Advance(TimeSpan.FromMinutes(16));
        await s.Admin.PostAsync($"/webapps/codes/{s.Server.AdminId}/badges", new { value = "AUSWEIS-1" }).Ok();
    }

    [Fact]
    public async Task Pairing_codes_expire_and_sign_in_methods_can_be_turned_off()
    {
        await using var s = await WebAppServer.StartAsync();
        var station = (string)(await s.Admin.PostAsync("/webapps/stations", new { name = "Platz", passwordSignIn = false }).Ok(HttpStatusCode.Created))["id"]!;
        var pairing = (string)(await s.Admin.PostAsync($"/webapps/stations/{station}/pairing").Ok())["code"]!;
        var device = s.Server.Anonymous();
        await device.PostAsync("/webapps/station/pair", new { code = "ABCD-EFGH" }).Fails(WebAppsErrors.PairingInvalid);
        s.Server.Time.Advance(TimeSpan.FromMinutes(11));
        await device.PostAsync("/webapps/station/pair", new { code = pairing }).Fails(WebAppsErrors.PairingInvalid);
        pairing = (string)(await s.Admin.PostAsync($"/webapps/stations/{station}/pairing").Ok())["code"]!;
        await device.PostAsync("/webapps/station/pair", new { code = pairing.ToLowerInvariant() }).Ok();
        await s.Server.Anonymous().PostAsync("/webapps/station/pair", new { code = pairing }).Fails(WebAppsErrors.PairingInvalid); // nur einmal
        await device.PostAsync("/webapps/station/session", new { userName = "olga", password = SetzereiFixture.Password }).Fails(WebAppsErrors.MethodOff);
        var refused = await s.Admin.PatchAsync($"/webapps/stations/{station}", new { codeSignIn = false, version = 1 }).Fails(CommonErrors.Invalid);
        Assert.Equal(["webapps.noSignInMethod"], refused.FieldErrors("codeSignIn"));
    }

    [Fact]
    public async Task A_link_opens_one_web_app_once()
    {
        await using var s = await WebAppServer.StartAsync();
        var id = await s.PublishAsync(s.Definition());
        var other = await s.PublishAsync(s.Definition());
        await (await s.OperatorAsync()).PostAsync("/webapps/hand-over", new { user = "olga", appId = id }).Fails(CommonErrors.Forbidden);
        await s.Admin.PostAsync("/webapps/hand-over", new { user = "gibtesnicht", appId = id }).Fails(CommonErrors.NotFound);
        var path = (string)(await s.Admin.PostAsync("/webapps/hand-over", new { user = "olga", appId = id }).Ok())["path"]!;
        var key = path[(path.IndexOf("link=", StringComparison.Ordinal) + 5)..];
        var browser = s.Server.Anonymous();
        Assert.Equal(id, (string)(await browser.PostAsync("/webapps/hand-over/redeem", new { key }).Ok())["appId"]!);
        await s.PrintAsync(browser, id).Ok();
        await browser.GetAsync($"/webapps/run/{other}").Fails(CommonErrors.NotFound);
        await browser.GetAsync("/printers").Fails(SecurityErrors.LimitedSession);
        await s.Server.Anonymous().PostAsync("/webapps/hand-over/redeem", new { key }).Fails(WebAppsErrors.LinkInvalid);

        path = (string)(await s.Admin.PostAsync("/webapps/hand-over", new { user = "olga", appId = id }).Ok())["path"]!;
        s.Server.Time.Advance(TimeSpan.FromSeconds(61));
        await s.Server.Anonymous().PostAsync("/webapps/hand-over/redeem", new { key = path[(path.IndexOf("link=", StringComparison.Ordinal) + 5)..] }).Fails(WebAppsErrors.LinkInvalid);
    }

    [Fact]
    public async Task Everyone_renews_the_own_code_but_foreign_ones_only_with_rights_over_the_person()
    {
        await using var s = await WebAppServer.StartAsync();
        var olga = await s.OperatorAsync();
        await olga.PostAsync("/webapps/my-code").Ok();
        Assert.Single((await olga.GetAsync("/webapps/my-code").Ok())["items"]!.AsArray());
        await olga.PostAsync($"/webapps/codes/{s.Server.AdminId}/code").Fails(CommonErrors.Forbidden);
        var helper = await s.Server.SignInWithAsync(Permissions.WebAppsView, Permissions.WebAppsStations);
        await helper.PostAsync($"/webapps/codes/{s.Operator.Id}/code").Ok();
        var refused = await helper.PostAsync($"/webapps/codes/{s.Server.AdminId}/code");
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status); // wer mehr darf als er selbst, bleibt unberührt
    }

    private static async Task<(string Id, TestClient Device)> PairAsync(WebAppServer s, object station)
    {
        var id = (string)(await s.Admin.PostAsync("/webapps/stations", station).Ok(HttpStatusCode.Created))["id"]!;
        var code = (string)(await s.Admin.PostAsync($"/webapps/stations/{id}/pairing").Ok())["code"]!;
        var device = s.Server.Anonymous();
        await device.PostAsync("/webapps/station/pair", new { code }).Ok();
        return (id, device);
    }
}
