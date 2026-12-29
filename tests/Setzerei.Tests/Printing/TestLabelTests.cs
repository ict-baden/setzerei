// SPDX-License-Identifier: MIT
using System.Net;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Printing;

/// <summary>Testetikett: läuft wie jeder Auftrag durch die Warteschlange, aber ohne Vorlage.</summary>
public sealed class TestLabelTests
{
    [DbTheory]
    public async Task A_test_label_names_the_printer_and_its_settings(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Name = "Tor {1} <links>" });
        var admin = await print.Server.SignInAsync();
        var answer = await admin.PostAsync("/print/test?wait=20", new { printer = print.Printer.Id }, ("Idempotency-Key", "t1")).Ok(HttpStatusCode.Created);
        var id = (string)answer["id"]!;
        Assert.Equal(("test", 1, "Testetikett"), ((string)answer["source"]!, (int)answer["labels"]!, (string)answer["name"]!));
        await print.UntilAsync(id, PrintJobState.Printed);
        var received = Assert.Single(print.Device.Jobs);
        Assert.Equal(1, received.Labels);
        Assert.Contains("Testetikett", received.Text);
        Assert.Contains("^GFA", received.Text); // der Name
        Assert.Contains("203 dpi, 50 x 25 mm", received.Text);
        Assert.Contains("^PW400", received.Text); // 50 mm, weil am Drucker kein Material eingetragen ist
        Assert.Equal(id, (string)(await admin.PostAsync("/print/test", new { printer = print.Printer.Id }, ("Idempotency-Key", "t1")).Ok())["id"]!);
        Assert.Single((await admin.GetAsync("/history/jobs?filter.source=test").Ok())["items"]!.AsArray());
    }

    [Theory]
    [InlineData(10, 10, 203)]
    [InlineData(25, 10, 600)]
    [InlineData(100, 150, 300)]
    [InlineData(300, 12, 203)]
    public async Task It_fits_small_and_large_labels(double width, double height, int dpi)
    {
        await using var print = await PrintServer.StartAsync();
        var (printer, device) = print.AddPrinter("Ein ziemlich langer Name für einen Drucker am Tor 3", dpi);
        var job = await print.Server.Get<PrintJobService>().TestAsync(print.System, new TestLabelRequest(printer.Id, width, height));
        await print.UntilAsync(job.Id, PrintJobState.Printed);
        Assert.Equal(1, Assert.Single(device.Jobs).Labels);
        Assert.Contains($"^PW{Math.Round(width * dpi switch { 203 => 8, 300 => 12, _ => 24 })}", device.Jobs[0].Text);
    }

    [Fact]
    public async Task It_uses_the_loaded_media_and_needs_the_right_to_print_there()
    {
        await using var print = await PrintServer.StartAsync();
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Definition = new Plakette.Core.Printing.PrinterDefinition(p.Id, p.Name, Plakette.Core.Printing.PrinterKind.Network, p.Address, p.Dpi) { LoadedMedia = new Plakette.Core.Printing.LoadedMedia { WidthMm = 80, LengthMm = 40 } } });
        var service = print.Server.Get<PrintJobService>();
        await print.UntilAsync((await service.TestAsync(print.System, new TestLabelRequest(print.Printer.Id))).Id, PrintJobState.Printed);
        Assert.Contains("^PW640", print.Device.Jobs[0].Text);
        Assert.Contains("80 x 40 mm", print.Device.Jobs[0].Text);

        await service.TestAsync(print.System, new TestLabelRequest(print.Printer.Id, 5, double.NaN)).Throws(CommonErrors.Invalid);
        await service.TestAsync(print.System, new TestLabelRequest(null)).Throws(CommonErrors.Invalid);
        var auditor = await PrintServiceTests.RoleAccessAsync(print, "pruefer", BuiltInRoles.Viewer);
        await service.TestAsync(auditor, new TestLabelRequest(print.Printer.Id)).Throws(CommonErrors.Forbidden);
        var operatorAccess = await PrintServiceTests.RoleAccessAsync(print, "bediener", BuiltInRoles.Operator);
        await service.TestAsync(operatorAccess, new TestLabelRequest(print.Printer.Id));
    }
}
