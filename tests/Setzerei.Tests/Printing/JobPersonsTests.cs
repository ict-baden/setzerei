// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Tests.History;

namespace Setzerei.Tests.Printing;

/// <summary>Personen an Druckaufträgen: Es gilt dieselbe Einstellung wie im Verlauf.</summary>
public sealed class JobPersonsTests
{
    [DbTheory]
    public async Task The_print_jobs_keep_names_to_themselves_like_the_history(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        await HistoryTests.SetAsync(print.Server, "history.recording", v => v["personNames"] = "nobody");
        var lena = await PrintServiceTests.RoleAccessAsync(print, "lena", BuiltInRoles.Operator);
        var done = await print.Service.SubmitAsync(lena, print.Request() with { OnBehalfOf = "Pia Pack" });
        await print.UntilAsync(done.Id, PrintJobState.Printed);
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var open = await print.Service.SubmitAsync(lena, print.Request() with { OnBehalfOf = "Pia Pack" });
        await print.Service.ControlAsync(lena, open.Id, PrintJobAction.Hold);

        // Wer alle Aufträge sieht, sieht deshalb noch keine Namen: nicht in Liste, Einzelheiten und Ablauf, nicht über Filter und Suche.
        var viewer = await HistoryTests.OperatorAsync(print.Server, null, PrinterRight.See, Permissions.HistoryViewAll);
        var list = await viewer.GetAsync("/print/jobs").Ok();
        Assert.Equal(2, list["items"]!.AsArray().Count);
        Assert.All(list["items"]!.AsArray(), j => Assert.True((bool)j!["job"]!["personHidden"]!));
        foreach (var text in new[] { list.Text, (await viewer.GetAsync($"/print/jobs/{done.Id}").Ok()).Text, (await viewer.GetAsync($"/print/jobs/{open.Id}").Ok()).Text })
        {
            Assert.DoesNotContain("lena", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(lena.Actor.Id!, text, StringComparison.Ordinal);
            Assert.DoesNotContain("Pia Pack", text, StringComparison.Ordinal);
        }
        Assert.Equal(0, await CountAsync(viewer, $"filter.createdById={lena.Actor.Id}"));
        Assert.Equal(0, await CountAsync(viewer, "q=lena"));
        Assert.Equal(0, await CountAsync(viewer, "q=pia"));

        // Wer die Warteschlange betreut, muss bei offenen Aufträgen nachfragen können.
        var foreman = await HistoryTests.OperatorAsync(print.Server, null, PrinterRight.Jobs, Permissions.HistoryViewAll);
        Assert.Contains("Name lena", (await foreman.GetAsync($"/print/jobs/{open.Id}").Ok()).Text, StringComparison.Ordinal);
        Assert.Contains("Pia Pack", (await foreman.PostAsync($"/print/jobs/{open.Id}/control", new { action = "release" }).Ok()).Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Name lena", (await foreman.GetAsync($"/print/jobs/{done.Id}").Ok()).Text, StringComparison.Ordinal);
        Assert.Equal((1, 1, 1), (await CountAsync(foreman, $"filter.createdById={lena.Actor.Id}"), await CountAsync(foreman, "q=lena"), await CountAsync(foreman, "q=pia")));

        // Den eigenen Namen sieht jeder, und mit der passenden Einstellung sieht man alle.
        Assert.Equal("Name lena", (await print.Service.GetAsync(lena, done.Id)).CreatedBy.Name);
        await HistoryTests.SetAsync(print.Server, "history.recording", v => v["personNames"] = "everyone");
        Assert.Contains("Pia Pack", (await viewer.GetAsync($"/print/jobs/{done.Id}").Ok()).Text, StringComparison.Ordinal);
        Assert.Equal(2, await CountAsync(viewer, $"filter.createdById={lena.Actor.Id}"));

        static async Task<int> CountAsync(TestClient client, string query) => (await client.GetAsync("/print/jobs?" + query).Ok())["items"]!.AsArray().Count;
    }

    [DbTheory]
    public async Task Names_leave_the_print_jobs_together_with_the_history(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        await HistoryTests.SetAsync(print.Server, "history.recording", v => (v["personNames"], v["anonymizeAfterDays"]) = ("everyone", 30));
        var lena = await PrintServiceTests.RoleAccessAsync(print, "lena", BuiltInRoles.Operator);
        var done = await print.Service.SubmitAsync(lena, print.Request() with { OnBehalfOf = "Pia Pack" });
        await print.UntilAsync(done.Id, PrintJobState.Printed);
        var server = await print.PrintAsync();
        await print.UntilAsync(server.Id, PrintJobState.Printed);
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var canceled = await print.Service.SubmitAsync(lena, print.Request());
        await print.Service.ControlAsync(lena, canceled.Id, PrintJobAction.Cancel);
        var open = await print.Service.SubmitAsync(lena, print.Request());

        await print.Server.Get<Retention>().RunAsync(default);
        Assert.Equal(3, await NamedAsync());
        await print.Server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE print_jobs SET created_at = created_at - @days", new { days = (long)TimeSpan.FromDays(40).TotalMilliseconds }));
        await print.Server.Get<Retention>().RunAsync(default);
        Assert.Equal(1, await NamedAsync()); // der offene Auftrag
        Assert.Equal("Name lena", (await print.Service.GetAsync(print.System, open.Id)).CreatedBy.Name);
        var old = await print.Queues.GetAsync(print.System, canceled.Id);
        Assert.Equal(("", null, false), (old.Item.Job.CreatedBy.Name, old.Item.Job.CreatedBy.Id, old.Item.Job.PersonHidden));
        Assert.All(old.Events, e => Assert.True(string.IsNullOrEmpty(e.Actor?.Name)));
        Assert.NotEqual("", (await print.Service.GetAsync(print.System, server.Id)).CreatedBy.Name);

        // Wird gar nicht festgehalten, wer druckt, nennt der fertige Auftrag ihn niemandem und vergisst ihn nach einem Tag.
        await print.Server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE print_jobs SET created_at = created_at + @days", new { days = (long)TimeSpan.FromDays(40).TotalMilliseconds }));
        await HistoryTests.SetAsync(print.Server, "history.recording", v => v["recordPersons"] = false);
        await print.Service.ControlAsync(lena, open.Id, PrintJobAction.Cancel);
        var viewer = await HistoryTests.OperatorAsync(print.Server, null, PrinterRight.Jobs, Permissions.HistoryViewAll);
        Assert.DoesNotContain("Name lena", (await viewer.GetAsync($"/print/jobs/{open.Id}").Ok()).Text, StringComparison.Ordinal);
        await print.Server.Get<Retention>().RunAsync(default);
        Assert.Equal(1, await NamedAsync());
        await print.Server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE print_jobs SET changed_at = changed_at - @days", new { days = (long)TimeSpan.FromDays(2).TotalMilliseconds }));
        await print.Server.Get<Retention>().RunAsync(default);
        Assert.Equal(0, await NamedAsync());

        Task<int> NamedAsync() => print.Server.Db.ReadAsync(r => r.ScalarAsync<int>("SELECT COUNT(*) FROM print_jobs WHERE created_by_id IS NOT NULL OR on_behalf_of IS NOT NULL OR created_by LIKE '%lena%'"));
    }
}
