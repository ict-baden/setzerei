// SPDX-License-Identifier: MIT
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Demo;

/// <summary>
/// Freigaben in Produktion, Qualitätssicherung und Kennzeichnung: ein eigener Ablauf mit Unterschrift, wartende, zurückgegebene, freigegebene und
/// vorgemerkte Fassungen. Versand und Lager kommen weiter ohne aus.
/// </summary>
public sealed class ApprovalDemo : IDemoSeeder
{
    /// <inheritdoc/>
    public int Order => 200;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var workflows = context.Get<WorkflowService>();
        var all = (await workflows.ListAsync(context.System, new ListQuery(), ct: ct)).Items;
        WorkflowItem BuiltIn(string key) => all.Single(w => w.NameKey == BuiltInWorkflows.TextPrefix + key);
        var signed = await SignedAsync(context, workflows, BuiltIn(BuiltInWorkflows.Review), ct);

        var tree = (await context.Get<FolderService>().TreeAsync(context.System, ct)).Items.ToDictionary(f => f.Path, f => f.Id, StringComparer.Ordinal);
        var anna = await context.AsAsync(DemoAccounts.Administrator, ct);
        foreach (var (folder, workflow) in new[] { ("Produktion", BuiltIn(BuiltInWorkflows.Simple).Id), ("Produktion/Qualitätssicherung", signed.Id), ("Kennzeichnung", BuiltIn(BuiltInWorkflows.Withdrawal).Id) })
        {
            await context.Get<FolderWorkflowService>().SetAsync(anna, tree[folder], new FolderWorkflowInput { Mode = FolderWorkflowMode.Own, WorkflowId = workflow, Comment = "Vorgabe der Qualitätssicherung" }, ct);
        }

        var greta = await context.AsAsync(DemoAccounts.Designer, ct);
        var frank = await context.AsAsync(DemoAccounts.Approver, ct);

        // Schon durch: eine neue Fassung, die gedruckt wird.
        var serial = await PutAsync("Produktion/Seriennummer.plakette", LibraryDemo.Serial(9), "Strichcode höher, damit der Handscanner ihn sicher liest");
        await GoAsync(greta, serial, "submit", null);
        await GoAsync(frank, serial, "approve", "Am Band geprüft, liest beim ersten Versuch.");

        // Wartet auf den Freigeber, einmal mit Vorgänger, einmal zum ersten Mal.
        var plate = await PutAsync("Produktion/Typenschild.plakette", LibraryDemo.TypePlate(origin: true), "Herkunftsangabe ergänzt");
        await GoAsync(greta, plate, "submit", "Herkunft steht jetzt unter dem Firmennamen. Bitte bis Freitag, dann beginnt die neue Charge.");
        var carton = await PutAsync("Produktion/Baugruppe Karton.plakette", Carton(), "Karton für die neue Baugruppe NF-220");
        await GoAsync(greta, carton, "submit", "Neu für die Baugruppe NF-220, Maße mit dem Versand abgestimmt.");

        // Zurückgegeben, mit dem, was zu ändern ist.
        var price = await PutAsync("Kennzeichnung/Regalpreis.plakette", LibraryDemo.Price(6.5), "Preis kleiner, damit lange Namen passen");
        await GoAsync(greta, price, "submit", null);
        await GoAsync(frank, price, "return", "Der Preis ist aus zwei Metern nicht mehr zu lesen. Bitte wieder mindestens 8 mm hoch.");

        // Gilt ab dem nächsten Montag und läuft vier Wochen später aus.
        var promotion = await PutAsync("Kennzeichnung/Aktionspreis.plakette", Promotion(), "Für die Aktionswochen");
        await GoAsync(greta, promotion, "submit", "Gilt nur für die Aktionswochen.");
        var zone = (await context.Get<ISettings>().GetAsync<GeneralSettings>(ct)).Zone();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(context.Get<Clock>().Now, zone).DateTime);
        var monday = today.AddDays(((int)DayOfWeek.Monday - (int)today.DayOfWeek + 6) % 7 + 1);
        await GoAsync(frank, promotion, "approve", "In Ordnung, bitte erst zum Aktionsstart.", At(monday, 6), At(monday.AddDays(28), 20));

        // Schon geprüft; der Freigeber unterschreibt.
        var blocked = await PutAsync("Produktion/Qualitätssicherung/Sperretikett.plakette", Blocked(), "Rahmen und Prüfernummer nach der letzten Begehung");
        await GoAsync(greta, blocked, "submitReview", null);
        await GoAsync(anna, blocked, "reviewed", "Text entspricht der Arbeitsanweisung.");

        DateTimeOffset At(DateOnly day, int hour)
        {
            var local = day.ToDateTime(new TimeOnly(hour, 0));
            return new DateTimeOffset(local, zone.GetUtcOffset(local));
        }

        async Task<string> PutAsync(string path, byte[] content, string comment)
        {
            var slash = path.LastIndexOf('/');
            return (await context.Get<FileService>().UploadAsync(greta, new UploadInput { Path = path[..slash], Name = path[(slash + 1)..], Content = content, Comment = comment, Conflict = UploadConflict.Revision }, ct)).File.Id;
        }

        async Task GoAsync(IAccess who, string fileId, string action, string? comment, DateTimeOffset? at = null, DateTimeOffset? until = null)
        {
            var service = context.Get<ApprovalService>();
            var draft = (await service.FileAsync(who, fileId, ct)).Draft!;
            var option = draft.Transitions.Single(t => t.NameKey == BuiltInWorkflows.TextPrefix + "go." + action);
            var result = await service.ChangeAsync(who, new StepChangeInput
            {
                Items = [new StepChangeItem(fileId, draft.RevisionId, draft.Step.Id)], To = option.To, WorkflowVersion = draft.Workflow.Version, Comment = comment, DueAt = at, Follow = until is { } end ? [new StepChangeFollow(option.Follow[0].To, end)] : [],
            }, null, ct);
            if (result.Results[0].Error is { } error) throw new InvalidOperationException($"Beispiel zur Freigabe gescheitert: {error.Code} {error.Key}");
        }
    }

    /// <summary>Prüfung und Freigabe mit Unterschrift und fester Benachrichtigung.</summary>
    private static async Task<WorkflowItem> SignedAsync(DemoContext context, WorkflowService workflows, WorkflowItem source, CancellationToken ct)
    {
        var copy = await workflows.CopyAsync(context.System, source.Id, "Freigabe mit Unterschrift", ct);
        return await workflows.UpdateAsync(context.System, copy.Id, new WorkflowInput
        {
            Description = new Optional<string?>("Für alles, was die Qualitätssicherung verantwortet. Wer freigibt, unterschreibt.", true),
            Steps = new Optional<IReadOnlyList<WorkflowStep>?>([.. copy.Steps.Select(s => s.Status switch
            {
                ApprovalStatus.Published => s with { Signature = true, Meaning = "Ich habe Text, Codes und Maße geprüft und gebe das Etikett frei.", Notify = StepNotification.List, Recipients = [new MailRecipient { GroupId = context.GroupIds["Qualität"] }] },
                _ => s,
            })], true),
        }, copy.Version, ct);
    }

    private static byte[] Carton() => LibraryDemo.Label("Karton", 100, 70, [LibraryDemo.Ask("Baugruppe", "Baugruppe", "NF-220 S", true), LibraryDemo.Ask("Charge", "Charge", "2611-04", true), LibraryDemo.Ask("Menge", "Stück im Karton", "12")],
        LibraryDemo.Text(5, 4, "Baugruppe", 2.8), LibraryDemo.Text(5, 9, "{Baugruppe}", 9, true), LibraryDemo.Line(0, 22, 100, 0.6), LibraryDemo.Text(5, 26, "Charge", 2.8), LibraryDemo.Text(5, 31, "{Charge}", 6, true),
        LibraryDemo.Text(45, 26, "Menge", 2.8), LibraryDemo.Text(45, 31, "{Menge} Stück", 6, true), LibraryDemo.Matrix(74, 25, "{Baugruppe}|{Charge}", 5), LibraryDemo.Code(6, 45, "{Charge}", 15, 3));

    private static byte[] Promotion() => LibraryDemo.Label("Aktionspreis", 70, 50, [LibraryDemo.Ask("Bezeichnung", "Bezeichnung", "Schraubendreher-Satz, 6-teilig"), LibraryDemo.Ask("Preis", "Aktionspreis in EUR", "19,90", true)],
        LibraryDemo.Box(1, 1, 68, 48, 0.8), LibraryDemo.Text(5, 5, "Aktion", 7, true), LibraryDemo.Text(5, 16, "{Bezeichnung}", 3.4), LibraryDemo.Text(5, 23, "{Preis} EUR", 11, true), LibraryDemo.Text(5, 40, "Nur solange der Vorrat reicht", 2.8));

    private static byte[] Blocked() => LibraryDemo.Label("Sperretikett", 100, 60, [LibraryDemo.Ask("Grund", "Grund der Sperre", "Maß außerhalb der Toleranz", true), LibraryDemo.Ask("Prüfer", "Prüfernummer", "QS-07", true)],
        LibraryDemo.Box(1, 1, 98, 58, 2), LibraryDemo.Text(8, 7, "Gesperrt", 13, true), LibraryDemo.Text(8, 26, "Nicht verwenden, nicht versenden", 4), LibraryDemo.Text(8, 35, "{Grund}", 4.5, true), LibraryDemo.Text(8, 46, "Prüfer {Prüfer}", 4));
}
