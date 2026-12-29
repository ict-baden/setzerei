// SPDX-License-Identifier: MIT
using System.Net;
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Security;
using Setzerei.Tests.Library;
using Setzerei.Tests.Security;

namespace Setzerei.Tests.Approval;

/// <summary>Elektronische Unterschrift: erneute Anmeldung mit Kennwort, am Verzeichnis und bei einem OpenID-Anbieter.</summary>
public sealed class SignatureTests
{
    /// <summary>Ordner „Pharma“, in dem die Freigabe unterschrieben wird, mit zwei wartenden Vorlagen.</summary>
    private static async Task<(string Released, StepChangeItem[] Items, int Version)> PrepareAsync(ApprovalBench bench)
    {
        var (_, workflow) = await bench.FolderAsync("Pharma");
        workflow = await bench.Workflows.GetAsync(bench.System, workflow.Id);
        workflow = await bench.Workflows.UpdateAsync(bench.System, workflow.Id, new WorkflowInput
        {
            Steps = new Optional<IReadOnlyList<WorkflowStep>?>([.. workflow.Steps.Select(s => s.Status == ApprovalStatus.Published ? s with { Signature = true, Meaning = "Ich habe Text und Codes geprüft." } : s)], true),
        }, workflow.Version);
        var items = new List<StepChangeItem>();
        foreach (var name in new[] { "a", "b" })
        {
            var file = await bench.Server.PutAsync($"Pharma/{name}.plakette", Samples.Template(name), bench.Greta);
            await bench.MoveAsync(bench.Greta, file.Id, "approval");
            var draft = (await bench.Service.FileAsync(bench.System, file.Id)).Draft!;
            items.Add(new StepChangeItem(file.Id, draft.RevisionId, draft.Step.Id));
        }
        return (workflow.Steps.Single(s => s.Status == ApprovalStatus.Published).Id, [.. items], workflow.Version);
    }

    [DbTheory]
    public async Task One_password_signs_several_files_and_each_carries_its_own_signature(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (released, items, workflowVersion) = await PrepareAsync(bench);
        var frank = await bench.Server.SignInAsync("frank");
        Assert.Equal("password", (string)(await frank.GetAsync("/me/confirmation").Ok())["method"]!);
        await frank.PostAsync("/approval/changes", new { items, to = released, workflowVersion }).Fails(ApprovalErrors.SignatureRequired);
        await frank.PostAsync("/approval/changes", new { items, to = released, workflowVersion, password = "falsch" }).Fails(ApprovalErrors.SignatureFailed);
        await frank.GetAsync("/me").Ok(); // die Sitzung bleibt
        Assert.Contains((await (await bench.Server.SignInAsync()).GetAsync("/audit?filter.area=approval").Ok())["items"]!.AsArray(), a => (string)a!["action"]! == "approval.signatureFailed" && (string)a["result"]! != "success");

        var done = await frank.PostAsync("/approval/changes", new { items, to = released, workflowVersion, password = SetzereiFixture.Password, comment = "Geprüft" }).Ok();
        Assert.All(done["results"]!.AsArray(), r => Assert.True((bool)r!["ok"]!));
        foreach (var item in items)
        {
            var signature = (await bench.Service.FileAsync(bench.Greta, item.FileId)).History[0].Signature!;
            Assert.Equal(("Frank", "password", "Ich habe Text und Codes geprüft."), (signature.By.Name, signature.Method, signature.Meaning));
            Assert.Equal((await bench.FileAsync(item.FileId)).ContentSha256, signature.ContentSha256);
        }
        // Ein API-Zugang kann nicht unterschreiben.
        await bench.Service.ChangeAsync(bench.System, new StepChangeInput { Items = items, To = released, WorkflowVersion = workflowVersion }).Throws(ApprovalErrors.PersonRequired);
    }

    [DbTheory]
    public async Task Only_the_statement_that_was_shown_can_be_signed(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (released, items, workflowVersion) = await PrepareAsync(bench);
        var frank = await bench.Server.SignInAsync("frank");
        var shown = (await frank.GetAsync($"/approval/files/{items[0].FileId}").Ok())["draft"]!;
        Assert.Equal(workflowVersion, (int)shown["workflow"]!["version"]!);
        await frank.PostAsync("/approval/changes", new { items, to = released, password = SetzereiFixture.Password }).Fails(CommonErrors.Invalid);

        var id = (string)shown["workflow"]!["id"]!;
        var workflow = await bench.Workflows.GetAsync(bench.System, id);
        await bench.Workflows.UpdateAsync(bench.System, id, new WorkflowInput
        {
            Steps = new Optional<IReadOnlyList<WorkflowStep>?>([.. workflow.Steps.Select(s => s.Signature ? s with { Meaning = "Ich hafte für alles." } : s)], true),
        }, workflow.Version);
        // Auch ein falsches Kennwort ändert daran nichts: Geprüft wird vor der Anmeldung.
        await frank.PostAsync("/approval/changes", new { items, to = released, workflowVersion, password = "falsch" }).Fails(ApprovalErrors.WorkflowChanged);
        await frank.PostAsync("/approval/changes", new { items, to = released, workflowVersion, password = SetzereiFixture.Password }).Fails(ApprovalErrors.WorkflowChanged);
        Assert.Equal("approval", await bench.StepAsync(items[0].FileId));

        shown = (await frank.GetAsync($"/approval/files/{items[0].FileId}").Ok())["draft"]!;
        Assert.Equal("Ich hafte für alles.", (string)shown["transitions"]!.AsArray().Single(t => (string)t!["to"]! == released)!["meaning"]!);
        await frank.PostAsync("/approval/changes", new { items, to = released, workflowVersion = (int)shown["workflow"]!["version"]!, password = SetzereiFixture.Password }).Ok();
        Assert.Equal("Ich hafte für alles.", (await bench.Service.FileAsync(bench.System, items[1].FileId)).History[0].Signature!.Meaning);
    }

    [DbTheory]
    public async Task A_directory_account_signs_with_its_directory_password(DatabaseKind kind)
    {
        await using var directory = DirectoryTests.ActiveDirectory();
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (released, items, workflowVersion) = await PrepareAsync(bench);
        var admin = await bench.Server.SignInAsync();
        await admin.PostAsync("/providers", DirectoryTests.Active(directory, new { id = "firma" })).Ok(HttpStatusCode.Created);
        var anna = bench.Server.Anonymous();
        await anna.PostAsync("/session", new { userName = "anna", password = "annas-kennwort", provider = "firma" }).Ok();
        await ApproverAsync(bench, admin, anna);
        Assert.Equal("password", (string)(await anna.GetAsync("/me/confirmation").Ok())["method"]!);
        await anna.PostAsync("/approval/changes", new { items, to = released, workflowVersion, password = SetzereiFixture.Password }).Fails(ApprovalErrors.SignatureFailed);
        await anna.PostAsync("/approval/changes", new { items, to = released, workflowVersion, password = "annas-kennwort" }).Ok();
        Assert.Equal("released", await bench.StepAsync(items[0].FileId, released: true));
    }

    [DbTheory]
    public async Task An_openid_account_signs_by_signing_in_at_the_provider_again(DatabaseKind kind)
    {
        await using var provider = await OidcTestServer.StartAsync();
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (released, items, workflowVersion) = await PrepareAsync(bench);
        var admin = await bench.Server.SignInAsync();
        await admin.PostAsync("/providers", OidcTests.Input(provider)).Ok(HttpStatusCode.Created);
        var erika = bench.Server.Anonymous();
        await OidcTests.SignInAsync(erika, provider);
        await ApproverAsync(bench, admin, erika);
        Assert.Equal("redirect", (string)(await erika.GetAsync("/me/confirmation").Ok())["method"]!);
        var refused = await erika.PostAsync("/approval/changes", new { items, to = released, workflowVersion }).Fails(ApprovalErrors.SignatureRequired);
        Assert.Equal("redirect", (string)refused["error"]!["args"]!["method"]!);

        async Task<string> Confirm()
        {
            var start = await erika.GetAsync("/me/confirmation/start");
            Assert.Contains("prompt=login", start.Headers["Location"]);
            return (await erika.GetAsync("~" + provider.Authorize(start.Headers["Location"]), ("Sec-Fetch-Site", "cross-site")).Ok()).Text;
        }

        // Eine andere Person oder eine alte Anmeldung zählt nicht, und die Sitzung bleibt, wie sie ist.
        provider.Claims["sub"] = "u-2";
        Assert.Contains("confirmed.html?error=security.otherIdentity", await Confirm());
        provider.Claims["sub"] = "u-1";
        provider.Claims["auth_time"] = DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeSeconds();
        Assert.Contains("confirmed.html?error=security.externalSignInFailed", await Confirm());
        await erika.PostAsync("/approval/changes", new { items, to = released, workflowVersion }).Fails(ApprovalErrors.SignatureRequired);
        Assert.Equal("Erika Muster", (string)(await erika.GetAsync("/me").Ok())["displayName"]!);

        provider.Claims["auth_time"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var page = await Confirm();
        Assert.Contains("confirmed.html", page);
        Assert.DoesNotContain("error=", page);
        await erika.PostAsync("/approval/changes", new { items = new[] { items[0] }, to = released, workflowVersion }).Ok();
        Assert.Equal("provider", (await bench.Service.FileAsync(bench.System, items[0].FileId)).History[0].Signature!.Method);
        await erika.PostAsync("/approval/changes", new { items = new[] { items[1] }, to = released, workflowVersion }).Fails(ApprovalErrors.SignatureRequired); // jede Bestätigung gilt einmal

        // Nach fünf Minuten ist sie verfallen.
        await Confirm();
        bench.Server.Time.Advance(TimeSpan.FromMinutes(6));
        var late = await erika.PostAsync("/approval/changes", new { items = new[] { items[1] }, to = released, workflowVersion });
        Assert.Equal(HttpStatusCode.Forbidden, late.Status);
        Assert.Equal("approval", await bench.StepAsync(items[1].FileId));
    }

    [DbTheory]
    public async Task A_shared_station_cannot_approve_or_sign(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (released, items, workflowVersion) = await PrepareAsync(bench);
        var admin = await bench.Server.SignInAsync();
        var station = (string)(await admin.PostAsync("/webapps/stations", new { name = "Packtisch" }).Ok(HttpStatusCode.Created))["id"]!;
        var device = bench.Server.Anonymous();
        await device.PostAsync("/webapps/station/pair", new { code = (string)(await admin.PostAsync($"/webapps/stations/{station}/pairing").Ok())["code"]! }).Ok();
        await device.PostAsync("/webapps/station/session", new { userName = "frank", password = SetzereiFixture.Password }).Ok();
        Assert.Equal("webapps", (string)(await device.GetAsync("/me").Ok())["session"]!["purpose"]!);

        // Auch mit dem richtigen Kennwort nicht: Am Packtisch sieht niemand, was er unterschreibt, und das Gerät gehört allen.
        await device.PostAsync("/approval/changes", new { items, to = released, workflowVersion, password = SetzereiFixture.Password }).Fails(SecurityErrors.LimitedSession);
        foreach (var path in new[] { "/me/confirmation", "/me/confirmation/start", "/approval/tasks", $"/approval/files/{items[0].FileId}" }) await device.GetAsync(path).Fails(SecurityErrors.LimitedSession);
        Assert.Equal("approval", await bench.StepAsync(items[0].FileId));
        await (await bench.Server.SignInAsync("frank")).PostAsync("/approval/changes", new { items, to = released, workflowVersion, password = SetzereiFixture.Password }).Ok();
    }

    [DbTheory]
    public async Task Signing_is_no_way_to_try_passwords(DatabaseKind kind)
    {
        await using var directory = DirectoryTests.ActiveDirectory();
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (released, items, workflowVersion) = await PrepareAsync(bench);
        object With(string password) => new { items, to = released, workflowVersion, password };

        // Eigenes Kennwort: nach zehn Versuchen hilft auch das richtige nicht mehr, hier und bei der Anmeldung; anderswo schon.
        var thief = await bench.Server.SignInAsync("frank", address: "10.0.0.7");
        for (var i = 0; i < 10; i++) await thief.PostAsync("/approval/changes", With($"falsch{i}")).Fails(ApprovalErrors.SignatureFailed);
        await thief.PostAsync("/approval/changes", With(SetzereiFixture.Password)).Fails(CommonErrors.TooManyRequests);
        await bench.Server.Anonymous("10.0.0.7").PostAsync("/session", new { userName = "frank", password = SetzereiFixture.Password }).Fails(SecurityErrors.InvalidCredentials);
        Assert.Equal("approval", await bench.StepAsync(items[0].FileId));

        // Verzeichniskonto: Setzerei fragt das Verzeichnis nicht beliebig oft.
        var admin = await bench.Server.SignInAsync();
        await admin.PostAsync("/providers", DirectoryTests.Active(directory, new { id = "firma" })).Ok(HttpStatusCode.Created);
        var anna = bench.Server.Anonymous("10.0.0.9");
        await anna.PostAsync("/session", new { userName = "anna", password = "annas-kennwort", provider = "firma" }).Ok();
        await ApproverAsync(bench, admin, anna);
        for (var i = 0; i < 20; i++) await anna.PostAsync("/approval/changes", With($"falsch{i}")).Fails(ApprovalErrors.SignatureFailed);
        await anna.PostAsync("/approval/changes", With("annas-kennwort")).Fails(CommonErrors.TooManyRequests);
        bench.Server.Time.Advance(TimeSpan.FromMinutes(1.1));
        await anna.PostAsync("/approval/changes", With("annas-kennwort")).Ok();
    }

    private static async Task ApproverAsync(ApprovalBench bench, TestClient admin, TestClient user)
    {
        var id = (string)(await user.GetAsync("/me").Ok())["id"]!;
        await admin.PostAsync($"/roles/{await bench.Server.BuiltInRoleAsync(BuiltInRoles.Approver)}/members", new { members = new[] { new { kind = "user", id } } }).Ok();
    }
}
