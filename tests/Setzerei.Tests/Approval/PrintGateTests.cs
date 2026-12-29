// SPDX-License-Identifier: MIT
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Library;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Tests.History;
using Setzerei.Tests.Library;
using Setzerei.Tests.Printing;

namespace Setzerei.Tests.Approval;

/// <summary>Ohne Freigabe kommt nichts aus dem Drucker, gleich auf welchem Weg.</summary>
public sealed class PrintGateTests
{
    [DbTheory]
    public async Task Nothing_unapproved_is_printed_over_any_way(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind, s => s.AddSingleton(PrintServer.FastTimes));
        await using var device = PrinterSimulator.Start("Lager");
        await bench.Server.Get<PrinterService>().CreateAsync(bench.System, new PrinterInput { Name = "Lager", Connection = PrinterConnection.Network, Address = new Optional<string?>(device.Address, true), Language = PrinterLanguage.Zpl, Dpi = 203 });
        await bench.FolderAsync("Versand", BuiltInWorkflows.Withdrawal);
        var admin = await bench.Server.SignInAsync();
        var file = await bench.Server.PutAsync("Versand/Schild.plakette", Samples.Template("Entwurf"), bench.Greta);
        Task<Answer> Send(string way, string? revision = null) => admin.PostAsync(way, new { template = "Versand/Schild", printer = "Lager", revision });
        Task<Answer> Print(string? revision = null) => Send("/print/jobs?wait=20", revision);

        // Weder ohne Angabe noch über „neueste“ oder die Nummer, auch nicht mit allen Rechten.
        await Print().Fails(ApprovalErrors.NotReleased);
        await Print("latest").Fails(ApprovalErrors.NotReleased);
        await Print(file.Revision).Fails(ApprovalErrors.NotReleased);
        await Print(file.RevisionId).Fails(ApprovalErrors.NotReleased);
        // Die Vorschau als Bild ist erlaubt, fertige Druckdaten gibt es nicht.
        await admin.PostAsync($"/library/files/{file.Id}/preview", new { values = new { } }).Ok();
        await Send("/print/pdf", "latest").Fails(ApprovalErrors.NotReleased);
        await Send("/print/png", "latest").Fails(ApprovalErrors.NotReleased);
        await Send("/print/check", "latest").Fails(ApprovalErrors.NotReleased);
        await admin.PostAsync("~/api/v1/zpl?label=Versand/Schild&printer=Lager", new { }).Fails(ApprovalErrors.NotReleased);
        var classic = await admin.PostAsync("~/api/v1/print?label=Versand/Schild&printer=Lager", new { });
        Assert.Equal((422, ApprovalErrors.NotReleased.Code), ((int)classic.Status, (string)classic["results"]![0]!["code"]!));
        Assert.Empty(device.Jobs);

        await bench.MoveAsync(bench.Greta, file.Id, "approval");
        await bench.MoveAsync(bench.Frank, file.Id, "released");
        var job = await Print().Ok(HttpStatusCode.Created);
        Assert.Single(device.Jobs);

        // Nach der Rücknahme druckt auch der Nachdruck nicht mehr, weder aus den Druckdaten noch neu erzeugt.
        await bench.MoveAsync(bench.Frank, file.Id, "withdrawn", "Rückruf", released: true);
        await admin.PostAsync($"/print/jobs/{job["id"]}/reprint", new { reason = "x" }).Fails(ApprovalErrors.Withdrawn);
        await admin.PostAsync($"/print/jobs/{job["id"]}/reprint", new { reason = "x", regenerate = true }).Fails(ApprovalErrors.Withdrawn);
        await Print().Fails(ApprovalErrors.Withdrawn);
        Assert.Single(device.Jobs);
    }

    [DbTheory]
    public async Task A_waiting_job_is_held_when_the_approval_is_withdrawn(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind, s => s.AddSingleton(PrintServer.FastTimes));
        await using var device = PrinterSimulator.Start("Lager");
        var printer = await bench.Server.Get<PrinterService>().CreateAsync(bench.System, new PrinterInput { Name = "Lager", Connection = PrinterConnection.Network, Address = new Optional<string?>(device.Address, true), Language = PrinterLanguage.Zpl, Dpi = 203 });
        await bench.FolderAsync("Versand", BuiltInWorkflows.Withdrawal);
        var file = await bench.ReleasedAsync("Versand/Schild.plakette");
        var service = bench.Server.Get<IPrintService>();
        var job = await service.SubmitAsync(bench.System, new PrintRequest { Template = file.Id, Printer = printer.Id, Source = PrintSource.Web, HoldUntil = bench.Server.Time.GetUtcNow().AddHours(1) });
        await bench.MoveAsync(bench.Frank, file.Id, "withdrawn", "Rückruf", released: true);
        await service.ControlAsync(bench.System, job.Id, PrintJobAction.Release);
        for (var i = 0; i < 400 && (await service.GetAsync(bench.System, job.Id)).Error?.Code != ApprovalErrors.Withdrawn.Code; i++) await Task.Delay(25);
        var held = await service.GetAsync(bench.System, job.Id);
        Assert.Equal((PrintJobState.Held, ApprovalErrors.Withdrawn.Code), (held.State, held.Error?.Code));
        Assert.Empty(device.Jobs);
    }
}
