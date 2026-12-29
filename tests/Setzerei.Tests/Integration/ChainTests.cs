// SPDX-License-Identifier: MIT
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Data;
using Plakette.Core.Format;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.History;
using Setzerei.Core.Library;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;
using Setzerei.Tests.Library;
using Setzerei.Tests.Printing;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Tests.Integration;

/// <summary>Die ganze Kette mit den echten Modulen: Ablage, Daten, Drucker, Druck, Verlauf, Auswertung. Nur das Gerät ist simuliert.</summary>
public sealed partial class ChainTests
{
    [DbTheory]
    public async Task A_label_goes_from_the_library_to_the_report(DatabaseKind kind)
    {
        await using var chain = await Chain.StartAsync(kind);
        var (server, admin) = (chain.Server, await chain.Server.SignInAsync());
        var file = await server.PutAsync("Versand/Artikel.plakette", Samples.Bytes(StubTemplates.Counter()));
        var printer = await chain.AddPrinterAsync("Versand 1");

        var job = await admin.PostAsync("/print/jobs?wait=20", new
        {
            template = "Versand/Artikel", printer = "Versand 1", quantity = 3, copies = 2, counterStarts = new { Nummer = 7 }, jobName = "Lieferung 88", metadata = new Dictionary<string, string> { ["Los"] = "L-2207" },
        }).Ok(HttpStatusCode.Created);
        Assert.Contains((string)job["state"]!, new[] { "sent", "printed" });
        Assert.Equal(["Nr 0007", "Nr 0008", "Nr 0009"], Numbers(printer.Device.Jobs));

        // Der Verlauf kennt jedes Etikett mit seinen Werten, das Material und die freien Angaben.
        var id = (string)job["id"]!;
        var history = await admin.GetAsync($"/history/jobs/{id}").Ok();
        Assert.Equal(("Lieferung 88", 6, "stored", "L-2207", "50x25"),
            ((string)history["job"]!["name"]!, (int)history["job"]!["labels"]!, (string)history["values"]!, (string)history["job"]!["metadata"]!["Los"]!, (string)history["job"]!["material"]!["key"]!));
        Assert.Equal([("0007", 2), ("0008", 2), ("0009", 2)], await LabelsAsync(admin, id));
        Assert.Equal(id, (string)(await admin.GetAsync("/history/jobs?filter.value=0008").Ok())["items"]![0]!["id"]!);
        await admin.GetAsync($"/history/jobs/{id}/labels/2/preview").Ok();
        await admin.GetAsync($"/print/jobs/{id}/preview?index=2").Ok();

        // Ein Nachdruck aus den Druckdaten übernimmt genau die Werte der gewählten Etiketten.
        var again = await admin.PostAsync($"/print/jobs/{id}/reprint?wait=20", new { labels = new[] { 1, 3 }, copies = 1, reason = "beschädigt" }).Ok(HttpStatusCode.Created);
        var second = (string)again["id"]!;
        Assert.Equal(["Nr 0007", "Nr 0009"], Numbers(printer.Device.Jobs.Skip(1)));
        Assert.Equal([("0007", 1), ("0009", 1)], await LabelsAsync(admin, second));
        var copy = await admin.GetAsync($"/history/jobs/{second}").Ok();
        Assert.Equal((id, "L-2207", "50x25"), ((string)copy["original"]!["id"]!, (string)copy["job"]!["metadata"]!["Los"]!, (string)copy["job"]!["material"]!["key"]!));

        var today = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(server.Time.GetUtcNow(), "Europe/Berlin").ToString("yyyy-MM-dd");
        var report = await admin.GetAsync($"/reports?by=template&from={today}&to={today}").Ok();
        Assert.Equal((8, 2), ((int)report["total"]!["labels"]!, (int)report["total"]!["jobs"]!));
        Assert.Equal(file.Id, (string)report["rows"]![0]!["key"]!);
        Assert.Equal((2, 8), ((int)(await admin.GetAsync("/overview/today").Ok())["today"]!["jobs"]!, (int)(await admin.GetAsync("/overview/today").Ok())["today"]!["labels"]!));
    }

    [DbTheory]
    public async Task Fields_of_a_data_connection_reach_the_label(DatabaseKind kind)
    {
        await using var chain = await Chain.StartAsync(kind);
        var (server, admin) = (chain.Server, await chain.Server.SignInAsync());
        var table = await server.PutAsync("Stammdaten/Artikel.csv", Samples.Text("Nr;Name\n100;Schraube\n200;Mutter\n"));
        var connection = await admin.PostAsync("/connections", new { name = "Artikel", kind = "csv", textFile = new { delimiter = ";" }, targets = new[] { new { file = "Stammdaten/Artikel.csv" } } }).Ok(HttpStatusCode.Created);
        var id = (string)connection["id"]!;
        var document = StubTemplates.Document(60, 30, [], new TextItem { X = 3, Y = 3, Content = "{Artikel.Nr} {Artikel.Name}", FontHeightMm = 4 });
        document.Labels[0].Databases.Add(new DatabaseSource { Name = "Artikel", Kind = Plakette.Core.Data.DatabaseKind.Csv, SavedSource = new DataSourceReference { Id = id, Name = "Artikel" }, Tables = [new DatabaseTable { Name = "Artikel", Fields = [new DatabaseField { Name = "Nr" }, new DatabaseField { Name = "Name" }] }] });
        await server.PutAsync("Artikelschild.plakette", Samples.Bytes(document));
        var printer = await chain.AddPrinterAsync("Lager");

        var job = await admin.PostAsync("/print/jobs?wait=20", new { template = "Artikelschild", printer = "Lager" }).Ok(HttpStatusCode.Created);
        Assert.Equal(2, (int)job["labels"]!); // ein Etikett je Datensatz
        Assert.Contains("100 Schraube", Text(printer.Device.Jobs));
        Assert.Contains("200 Mutter", Text(printer.Device.Jobs));
        Assert.Equal(2, (await admin.GetAsync($"/history/jobs/{(string)job["id"]!}/labels").Ok())["items"]!.AsArray().Count);

        // Die Verbindung liest immer die gültige Fassung der Datei, und die Ablage weiß, welche Vorlage sie benutzt – auch nach dem Umbenennen.
        await server.PutAsync("Stammdaten/Artikel.csv", Samples.Text("Nr;Name\n300;Scheibe\n"), conflict: UploadConflict.Revision);
        await admin.PostAsync("/print/jobs?wait=20", new { template = "Artikelschild", printer = "Lager" }).Ok(HttpStatusCode.Created);
        Assert.Contains("300 Scheibe", Text(printer.Device.Jobs.Skip(1)));
        await admin.PatchAsync($"/connections/{id}", new { name = "Artikelliste" }, ("If-Match", $"\"{(int)(await admin.GetAsync($"/connections/{id}").Ok())["version"]!}\"")).Ok();
        var usage = await admin.PostAsync("/connections/usage", new { ids = new[] { id } }).Ok();
        Assert.Equal(1, (int)usage["total"]!);
        Assert.Equal("Artikelschild.plakette", (string)usage["files"]![0]!["path"]!);

        await server.Get<TrashService>().DeleteAsync(server.System, [table.Id], []);
        await admin.PostAsync("/print/jobs", new { template = "Artikelschild", printer = "Lager" }).Fails(VariablesErrors.DataFileMissing);
    }

    [DbTheory]
    public async Task Numbers_stay_unique_under_load(DatabaseKind kind)
    {
        await using var chain = await Chain.StartAsync(kind);
        var server = chain.Server;
        await server.Get<GlobalVariableService>().CreateAsync(server.System, new VariableInput { Name = new Optional<string?>("Seriennummer", true), Kind = GlobalVariableKind.Counter, Value = new Optional<string?>("1000", true) });
        await server.PutAsync("Serie.plakette", Samples.Bytes(StubTemplates.Serial()));
        await server.PutAsync("Fortlaufend.plakette", Samples.Bytes(StubTemplates.Remembering()));
        var printers = new[] { await chain.AddPrinterAsync("A"), await chain.AddPrinterAsync("B"), await chain.AddPrinterAsync("C") };

        var jobs = await Task.WhenAll(Enumerable.Range(0, 60).Select(i => Task.Run(() => server.Get<IPrintService>().SubmitAsync(server.System, new PrintRequest
        {
            Template = i % 2 == 0 ? "Serie" : "Fortlaufend", Printer = printers[i % 3].Printer.Id, Quantity = 1 + (i % 4), Source = PrintSource.Api,
        }))));
        foreach (var job in jobs) await chain.UntilAsync(job.Id, PrintJobState.Sent, PrintJobState.Printed);

        foreach (var (template, field, first) in new[] { ("Serie", "SN", 1000), ("Fortlaufend", "Nummer", 1) })
        {
            var numbers = new List<int>();
            foreach (var job in jobs.Where(j => j.Template!.Name == template + ".plakette"))
            {
                var labels = await server.Get<JobHistory>().LabelsAsync(server.System, job.Id, 1, 100);
                numbers.AddRange(labels.Items.Select(l => int.Parse(l.Values![field]!, System.Globalization.CultureInfo.InvariantCulture)));
            }
            Assert.Equal(Enumerable.Range(first, numbers.Count), numbers.Order());
        }
        Assert.Equal(jobs.Sum(j => j.Labels), printers.Sum(p => p.Device.Labels));
    }

    [DbTheory]
    public async Task A_counter_ends_at_its_limit_instead_of_repeating(DatabaseKind kind)
    {
        await using var chain = await Chain.StartAsync(kind);
        var (server, admin) = (chain.Server, await chain.Server.SignInAsync());
        var printer = await chain.AddPrinterAsync("A");
        var document = StubTemplates.Remembering();
        ((CounterVariable)document.Variables[0]).Maximum = "3";
        await server.PutAsync("Grenze.plakette", Samples.Bytes(document));

        await PrintAsync(2).Ok(HttpStatusCode.Created);
        var tooMany = await PrintAsync(2);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooMany.Status);
        await PrintAsync(1).Ok(HttpStatusCode.Created); // genau die letzte Nummer
        Assert.Equal(["Nr 0001", "Nr 0002", "Nr 0003"], Numbers(printer.Device.Jobs));
        await PrintAsync(1).Fails(VariablesErrors.CounterExhausted);

        // Lässt die Vorlage später mehr zu, geht es dahinter weiter.
        ((CounterVariable)document.Variables[0]).Maximum = "10";
        await server.PutAsync("Grenze.plakette", Samples.Bytes(document), conflict: UploadConflict.Revision);
        await PrintAsync(1).Ok(HttpStatusCode.Created);
        Assert.Equal("Nr 0004", Numbers(printer.Device.Jobs).Last());

        Task<Answer> PrintAsync(int quantity) => admin.PostAsync("/print/jobs?wait=20", new { template = "Grenze", printer = "A", quantity });
    }

    [Fact]
    public async Task Queues_are_held_through_the_printers_and_redirected_jobs_change_the_history()
    {
        await using var chain = await Chain.StartAsync();
        var (server, admin) = (chain.Server, await chain.Server.SignInAsync());
        await server.PutAsync("Artikel.plakette", Samples.Template());
        var (one, first) = await chain.AddPrinterAsync("Eins");
        var (two, second) = await chain.AddPrinterAsync("Zwei");

        await admin.PostAsync($"/print/queues/{one.Id}/hold").Ok();
        Assert.True((bool)(await admin.GetAsync($"/printers/{one.Id}").Ok())["held"]!);
        var job = (string)(await admin.PostAsync("/print/jobs", new { template = "Artikel", printer = "Eins", metadata = new { a = "b" } }).Ok(HttpStatusCode.Created))["id"]!;
        await admin.PostAsync($"/print/jobs/{job}/move", new { printer = "Zwei" }).Ok();
        await chain.UntilAsync(job, PrintJobState.Sent, PrintJobState.Printed);
        Assert.Empty(first.Jobs);
        Assert.Single(second.Jobs);
        Assert.Equal(two.Id, (string)(await admin.GetAsync($"/history/jobs/{job}").Ok())["job"]!["printer"]!["id"]!);
        await admin.PostAsync($"/print/queues/{one.Id}/continue").Ok();
        Assert.False((bool)(await admin.GetAsync($"/printers/{one.Id}").Ok())["held"]!);

        // Freie Angaben haben Grenzen.
        var refused = await admin.PostAsync("/print/jobs", new { template = "Artikel", printer = "Zwei", metadata = new Dictionary<string, string> { ["Los"] = new('x', 1001) } });
        Assert.Equal(["common.tooLong"], refused.FieldErrors("metadata.Los"));
    }

    private static async Task<List<(string Number, int Quantity)>> LabelsAsync(TestClient client, string jobId) =>
        [.. (await client.GetAsync($"/history/jobs/{jobId}/labels").Ok())["items"]!.AsArray().Select(l => ((string)l!["values"]!["Nummer"]!, (int)l["quantity"]!))];

    private static string Text(IEnumerable<SimulatedJob> jobs) => string.Concat(jobs.Select(j => j.Text));

    private static List<string> Numbers(IEnumerable<SimulatedJob> jobs) => [.. NumberPattern().Matches(Text(jobs)).Select(m => m.Value)];

    [GeneratedRegex(@"Nr \d{4}")]
    private static partial Regex NumberPattern();

    /// <summary>Server mit allen echten Modulen, kurzen Wartezeiten und simulierten Geräten.</summary>
    private sealed class Chain(SetzereiFixture server) : IAsyncDisposable
    {
        private readonly List<PrinterSimulator> _devices = [];

        public SetzereiFixture Server { get; } = server;

        public static async Task<Chain> StartAsync(DatabaseKind kind = DatabaseKind.Sqlite) => new(await SetzereiFixture.StartAsync(kind, services: s => s.AddSingleton(PrintServer.FastTimes)));

        public async Task<(PrinterDetail Printer, PrinterSimulator Device)> AddPrinterAsync(string name)
        {
            var device = PrinterSimulator.Start(name);
            _devices.Add(device);
            var printer = await Server.Get<PrinterService>().CreateAsync(Server.System, new PrinterInput { Name = name, Connection = PrinterConnection.Network, Address = new Optional<string?>(device.Address, true), Language = PrinterLanguage.Zpl, Dpi = 203 });
            return (printer, device);
        }

        public async Task UntilAsync(string jobId, params PrintJobState[] states)
        {
            for (var i = 0; i < 1200; i++)
            {
                var job = await Server.Get<IPrintService>().GetAsync(Server.System, jobId);
                if (Array.IndexOf(states, job.State) >= 0) return;
                await Task.Delay(25);
            }
            Assert.Fail($"Auftrag {jobId} wird nicht fertig.");
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            foreach (var device in _devices) await device.DisposeAsync();
        }
    }
}
