// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Printing;

/// <summary>Druck-API: eigene Form und Form von Plakette.</summary>
public sealed class PrintApiTests
{
    [Fact]
    public async Task A_program_prints_with_its_key_and_waits_for_the_result()
    {
        await using var print = await PrintServer.StartAsync();
        var erp = await ClientAsync(print);
        var body = new { template = "Test/Artikel", printer = "Versand 1", quantity = 2, values = new { Artikel = "4711" }, onBehalfOf = "Lena", computer = "KASSE-1" };
        var answer = await erp.PostAsync("/print/jobs?wait=20", body, ("Idempotency-Key", "a1")).Ok(HttpStatusCode.Created);
        Assert.Contains((string)answer["state"]!, new[] { "sent", "printed" });
        var id = (string)answer["id"]!;
        Assert.Equal($"/api/v1/print/jobs/{id}", answer.Headers["Location"]);
        Assert.Equal("api", (string)answer["source"]!);
        var again = await erp.PostAsync("/print/jobs", body, ("Idempotency-Key", "a1")).Ok(HttpStatusCode.OK);
        Assert.Equal((id, true), ((string)again["id"]!, (bool)again["repeated"]!));
        await erp.PostAsync("/print/jobs", body with { quantity = 3 }, ("Idempotency-Key", "a1")).Fails(PrintingErrors.KeyReused);
        await erp.PostAsync("/print/jobs?wait=61", body).Fails(CommonErrors.BadRequest);
        var detail = await erp.GetAsync($"/print/jobs/{id}?wait=5").Ok();
        Assert.Equal("4711", (string)detail["values"]!["values"]!["Artikel"]!);
        Assert.Single(print.Device.Jobs);
        var picture = await erp.GetAsync($"/print/jobs/{id}/preview?index=1").Ok();
        Assert.Equal("image/png", picture.Headers["Content-Type"]);
        Assert.Contains("ETag", picture.Headers.Keys);
    }

    [Fact]
    public async Task Bodies_in_the_form_of_plakette_work_unchanged()
    {
        await using var print = await PrintServer.StartAsync();
        var erp = await ClientAsync(print);
        var status = await erp.GetAsync("/status").Ok();
        Assert.True((bool)status["ok"]!);
        Assert.Equal("Versand 1", (string)Assert.Single(status["printers"]!.AsArray())!["name"]!);
        Assert.Equal("Test/Artikel.plakette", (string)Assert.Single((await erp.GetAsync("/templates").Ok())["templates"]!.AsArray())!["name"]!);
        var variable = Assert.Single((await erp.GetAsync("/templates/Test/Artikel").Ok())["variables"]!.AsArray())!;
        Assert.Equal(("Artikel", "prompt", true), ((string)variable["name"]!, (string)variable["type"]!, (bool)variable["required"]!));

        var one = await erp.PostAsync("/print?wait=20", """{ "label": "Test/Artikel", "printer": "Versand 1", "quantity": 2, "variables": { "Artikel": "1" } }""").Ok();
        var result = Assert.Single(one["results"]!.AsArray())!;
        Assert.True((bool)one["ok"]! && (bool)result["ok"]!);
        Assert.Equal(2, (int)result["labels"]!);

        await erp.PostAsync("/print?label=Test/Artikel&printer=Versand%201&wait=20", Csv("Artikel;Farbe\n2;rot\n3;blau\n")).Ok();
        await erp.PostAsync("/print?label=Test/Artikel&printer=Versand%201&wait=20&combine=1", Csv("Artikel;_QUANTITY\n4;1\n5;1\n6;1\n")).Ok();
        await erp.PostAsync("/print?wait=20", Xml("""<jobs><print_job label="Test/Artikel" printer="Versand 1"><variable name="Artikel">7</variable></print_job></jobs>""")).Ok();
        Assert.Equal(["1", "2", "3", "4+5+6", "7"], print.Device.Jobs.Select(j => string.Join('+', System.Text.RegularExpressions.Regex.Matches(j.Text, @"Artikel (\d)").Select(m => m.Groups[1].Value))));

        var zpl = await erp.PostAsync("/zpl", """{ "label": "Test/Artikel", "variables": { "Artikel": "9" } }""").Ok();
        Assert.StartsWith("text/plain", zpl.Headers["Content-Type"], StringComparison.Ordinal);
        Assert.Contains("Artikel 9", zpl.Text);
        Assert.Equal(5, print.Device.Jobs.Count);
    }

    [Fact]
    public async Task Errors_in_the_form_of_plakette_are_sentences()
    {
        await using var print = await PrintServer.StartAsync();
        var erp = await ClientAsync(print);
        var file = await erp.PostAsync("/print", """{ "label": "Test/Artikel", "printToFile": "x.prn", "variables": { "Artikel": "1" } }""", ("Accept-Language", "de")).Fails(PrintingErrors.PrintToFile);
        Assert.False((bool)file["ok"]!);
        Assert.Equal(PrintingErrors.PrintToFile.Code, file.Code);
        Assert.NotEqual(PrintingErrors.PrintToFile.Key, (string)file["error"]!);
        await erp.PostAsync("/print", """{ "label": """).Fails(PrintingErrors.CommandFile);
        await erp.PostAsync("/print").Fails(PrintingErrors.CommandFile);
        await erp.PostAsync("/print", new StringContent("LABEL x\nPRINT 1\n", Encoding.UTF8, "text/plain")).Fails(CommonErrors.UnsupportedMedia);

        // Der gültige Auftrag wird gedruckt, der ungültige gemeldet.
        var mixed = await erp.PostAsync("/print", """{ "jobs": [ { "label": "Test/Artikel", "printer": "Versand 1", "variables": { "Artikel": "1" } }, { "label": "Test/Artikel", "printer": "Versand 1", "variables": { "Artikel": "abc" } } ] }""", ("Accept-Language", "en"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mixed.Status);
        Assert.Equal([true, false], mixed["results"]!.AsArray().Select(r => (bool)r!["ok"]!));
        Assert.Equal(CommonErrors.Invalid.Code, (string)mixed["results"]![1]!["code"]!);
        await print.UntilAsync((string)mixed["results"]![0]!["jobId"]!, PrintJobState.Printed);
    }

    [Fact]
    public async Task Raw_data_needs_its_own_permission()
    {
        await using var print = await PrintServer.StartAsync();
        var erp = await ClientAsync(print);
        await erp.PostAsync("/print/raw", new { printer = "Versand 1", data = "XlhB" }).Fails(CommonErrors.Forbidden);
        var admin = await print.Server.SignInAsync();
        var data = "^XA^FDRoh^FS^XZ"u8.ToArray();
        await admin.PostAsync("/print/raw?wait=20", new { printer = "Versand 1", data = Convert.ToBase64String(data), labels = 1 }).Ok(HttpStatusCode.Created);
        var binary = new ByteArrayContent(data);
        binary.Headers.ContentType = new("application/octet-stream");
        await admin.PostAsync("/print/raw?printer=Versand%201&jobName=Direkt&wait=20", binary).Ok(HttpStatusCode.Created);
        Assert.Equal([data, data], print.Device.Jobs.Select(j => j.Data));
        await admin.PostAsync("/print/raw", "{ \"printer\": 5").Fails(CommonErrors.BadRequest);
        await admin.PostAsync("/print/raw", new { data = "XlhB" }).Fails(CommonErrors.Invalid);
    }

    [Fact]
    public async Task The_form_describes_every_input()
    {
        await using var print = await PrintServer.StartAsync();
        print.Stubs.Library.Add("Versand/Paket", StubTemplates.Parcel());
        print.Stubs.Variables.AddCounter("Seriennummer", 100);
        print.Stubs.Library.Add("Produktion/Schild", StubTemplates.Serial());
        var admin = await print.Server.SignInAsync();
        var parcel = await admin.GetAsync("/print/form?template=Versand/Paket").Ok();
        Assert.Equal(["Empfaenger", "Strasse", "Ort", "Sendung", "Gewicht", "Versandtag", "Hinweis"], parcel["fields"]!.AsArray().Select(f => (string)f!["name"]!));
        var shipment = parcel["fields"]!.AsArray()[3]!;
        Assert.Equal((12, true, "digits"), ((int)shipment["maxLength"]!, (bool)shipment["fixedLength"]!, (string)shipment["allowed"]!));
        Assert.True((bool)parcel["fields"]!.AsArray()[6]!["multiline"]!);
        // Die Oberfläche braucht das Format, um ein Datum so zu senden, wie die Vorlage es erwartet.
        Assert.Contains("yy", (string)parcel["fields"]!.AsArray()[5]!["format"]!);
        var serial = await admin.GetAsync("/print/form?template=Produktion/Schild").Ok();
        Assert.Equal("100", (string)Assert.Single(serial["globals"]!.AsArray())!["value"]!);
        Assert.True((bool)serial["fields"]![0]!["choicesOnly"]!);

        var check = await admin.PostAsync("/print/check", new { template = "Produktion/Schild", printer = "Versand 1", quantity = 3 }).Ok();
        Assert.Equal(3, (int)check["labels"]!);
        await admin.PostAsync("/print/check", new { template = "Produktion/Schild", printer = "Versand 1", values = new { Spannung = "9999" } }).Fails(CommonErrors.Invalid);
        var picture = await admin.PostAsync("/print/preview", new { template = "Versand/Paket", values = new { Ort = "99999 Ort" }, maxSize = 400 }).Ok();
        Assert.Equal("image/png", picture.Headers["Content-Type"]);
    }

    [Fact]
    public async Task The_start_page_offers_templates_and_printers()
    {
        await using var print = await PrintServer.StartAsync();
        print.Stubs.Library.Add("Versand/Paket", StubTemplates.Parcel());
        var (second, _) = print.AddPrinter("Versand 2");
        print.Stubs.Printers.AddGroup("Versand", global::Plakette.Core.Printing.PrinterGroupMode.RoundRobin, print.Printer, second);
        print.Stubs.Printers.SetStatus(second.Id, PrinterHealth.Warning, "printers.reason.paperLow");
        var admin = await print.Server.SignInAsync();
        var templates = (await admin.GetAsync("/print/templates").Ok())["items"]!.AsArray();
        Assert.Equal([("Artikel", "Test"), ("Paket", "Versand")], templates.Select(t => ((string)t!["name"]!, (string)t["folder"]!)));
        Assert.Single((await admin.GetAsync("/print/templates?q=pak").Ok())["items"]!.AsArray());
        await admin.GetAsync("/print/templates?limit=0").Fails(CommonErrors.BadRequest);

        var printers = (await admin.GetAsync("/print/printers").Ok())["items"]!.AsArray();
        var group = printers.Single(p => (string)p!["connection"]! == "group")!;
        Assert.Equal(["Versand 1", "Versand 2"], group["members"]!.AsArray().Select(m => (string)m!));
        Assert.Equal("warning", (string)printers.Single(p => (string)p!["name"]! == "Versand 2")!["status"]!["health"]!);

        var viewer = await print.Server.Get<ApiClientService>().CreateAsync(print.System, new ApiClientInput { Name = "Anzeige", RoleIds = new[] { await print.Server.BuiltInRoleAsync(BuiltInRoles.Viewer) } });
        var display = print.Server.Anonymous();
        display.Bearer = viewer.Key;
        await display.GetAsync("/print/templates").Fails(CommonErrors.Forbidden);
        await display.GetAsync("/print/printers").Fails(CommonErrors.Forbidden);
    }

    [Theory]
    [InlineData(100.0, 150.0, 101.6, 152.4, MediaType.Gap, true)] // auf Millimeter gerundetes Zollmaß
    [InlineData(100.0, 150.0, 70.0, 35.0, MediaType.Gap, false)]
    [InlineData(70.0, 35.0, 100.0, 150.0, MediaType.BlackMark, false)] // passt darauf, säße aber falsch
    [InlineData(100.0, 150.0, 100.0, 50.0, MediaType.Gap, false)]
    [InlineData(50.0, 200.0, 62.0, null, MediaType.Continuous, true)]
    [InlineData(80.0, 20.0, 62.0, null, MediaType.Continuous, false)]
    [InlineData(100.0, 150.0, 100.0, null, MediaType.Gap, true)]
    [InlineData(100.0, 150.0, null, 150.0, MediaType.Gap, null)]
    [InlineData(100.0, null, 100.0, 30.0, MediaType.Gap, true)] // veränderliche Länge
    public void Labels_are_compared_with_the_loaded_media(double width, double? height, double? mediaWidth, double? mediaLength, MediaType media, bool? fits) =>
        Assert.Equal(fits, MediaFit.Check(new PrintPaper(width, height), new PrinterMedia { WidthMm = mediaWidth, LengthMm = mediaLength, Media = media }));

    [Fact]
    public async Task Printers_with_other_media_are_marked()
    {
        await using var print = await PrintServer.StartAsync();
        print.Stubs.Library.Add("Versand/Paket", StubTemplates.Parcel());
        var (plates, _) = print.AddPrinter("Schilder");
        var (_, _) = print.AddPrinter("Unbekannt");
        Load(print.Printer, 100, 150);
        Load(plates, 70, 35);
        var pool = print.Stubs.Printers.AddGroup("Verbund", global::Plakette.Core.Printing.PrinterGroupMode.RoundRobin, print.Printer, plates);
        var admin = await print.Server.SignInAsync();
        var paper = (await admin.GetAsync("/print/form?template=Versand/Paket").Ok())["paper"]!;
        Assert.Equal((100, 150), ((double)paper["widthMm"]!, (double)paper["heightMm"]!));

        var printers = await List("?width=100&height=150");
        Assert.True((bool)printers["Versand 1"]["fits"]!);
        Assert.False((bool)printers["Schilder"]["fits"]!);
        Assert.Equal(70, (double)printers["Schilder"]["loadedMedia"]!["widthMm"]!);
        Assert.Null(printers["Unbekannt"]["fits"]);
        // Ein Verbund druckt auf dem nächsten freien Mitglied: Es genügt eines mit falschem Material.
        Assert.False((bool)printers["Verbund"]["fits"]!);
        Assert.Equal("Schilder", (string)printers["Verbund"]["loadedIn"]!);
        Assert.Null((await List(""))["Schilder"]["fits"]);

        // Umgeleitet zählt, was im Ziel liegt.
        print.Stubs.Printers.Change(plates.Id, p => p with { RedirectToId = print.Printer.Id });
        Assert.True((bool)(await List("?width=100&height=150"))["Schilder"]["fits"]!);
        print.Stubs.Printers.Change(plates.Id, p => p with { RedirectToId = null });

        var check = await admin.PostAsync("/print/check", new { template = "Versand/Paket", printer = plates.Id }).Ok();
        Assert.False((bool)check["fits"]!);
        Assert.Equal(35, (double)check["loadedMedia"]!["lengthMm"]!);
        Assert.True((bool)(await admin.PostAsync("/print/check", new { template = "Versand/Paket", printer = print.Printer.Id }).Ok())["fits"]!);
        // Es bleibt bei der Warnung: Das eingetragene Material kann veraltet sein.
        await admin.PostAsync("/print/jobs", new { template = "Versand/Paket", printer = pool.Id }).Ok();

        void Load(PrinterInfo printer, double width, double length) => print.Stubs.Printers.Change(printer.Id, p => p with
        {
            Definition = p.Definition with { LoadedMedia = new global::Plakette.Core.Printing.LoadedMedia { WidthMm = width, LengthMm = length, Media = MediaType.Gap } },
        });
        async Task<Dictionary<string, JsonNode>> List(string query) => (await admin.GetAsync("/print/printers" + query).Ok())["items"]!.AsArray().ToDictionary(p => (string)p!["name"]!, p => p!);
    }

    [DbTheory]
    public async Task Recently_printed_templates_come_first(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        var parcel = print.Stubs.Library.Add("Versand/Paket", StubTemplates.Parcel());
        var gone = print.Stubs.Library.Add("Versand/Alt", StubTemplates.Parcel());
        var admin = await print.Server.SignInAsync();
        await admin.PostAsync("/print/jobs", new { template = "Test/Artikel", printer = print.Printer.Id, values = new { Artikel = "1" } }).Ok();
        print.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await admin.PostAsync("/print/jobs", new { template = gone.File.Id, printer = print.Printer.Id }).Ok();
        await admin.PostAsync("/print/jobs", new { template = parcel.File.Id, printer = print.Printer.Id }).Ok();
        print.Server.Time.Advance(TimeSpan.FromMinutes(1));
        await admin.PostAsync("/print/jobs", new { template = parcel.File.Id, printer = print.Printer.Id }).Ok();
        // Aufträge anderer zählen nicht mit.
        await print.PrintAsync();
        print.Stubs.Library.Remove(gone.File.Id);

        Assert.Equal(["Paket", "Artikel"], await Names());
        var item = (await admin.GetAsync("/print/templates/recent").Ok())["items"]![0]!;
        Assert.True((bool)item["preview"]!);
        Assert.NotNull(item["printedAt"]);
        print.Server.Time.Advance(TimeSpan.FromDays(91));
        admin = await print.Server.SignInAsync();
        Assert.Empty(await Names());

        async Task<IEnumerable<string>> Names() => (await admin.GetAsync("/print/templates/recent").Ok())["items"]!.AsArray().Select(t => (string)t!["name"]!);
    }

    [Fact]
    public async Task The_preview_of_a_job_shows_the_numbers_of_that_time()
    {
        await using var print = await PrintServer.StartAsync();
        print.Stubs.Variables.AddCounter("Seriennummer", 100);
        var serial = print.Stubs.Library.Add("Produktion/Schild", StubTemplates.Serial());
        var admin = await print.Server.SignInAsync();
        var body = new { template = serial.File.Id, printer = "Versand 1", quantity = 2 };
        var preview = new { template = serial.File.Id, quantity = 2, index = 1, maxSize = 600 };
        var before = await admin.PostAsync("/print/preview", preview).Ok();
        var id = (string)(await admin.PostAsync("/print/jobs", body).Ok())["id"]!;
        Assert.Equal("102", print.Stubs.Variables.Value("Seriennummer"));
        var now = await admin.PostAsync("/print/preview", preview).Ok();
        Assert.NotEqual(before.Headers["ETag"], now.Headers["ETag"]);
        var job = await admin.GetAsync($"/print/jobs/{id}/preview?index=1&maxSize=600").Ok();
        Assert.Equal(before.Headers["ETag"], job.Headers["ETag"]);
    }

    [Fact]
    public async Task Texts_translate_nested_texts_even_from_json()
    {
        await using var print = await PrintServer.StartAsync();
        var texts = print.Server.Get<ITexts>();
        var reasons = new LocalizedText[] { new("printers.reason.paperOut"), new("printers.reason.headOpen") };
        var args = new Dictionary<string, object?> { ["printer"] = "Versand 1", ["reasons"] = reasons };
        const string expected = "Versand 1 meldet eine Störung: Etiketten fehlen, Druckkopf offen";
        Assert.Equal(expected, texts.Get("de", "event.printer.error", args));
        var stored = SetzereiJson.Read<Dictionary<string, object?>>(SetzereiJson.Write(args))!;
        Assert.Equal(expected, texts.Get("de", "event.printer.error", stored));
        var count = SetzereiJson.Read<Dictionary<string, object?>>("""{ "count": 1 }""")!;
        Assert.Equal("1 Etikett", texts.Get("de", "printing.labelCount", count));
    }

    [Fact]
    public async Task Queues_and_jobs_are_controlled_over_the_api_and_reported_live()
    {
        await using var print = await PrintServer.StartAsync();
        var admin = await print.Server.SignInAsync();
        using var events = await admin.EventsAsync("jobs,printers");
        await admin.PostAsync($"/print/queues/{print.Printer.Id}/hold").Ok(HttpStatusCode.NoContent);
        await events.NextAsync("printers");
        var ids = new List<string>();
        for (var i = 1; i <= 3; i++) ids.Add((string)(await admin.PostAsync("/print/jobs", new { template = "Test/Artikel", printer = "Versand 1", values = new { Artikel = $"{i}" } }).Ok())["id"]!);
        Assert.Equal(ids[0], (string)(await events.NextAsync("jobs"))["id"]!);
        await admin.PostAsync($"/print/jobs/{ids[2]}/order", new { move = "first" }).Ok();
        await admin.PostAsync($"/print/jobs/{ids[0]}/control", new { action = "hold", comment = "warten" }).Ok();
        var bulk = await admin.PostAsync("/print/jobs/bulk", new { action = "cancel", ids = new[] { ids[1], "gibtesnicht" } }).Ok();
        Assert.Contains("SET-1004", bulk.Text);
        await admin.PostAsync("/print/jobs/bulk", new { action = "sprengen", ids }).Fails(CommonErrors.Invalid);
        await admin.PostAsync($"/print/jobs/{ids[0]}/control", new { }).Fails(CommonErrors.Invalid);
        var list = await admin.GetAsync($"/print/jobs?filter.open=true&filter.printerId={print.Printer.Id}&sort=order").Ok();
        Assert.Equal([ids[2], ids[0]], list["items"]!.AsArray().Select(j => (string)j!["job"]!["id"]!));
        var queue = Assert.Single((await admin.GetAsync("/print/queues").Ok())["items"]!.AsArray())!;
        Assert.Equal((true, 1, 1), ((bool)queue["held"]!, (int)queue["waiting"]!, (int)queue["heldJobs"]!));
        await admin.PostAsync($"/print/queues/{print.Printer.Id}/continue").Ok();
        await print.UntilAsync(ids[2], PrintJobState.Printed);
        Assert.Equal(1, (int)(await admin.PostAsync($"/print/queues/{print.Printer.Id}/clear").Ok())["canceled"]!);
        var reprint = await admin.PostAsync($"/print/jobs/{ids[2]}/reprint?wait=20", new { reason = "beschädigt" }).Ok(HttpStatusCode.Created);
        Assert.Equal(ids[2], (string)reprint["reprintOf"]!);

        var metrics = (await admin.GetAsync("~/metrics")).Text;
        if (metrics.Contains("setzerei_", StringComparison.Ordinal)) Assert.Contains("setzerei_print_jobs_total{state=\"sent\"} 2", metrics);
    }

    [Fact]
    public async Task Everything_important_is_in_the_audit_log()
    {
        await using var print = await PrintServer.StartAsync();
        var admin = await print.Server.SignInAsync();
        print.Stubs.Printers.Change(print.Printer.Id, p => p with { Held = true });
        var job = await print.PrintAsync();
        await admin.PostAsync($"/print/jobs/{job.Id}/control", new { action = "cancel", comment = "falscher Artikel" }).Ok();
        var entry = Assert.Single((await admin.GetAsync("/audit?filter.action=job.cancel").Ok())["items"]!.AsArray())!;
        Assert.Equal("falscher Artikel", (string)entry["details"]!["comment"]!);
    }

    [DbTheory]
    public async Task Labels_become_a_pdf_without_using_up_numbers(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        print.Stubs.Variables.AddCounter("Seriennummer", 100);
        print.Stubs.Library.Add("Produktion/Typenschild", StubTemplates.Serial());
        var erp = await ClientAsync(print);
        var body = new { template = "Produktion/Typenschild", quantity = 3, copies = 2, values = new { Spannung = "24" } };
        var pdf = await erp.PostAsync("/print/pdf", body).Ok();
        Assert.Equal("application/pdf", pdf.Headers["Content-Type"]);
        Assert.Contains("Typenschild.pdf", pdf.Headers["Content-Disposition"]);
        Assert.StartsWith("%PDF-", pdf.Text, StringComparison.Ordinal);
        Assert.Equal(6, System.Text.RegularExpressions.Regex.Count(pdf.Text, @"/Type\s*/Page\b"));
        Assert.Equal("100", print.Stubs.Variables.Value("Seriennummer"));
        Assert.Empty(print.Device.Jobs);

        await erp.PostAsync("/print/pdf", body with { quantity = 501 }).Fails(CommonErrors.Invalid);
        await erp.PostAsync("/print/pdf", body with { values = new { Spannung = "9000" } }).Fails(CommonErrors.Invalid);
        var admin = await print.Server.SignInAsync();
        var entry = Assert.Single((await admin.GetAsync("/audit?filter.action=pdf.created").Ok())["items"]!.AsArray())!;
        Assert.Equal(6, (int)entry["details"]!["labels"]!);
    }

    [DbTheory]
    public async Task Labels_become_pictures_without_using_up_numbers(DatabaseKind kind)
    {
        await using var print = await PrintServer.StartAsync(kind);
        print.Stubs.Variables.AddCounter("Seriennummer", 100);
        print.Stubs.Library.Add("Produktion/Typenschild", StubTemplates.Serial());
        var erp = await ClientAsync(print);
        var body = new { template = "Produktion/Typenschild", quantity = 1, copies = 1, values = new { Spannung = "24" }, dpi = (int?)null, jobName = "Schild" };
        var one = await erp.PostAsync("/print/png", body).Ok();
        Assert.Equal("image/png", one.Headers["Content-Type"]);
        Assert.Contains("Schild.png", one.Headers["Content-Disposition"]);
        Assert.Equal((640, 320), Size(one.Bytes));
        Assert.Equal((960, 480), Size((await erp.PostAsync("/print/png", body with { dpi = 300 }).Ok()).Bytes));

        // Mehrere: ein ZIP, Kopien eingerechnet; der Name darf nicht aus dem Ordner führen
        var many = await erp.PostAsync("/print/png", body with { quantity = 3, copies = 2, jobName = "../../Schild" }).Ok();
        Assert.Equal("application/zip", many.Headers["Content-Type"]);
        using (var zip = new ZipArchive(new MemoryStream(many.Bytes)))
        {
            Assert.Equal(Enumerable.Range(1, 6).Select(i => $".._.._Schild-{i:D4}.png"), zip.Entries.Select(e => e.FullName));
            var pictures = zip.Entries.Select(Content).ToList();
            Assert.All(pictures, p => Assert.Equal((640, 320), Size(p)));
            Assert.Equal(3, pictures.Select(Convert.ToHexString).Distinct().Count());
            Assert.Equal(pictures[0], pictures[1]);
            Assert.Equal(one.Bytes, pictures[0]);
        }
        Assert.Equal("100", print.Stubs.Variables.Value("Seriennummer"));
        Assert.Empty(print.Device.Jobs);

        await erp.PostAsync("/print/png", body with { quantity = 501 }).Fails(CommonErrors.Invalid);
        await erp.PostAsync("/print/png", body with { dpi = 1200 }).Fails(CommonErrors.Invalid);
        await erp.PostAsync("/print/png", body with { values = new { Spannung = "9000" } }).Fails(CommonErrors.Invalid);
        await erp.PostAsync("/print/png", body with { template = "Gibt/es/nicht" }).Fails(CommonErrors.NotFound);
        await print.Server.Anonymous().PostAsync("/print/png", body).Fails(SecurityErrors.SignInRequired);
        var admin = await print.Server.SignInAsync();
        var entries = (await admin.GetAsync("/audit?filter.action=png.created").Ok())["items"]!.AsArray();
        Assert.Equal([6, 1, 1], entries.Select(e => (int)e!["details"]!["labels"]!));
    }

    [Fact]
    public async Task Pictures_have_a_limit_for_their_total_size()
    {
        await using var print = await PrintServer.StartAsync();
        print.Stubs.Library.Add("Groß/Palette", StubTemplates.Document(100, 150, [], new Plakette.Core.Model.TextItem { X = 3, Y = 3, Content = "Palette", FontHeightMm = 6 }));
        print.Stubs.Library.Add("Groß/Plakat", StubTemplates.Document(400, 900, [], new Plakette.Core.Model.TextItem { X = 3, Y = 3, Content = "Plakat", FontHeightMm = 6 }));
        var erp = await ClientAsync(print);
        // 100 × 150 mm bei 600 dpi sind 8,6 Millionen Bildpunkte je Etikett
        var total = await erp.PostAsync("/print/png", new { template = "Groß/Palette", quantity = 200, dpi = 600 }).Fails(CommonErrors.Invalid);
        Assert.NotNull(total["error"]!["fields"]!["quantity"]);
        var single = await erp.PostAsync("/print/png", new { template = "Groß/Plakat", dpi = 600 }).Fails(CommonErrors.Invalid);
        Assert.NotNull(single["error"]!["fields"]!["dpi"]);
    }

    /// <summary>Breite und Höhe aus dem Kopf eines PNG.</summary>
    private static (int Width, int Height) Size(byte[] png)
    {
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], png[..4]);
        return (BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
    }

    private static byte[] Content(ZipArchiveEntry entry)
    {
        using var from = entry.Open();
        using var to = new MemoryStream();
        from.CopyTo(to);
        return to.ToArray();
    }

    private static async Task<TestClient> ClientAsync(PrintServer print)
    {
        var created = await print.Server.Get<ApiClientService>().CreateAsync(print.System, new ApiClientInput { Name = "ERP", RoleIds = new[] { await print.Server.BuiltInRoleAsync(BuiltInRoles.Operator) } });
        var client = print.Server.Anonymous();
        client.Bearer = created.Key;
        return client;
    }

    private static StringContent Csv(string text) => new(text, Encoding.UTF8, "text/csv");

    private static StringContent Xml(string text) => new(text, Encoding.UTF8, "application/xml");
}
