// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Tests.Library;
using Setzerei.Tests.Operations;

namespace Setzerei.Tests.Approval;

/// <summary>Wer nach einem Wechsel eine Mail bekommt und was darin steht.</summary>
public sealed class NotificationTests
{
    /// <summary>Neue Mails seit dem letzten Aufruf, sobald die erwarteten Empfänger alle da sind.</summary>
    private static async Task<List<(string To, MimeMessage Mail)>> NextAsync(FakeSmtp smtp, int seen, params string[] expected)
    {
        await MailTests.UntilAsync(() => smtp.Received.Count >= seen + expected.Length);
        var fresh = smtp.Received.Skip(seen).Select(m => (m.Item1, m.Item2)).ToList();
        Assert.Equal(expected.Select(e => e + "@example.com").Order(), fresh.Select(m => m.Item1).Order());
        return fresh;
    }

    [DbTheory]
    public async Task The_next_in_line_are_told_and_the_author_learns_the_outcome(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await using var smtp = new FakeSmtp();
        await MailTests.ConfigureAsync(bench.Server, smtp);
        await bench.FolderAsync("Aktion", BuiltInWorkflows.Withdrawal);
        var file = await bench.Server.PutAsync("Aktion/Preis.plakette", Samples.Template("Neu"), bench.Greta);

        // Beide Freigeber, nicht aber Prüfer, Bediener oder wer selbst eingereicht hat
        await bench.MoveAsync(bench.Greta, file.Id, "approval", "Bitte bis Freitag");
        var waiting = await NextAsync(smtp, 0, "frank", "fiona");
        Assert.All(waiting, m => Assert.Contains("Preis.plakette", m.Mail.Subject));
        Assert.Contains("Greta", waiting[0].Mail.TextBody);
        Assert.Contains("Aktion/Preis.plakette (1.0)", waiting[0].Mail.TextBody);
        Assert.Contains("Bitte bis Freitag", waiting[0].Mail.TextBody);

        await bench.MoveAsync(bench.Frank, file.Id, "draft", "Preis fehlt");
        Assert.Contains("Preis fehlt", (await NextAsync(smtp, 2, "greta"))[0].Mail.TextBody);
        await bench.MoveAsync(bench.Greta, file.Id, "approval", null);
        await NextAsync(smtp, 3, "frank", "fiona");
        await bench.MoveAsync(bench.Fiona, file.Id, "released", null);
        var released = (await NextAsync(smtp, 5, "greta"))[0].Mail;
        Assert.DoesNotContain("{", released.TextBody + released.Subject);
        await bench.MoveAsync(bench.Frank, file.Id, "withdrawn", "Aktion beendet", released: true);
        Assert.Contains("Aktion beendet", (await NextAsync(smtp, 6, "greta"))[0].Mail.TextBody);
    }

    [DbTheory]
    public async Task Several_files_make_one_mail_per_person_with_only_their_files(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await bench.FolderAsync("Aktion");
        var own = await bench.PersonAsync("nora", BuiltInRoles.Approver, BuiltInRoles.Designer);
        var files = new[]
        {
            await bench.Server.PutAsync("Aktion/a.plakette", Samples.Template("A"), bench.Greta), await bench.Server.PutAsync("Aktion/b.plakette", Samples.Template("B"), bench.Greta),
            await bench.Server.PutAsync("Aktion/c.plakette", Samples.Template("C"), await bench.AccessAsync(own.Actor.Id!)),
        };
        await using var smtp = new FakeSmtp();
        await MailTests.ConfigureAsync(bench.Server, smtp);
        var states = new List<RevisionApproval>();
        foreach (var file in files) states.Add((await bench.Service.FileAsync(bench.System, file.Id)).Draft!);
        var result = await bench.Service.ChangeAsync(bench.System, new StepChangeInput
        {
            Items = [.. files.Zip(states, (f, s) => new StepChangeItem(f.Id, s.RevisionId, s.Step.Id))], To = states[0].Steps.Single(s => s.NameKey == "approval.builtIn.step.approval").Id,
        }, null);
        Assert.All(result.Results, r => Assert.True(r.Ok));

        // Nora hat c selbst gestaltet und darf darüber nicht entscheiden
        var mails = await NextAsync(smtp, 0, "frank", "fiona", "nora");
        var nora = mails.Single(m => m.To.StartsWith("nora", StringComparison.Ordinal)).Mail.TextBody;
        var frank = mails.Single(m => m.To.StartsWith("frank", StringComparison.Ordinal)).Mail;
        Assert.Contains("Aktion/a.plakette", nora);
        Assert.DoesNotContain("Aktion/c.plakette", nora);
        Assert.Contains("Aktion/c.plakette", frank.TextBody);
        Assert.Contains("3", frank.Subject);
    }

    [DbTheory]
    public async Task A_step_can_tell_a_fixed_list_someone_chosen_or_nobody(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        await using var smtp = new FakeSmtp();
        await MailTests.ConfigureAsync(bench.Server, smtp);
        var (_, workflow) = await bench.FolderAsync("Aktion");
        WorkflowStep Change(WorkflowStep s) => s.NameKey switch
        {
            "approval.builtIn.step.approval" => s with { RecipientsOpen = true, Notify = StepNotification.None },
            "approval.builtIn.step.released" => s with { Notify = StepNotification.List, Recipients = [new MailRecipient { UserId = bench.Olga.Actor.Id }, new MailRecipient { UserId = bench.Pavel.Actor.Id }] },
            _ => s,
        };
        var changed = await bench.Workflows.UpdateAsync(bench.System, workflow.Id, new WorkflowInput
        {
            Steps = new Optional<IReadOnlyList<WorkflowStep>?>([.. workflow.Steps.Select(Change)], true), Transitions = new Optional<IReadOnlyList<WorkflowTransition>?>(workflow.Transitions, true),
        }, workflow.Version);
        Assert.Equal(["Olga", "Pavel"], changed.RecipientNames.Values.Order());

        var file = await bench.Server.PutAsync("Aktion/a.plakette", Samples.Template("A"), bench.Greta);
        await bench.MoveAsync(bench.Greta, file.Id, "approval", change: i => i with { Recipients = [new MailRecipient { UserId = bench.Fiona.Actor.Id }] });
        await NextAsync(smtp, 0, "fiona");
        await bench.MoveAsync(bench.Frank, file.Id, "draft");
        await NextAsync(smtp, 1, "greta");
        await bench.MoveAsync(bench.Greta, file.Id, "approval"); // ohne Wahl gilt die Einstellung: niemand
        await bench.MoveAsync(bench.Frank, file.Id, "released");
        await NextAsync(smtp, 2, "olga", "pavel");

        // Freie Empfänger nur dort, wo der Schritt es erlaubt: Sonst könnte jeder den Server Mails an Fremde schicken lassen.
        var next = await bench.Server.PutAsync("Aktion/b.plakette", Samples.Template("B"), bench.Greta);
        await bench.MoveAsync(bench.Greta, next.Id, "approval");
        await bench.MoveAsync(bench.Frank, next.Id, "released", change: i => i with { Recipients = [new MailRecipient { Address = "fremd@example.net" }] }).Throws(CommonErrors.Invalid);
    }

    [DbTheory]
    public async Task Recipients_chosen_for_a_planned_change_get_the_mail_when_it_happens(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind);
        var (_, workflow) = await bench.FolderAsync("Aktion", BuiltInWorkflows.Withdrawal);
        await bench.Workflows.UpdateAsync(bench.System, workflow.Id, new WorkflowInput
        {
            Steps = new Optional<IReadOnlyList<WorkflowStep>?>([.. workflow.Steps.Select(s => s.Status == ApprovalStatus.Published ? s with { RecipientsOpen = true } : s)], true),
            Transitions = new Optional<IReadOnlyList<WorkflowTransition>?>(workflow.Transitions, true),
        }, workflow.Version);
        var file = await bench.Server.PutAsync("Aktion/a.plakette", Samples.Template("A"), bench.Greta);
        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        await using var smtp = new FakeSmtp();
        await MailTests.ConfigureAsync(bench.Server, smtp);
        await bench.MoveAsync(bench.Frank, file.Id, "released", change: i => i with { DueAt = bench.Server.Time.GetUtcNow().AddHours(2), Recipients = [new MailRecipient { UserId = bench.Olga.Actor.Id }] });
        Assert.Empty(smtp.Received);
        bench.Server.Time.Advance(TimeSpan.FromHours(3));
        await bench.Service.RunDueAsync();
        await NextAsync(smtp, 0, "olga");
    }

    [Fact]
    public async Task A_mail_that_cannot_be_written_does_not_stop_the_change()
    {
        await using var bench = await ApprovalBench.StartAsync(services: s => s.AddSingleton<IMailQueue, BrokenQueue>());
        await bench.FolderAsync("Aktion");
        var file = await bench.Server.PutAsync("Aktion/a.plakette", Samples.Template("A"), bench.Greta);
        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        Assert.Equal("approval", await bench.StepAsync(file.Id));
    }

    private sealed class BrokenQueue : IMailQueue
    {
        public Task<bool> IsConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);

        public Task<string> EnqueueAsync(DbTx tx, MailMessage message) => throw new InvalidOperationException("kaputt");
    }
}
