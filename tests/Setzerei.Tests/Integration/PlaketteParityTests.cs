// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Data;
using Plakette.Core.Format;
using Plakette.Core.Model;
using Plakette.Core.Platform;
using Plakette.Core.Printing;
using Plakette.Core.Production;
using Setzerei.Core;
using Setzerei.Core.Demo;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;
using Setzerei.Tests.Library;
using Setzerei.Tests.Printing;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;
using PrintJob = Plakette.Core.Printing.PrintJob;

namespace Setzerei.Tests.Integration;

/// <summary>
/// Dasselbe Etikett kommt aus der Setzerei Byte für Byte wie aus Plakette. Gerechnet wird mit dem Stand des Submoduls: auf der einen Seite der
/// Druckweg von Plakette (<see cref="DataJob"/>, <see cref="PrintSession"/>, Dateien neben dem Etikett), auf der anderen der ganze Server.
/// </summary>
public sealed class PlaketteParityTests
{
    private static readonly string Plakette = Path.Combine(Common.CommonTests.RepositoryFolder(), "external", "plakette");

    /// <summary>Alle Beispiele, die Plakette mitliefert, und seine Testetiketten für jedes Material.</summary>
    [Fact]
    public async Task The_examples_of_Plakette_give_the_same_printer_data()
    {
        await using var both = await Both.StartAsync();
        var files = Directory.GetFiles(Path.Combine(Plakette, "src", "Plakette", "Samples"), "*.plakette").Concat(Directory.GetFiles(Path.Combine(Plakette, "docs", "assets", "test-labels"), "*.plakette")).Order(StringComparer.Ordinal).ToList();
        Assert.True(files.Count >= 30, $"Nur {files.Count} Beispiele gefunden");
        var (different, printed) = (new List<string>(), 0);
        foreach (var file in files)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var template = await both.AddAsync(name, await File.ReadAllBytesAsync(file));
            var values = Values(template.Document);
            // Mengen, bei denen Zähler laufen; Kopien ändern die Ausgabe je Format
            foreach (var (quantity, copies) in new[] { (1, 1), (3, 2) })
            {
                var (own, server) = (await both.PlaketteAsync(template, values, quantity, copies), await both.ServerAsync(template, values, quantity, copies));
                if (own is null ? server is not null : server is null || !own.AsSpan().SequenceEqual(server)) different.Add($"{name} × {quantity}: {Difference(own, server)}");
                if (own is not null) printed++;
            }
        }
        Assert.Empty(different);
        Assert.True(printed >= 40, $"Nur {printed} Aufträge gaben Druckdaten");
    }

    public static TheoryData<string, string> CounterCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var name in Cases.Keys)
        {
            data.Add(name, "api");
            // Hier weicht der Server bewusst ab: Nach dem Ende gibt es für denselben Auftrag keine Nummer zum zweiten Mal (CounterStateTests).
            if (name != "Neu je Auftrag, Ende") data.Add(name, "single");
        }
        return data;
    }

    /// <summary>
    /// Zähler über viele Aufträge, mit allem, was Plakette ab 1.7 anders rechnet: Ende eines Zählers, angebrochene Wiederholung, Neubeginn mit
    /// einem anderen Wert, Zähler, die nicht auf dem Etikett stehen. Nach jedem Auftrag stehen beide auf derselben Nummer.
    /// </summary>
    [Theory]
    [MemberData(nameof(CounterCases))]
    public async Task Counters_give_the_same_numbers_over_many_jobs(string name, string way)
    {
        await using var both = await Both.StartAsync();
        var (variables, globals) = Cases[name]();
        foreach (var global in globals) await both.AddGlobalAsync(global);
        var document = StubTemplates.Document(80, 40, variables, [.. variables.Where(v => !v.Name.StartsWith("Ohne", StringComparison.Ordinal)).Select((v, i) => new TextItem { X = 2, Y = 2 + (i * 6), Content = $"{v.Name}={{{v.Name}}}" })]);
        var template = await both.AddAsync("Zähler", Samples.Bytes(document));
        var refused = 0;
        foreach (var (order, quantity) in new[] { ("A", 1), ("A", 2), ("A", 1), ("B", 1), ("B", 3), ("A", 1), ("A", 2), ("C", 1), ("C", 1), ("C", 1), ("C", 4), ("C", 1) })
        {
            var values = new Dictionary<string, string> { ["Auftrag"] = order };
            var (own, server) = (await both.PlaketteAsync(template, values, quantity, 1, single: way == "single"), await both.ServerAsync(template, values, quantity, 1, single: way == "single"));
            Assert.True(own is null ? server is null : server is not null && own.AsSpan().SequenceEqual(server), $"{name}, {order} × {quantity}: {Difference(own, server)}");
            if (own is null) refused++;
            foreach (var global in globals) Assert.Equal(both.OwnGlobal(global.Name), await both.ServerGlobalAsync(global.Name));
        }
        Assert.Equal(name.Contains("Ende", StringComparison.Ordinal), refused > 0);
    }

    /// <summary>
    /// Zähler, die nach dem Startwert fragen: Eine eingegebene Nummer gilt am Bildschirm für diesen einen Druck. War sie ein Nachdruck früherer
    /// Nummern, geht es danach mit der nächsten unbenutzten weiter; über Druck-API und Auftragsdateien beginnt mit ihr eine neue Reihe.
    /// </summary>
    [Theory]
    [MemberData(nameof(EnteredCases))]
    public async Task Entered_numbers_count_as_in_Plakette(string name, string way)
    {
        await using var both = await Both.StartAsync();
        var (counter, entries) = Entered[name]();
        (counter.Name, counter.PromptForStart, counter.RememberLastValue) = ("N", true, true);
        var template = await both.AddAsync("Eingabe", Samples.Bytes(StubTemplates.Document(80, 40, [Order(), counter], new TextItem { X = 2, Y = 2, Content = "{Auftrag} {N}" })));
        var at = 0;
        foreach (var (entry, quantity) in entries)
        {
            at++;
            if (entry == "neuer Tag")
            {
                both.Server.Time.Advance(TimeSpan.FromDays(1));
                continue;
            }
            var values = new Dictionary<string, string> { ["Auftrag"] = "A" };
            var (own, server) = (await both.PlaketteAsync(template, values, quantity, 1, way == "single", entry), await both.ServerAsync(template, values, quantity, 1, way == "single", entry));
            Assert.True(own is null ? server is null : server is not null && own.AsSpan().SequenceEqual(server), $"{name}, Schritt {at} ({entry ?? "ohne Eingabe"} × {quantity}): {Difference(own, server)}");
        }
    }

    public static TheoryData<string, string> EnteredCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var name in Entered.Keys)
        {
            data.Add(name, "api");
            data.Add(name, "single");
        }
        return data;
    }

    private static readonly Dictionary<string, Func<(CounterVariable Counter, (string? Entry, int Quantity)[] Entries)>> Entered = new(StringComparer.Ordinal)
    {
        ["Früher, später, gleich"] = () => (new() { Start = 1 }, [(null, 5), ("2", 2), (null, 1), ("20", 2), (null, 1), ("23", 1), (null, 1), ("22", 9), (null, 1), ("0", 1), ("-5", 2), (null, 1)]),
        ["Abwärts"] = () => (new() { Start = 50, Step = -2 }, [(null, 4), ("48", 1), (null, 1), ("30", 1), (null, 1), ("60", 1), (null, 2)]),
        ["Etiketten je Wert"] = () => (new() { Start = 1, RepeatEach = 3 }, [(null, 5), ("1", 3), (null, 1), (null, 1), ("3", 1), (null, 1), ("3", 3), (null, 2), ("9", 1), (null, 3)]),
        ["Ende"] = () => (new() { Start = 1, Maximum = "9" }, [(null, 8), ("3", 2), (null, 1), (null, 1), ("4", 2), (null, 1), ("9", 1), (null, 1), ("10", 1)]),
        ["Überlauf"] = () => (new() { Start = 1, Minimum = "1", Maximum = "5", RolloverAtLimits = true }, [(null, 3), ("2", 1), (null, 1), ("4", 3), (null, 1), ("5", 1), (null, 1), ("1", 1), (null, 6), ("2", 1), (null, 1)]),
        ["Buchstaben"] = () => (new() { Mode = CounterMode.Smart, StartText = "A8" }, [(null, 4), ("A9", 1), (null, 1), ("C5", 2), (null, 1), ("B0", 1), (null, 1)]),
        ["Zeichenvorrat"] = () => (new() { Mode = CounterMode.CharacterSet, Allowed = AllowedCharacters.Hexadecimal, StartText = "0E" }, [(null, 4), ("0F", 1), (null, 1), ("1A", 2), (null, 1), ("12", 1), (null, 1)]),
        ["Neu mit dem Tag"] = () => (new() { Start = 1, DateReset = new CounterDateReset { Kind = CounterResetKind.Date } }, [(null, 5), ("2", 1), (null, 1), ("neuer Tag", 0), ("4", 1), (null, 1), ("2", 1), (null, 1), ("neuer Tag", 0), ("-3", 1), (null, 1), ("neuer Tag", 0), (null, 1)]),
        ["Neu mit dem Tag, Ende"] = () => (new() { Start = 1, Maximum = "4", DateReset = new CounterDateReset { Kind = CounterResetKind.Date } }, [(null, 4), ("2", 1), (null, 1), ("neuer Tag", 0), ("3", 1), (null, 1), (null, 1), ("1", 1), ("neuer Tag", 0), (null, 1)]),
    };

    /// <summary>Eine Eingabe für mehrere Datensätze ist ein Auftrag des Servers und ein Lauf von Plakette (<c>--csv</c>).</summary>
    [Fact]
    public async Task Records_count_on_like_a_run_over_a_table()
    {
        await using var both = await Both.StartAsync();
        Variable[] variables = [Order(), new CounterVariable { Name = "Karton", Start = 1, ResetOnChangeOf = "Auftrag", RememberLastValue = true }, new CounterVariable { Name = "Lauf", Start = 10, RepeatEach = 2, RememberLastValue = true }];
        var template = await both.AddAsync("Kartons", Samples.Bytes(StubTemplates.Document(80, 40, variables, new TextItem { X = 2, Y = 2, Content = "{Auftrag} {Karton} {Lauf}" })));
        foreach (var orders in new[] { "AAB", "BBC", "CDDD" })
        {
            var rows = orders.Select(o => (IReadOnlyDictionary<string, string>)new Dictionary<string, string> { ["Auftrag"] = o.ToString() }).ToList();
            var own = await both.PlaketteRunAsync(template, rows);
            var server = (await both.Server.Get<Setzerei.Core.Printing.IPrintService>().SubmitAsync(both.Server.System, new PrintRequest { Template = template.Path, Printer = both.Printer.Id, Records = rows, Source = PrintSource.Web })).Id;
            Assert.Equal(own, Encoding.Latin1.GetString(await both.DataAsync(server)));
        }
    }

    private static readonly Dictionary<string, Func<(Variable[] Variables, GlobalVariable[] Globals)>> Cases = new(StringComparer.Ordinal)
    {
        ["Gemerkt"] = () => ([Order(), new CounterVariable { Name = "N", Start = 5, Step = 3, Digits = 4, RememberLastValue = true }], []),
        ["Gemerkt, Wiederholung"] = () => ([Order(), new CounterVariable { Name = "N", Start = 1, RepeatEach = 3, RememberLastValue = true }], []),
        ["Gemerkt, Ende"] = () => ([Order(), new CounterVariable { Name = "N", Start = 1, Maximum = "9", RememberLastValue = true }], []),
        ["Gemerkt, Ende mit Wiederholung"] = () => ([Order(), new CounterVariable { Name = "N", Start = 1, Maximum = "4", RepeatEach = 2, RememberLastValue = true }], []),
        ["Gemerkt, Überlauf"] = () => ([Order(), new CounterVariable { Name = "N", Start = 2, Minimum = "1", Maximum = "4", RolloverAtLimits = true, RememberLastValue = true }], []),
        ["Gemerkt, abwärts, Ende"] = () => ([Order(), new CounterVariable { Name = "N", Start = 7, Step = -1, Minimum = "1", RememberLastValue = true }], []),
        ["Buchstaben"] = () => ([Order(), new CounterVariable { Name = "N", Mode = CounterMode.Smart, StartText = "A8", RememberLastValue = true }], []),
        ["Neu je Auftrag"] = () => ([Order(), new CounterVariable { Name = "N", Start = 1, ResetOnChangeOf = "Auftrag", RememberLastValue = true }], []),
        ["Neu je Auftrag, Ende"] = () => ([Order(), new CounterVariable { Name = "N", Start = 1, Maximum = "4", ResetOnChangeOf = "Auftrag", RememberLastValue = true }], []),
        ["Nicht auf dem Etikett"] = () => ([Order(), new CounterVariable { Name = "Ohne", Start = 1, Maximum = "2", RememberLastValue = true }, new GlobalVariableReference { Name = "OhneGlobal", GlobalName = "Leer" }], [Global("Leer", "7", g => g.Maximum = "8")]),
        ["Global"] = () => ([Order(), new GlobalVariableReference { Name = "G", GlobalName = "Serie" }], [Global("Serie", "1000")]),
        ["Global, Wiederholung, Ende"] = () => ([Order(), new GlobalVariableReference { Name = "G", GlobalName = "Serie" }], [Global("Serie", "1", g => (g.Maximum, g.RepeatEach) = ("5", 2))]),
        ["Global, Überlauf"] = () => ([Order(), new GlobalVariableReference { Name = "G", GlobalName = "Serie" }], [Global("Serie", "97", g => (g.Minimum, g.Maximum, g.RolloverAtLimits, g.Padding, g.PadCharacter, g.Length) = ("95", "99", true, PaddingMode.Left, "0", 5))]),
        ["Beides, Ende"] = () => ([Order(), new CounterVariable { Name = "N", Start = 1, RememberLastValue = true }, new GlobalVariableReference { Name = "G", GlobalName = "Serie" }], [Global("Serie", "1", g => g.Maximum = "6")]),
    };

    private static PromptVariable Order() => new() { Name = "Auftrag", Prompt = "Auftrag" };

    private static GlobalVariable Global(string name, string value, Action<GlobalVariable>? change = null)
    {
        var variable = new GlobalVariable { Name = name, Kind = GlobalVariableKind.Counter, Value = value };
        change?.Invoke(variable);
        return variable;
    }

    /// <summary>Werte für alle Eingaben: Vorgabe, sonst das Beispiel der Vorlage.</summary>
    private static Dictionary<string, string> Values(LabelDocument document) => LabelDataEngine.PromptedVariables(document).OfType<PromptVariable>()
        .ToDictionary(p => p.Name, p => !string.IsNullOrEmpty(p.DefaultValue) ? p.DefaultValue : p.SampleValue ?? "1");

    private static string Difference(byte[]? own, byte[]? server)
    {
        if (own is null || server is null) return $"Plakette {(own is null ? "lehnt ab" : "druckt")}, Setzerei {(server is null ? "lehnt ab" : "druckt")}";
        var at = own.AsSpan().CommonPrefixLength(server);
        return $"ab Byte {at}: Plakette ({own.Length}) „{Part(own)}“, Setzerei ({server.Length}) „{Part(server)}“";

        string Part(byte[] data) => Encoding.Latin1.GetString(data, Math.Max(0, at - 20), Math.Min(60, data.Length - Math.Max(0, at - 20)));
    }

    /// <summary>Eine Vorlage auf beiden Seiten: neben Plakette als Datei, in der Setzerei in der Ablage.</summary>
    private sealed record Template(string File, string Path, LabelDocument Document);

    /// <summary>Plakette mit eigenem Ordner und ein ganzer Server; beide drucken auf demselben Drucker.</summary>
    private sealed class Both : IAsyncDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("setzerei-parity-");
        private readonly PrinterSimulator _device = PrinterSimulator.Start("Vergleich");
        private CultureInfo _culture = CultureInfo.InvariantCulture;
        private IClock _clock = null!;

        public required SetzereiFixture Server { get; init; }

        public PrinterInfo Printer { get; private set; } = null!;

        private string GlobalsPath => Path.Combine(_folder.FullName, "global-variables.json");

        public static async Task<Both> StartAsync()
        {
            var both = new Both { Server = await SetzereiFixture.StartAsync(DatabaseKind.Sqlite, services: s => s.AddSingleton(PrintServer.FastTimes)) };
            var printer = await both.Server.Get<PrinterService>().CreateAsync(both.Server.System, new PrinterInput
            {
                Name = "Vergleich", Connection = PrinterConnection.Network, Address = new Optional<string?>(both._device.Address, true), Language = PrinterLanguage.Zpl, Dpi = 203,
            });
            both.Printer = (await both.Server.Get<IPrinterDirectory>().ListAsync(both.Server.System, PrinterRight.Print)).Single(p => p.Id == printer.Id);
            var general = await both.Server.Get<ISettings>().GetAsync<GeneralSettings>();
            both._culture = general.LabelCulture();
            both._clock = new ZoneClock(both.Server.Get<Clock>(), general.Zone());
            return both;
        }

        public async Task<Template> AddAsync(string name, byte[] content)
        {
            var file = Path.Combine(_folder.FullName, name + ".plakette");
            await File.WriteAllBytesAsync(file, content);
            await Server.PutAsync($"Vergleich/{name}.plakette", content);
            return new Template(file, $"Vergleich/{name}", LabelFile.Load(file));
        }

        public async Task AddGlobalAsync(GlobalVariable variable)
        {
            var service = Server.Get<GlobalVariableService>();
            await service.ImportAsync(Server.System, Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new { formatVersion = 1, variables = new[] { variable } }, GlobalRules.File)), new ImportOptions { Preview = false });
            await File.WriteAllBytesAsync(GlobalsPath, await service.ExportAsync(Server.System, null)); // Plakette beginnt mit der Datei, die der Server ausgibt
        }

        /// <summary>Wert und Stand der Wiederholung im Speicher von Plakette.</summary>
        public (string Value, int Repeat) OwnGlobal(string name) => new GlobalVariableStore(GlobalsPath).Load().Where(v => v.Name == name).Select(v => (v.Value, v.RepeatState)).Single();

        /// <summary>Dasselbe auf dem Server, gelesen über die Ausfuhr.</summary>
        public async Task<(string Value, int Repeat)> ServerGlobalAsync(string name)
        {
            var file = Path.Combine(_folder.FullName, "server.json");
            await File.WriteAllBytesAsync(file, await Server.Get<GlobalVariableService>().ExportAsync(Server.System, null));
            return new GlobalVariableStore(file).Load().Where(v => v.Name == name).Select(v => (v.Value, v.RepeatState)).Single();
        }

        /// <summary>Druckt mit Plakette: einzeln wie die Seite „Drucken“, sonst wie Druck-API und Auftragsdateien. Null, wenn Plakette nicht druckt.</summary>
        public Task<byte[]?> PlaketteAsync(Template template, IReadOnlyDictionary<string, string> values, int quantity, int copies, bool single = false, string? entry = null) => InCultureAsync(async () =>
        {
            // Die Seite „Drucken“ reicht eine Nummer als Zahl weiter, sonst als Text, und sagt dazu, was jemand eingegeben hat.
            var starts = new Dictionary<string, long>();
            if (entry is not null && long.TryParse(entry, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var start) && template.Document.Variables.OfType<CounterVariable>().First().Mode == CounterMode.Numeric) starts["N"] = start;
            else if (entry is not null) values = new Dictionary<string, string>(values) { ["N"] = entry };
            var chain = single ? null : new DataJobChain { FollowsLastRun = true };
            var options = new DataJobOptions { LabelFilePath = template.File, GlobalVariablesPath = GlobalsPath, PrinterName = Printer.Name, Chain = chain, StartOnce = single && entry is not null ? ["N"] : [] };
            var probe = DataJob.Prepare(template.Document, quantity, copies, values, starts, _clock, options with { Chain = null, Preview = true }, reserve: false);
            if (single && probe.Engine.Validate(quantity).Count > 0) return null;
            var job = DataJob.Prepare(template.Document, quantity, copies, values, starts, _clock, options, reserve: single);
            if (job.Engine.Validate(quantity).Count > 0) return null;
            var session = new PrintSession(Printer.Definition, _clock, () => PlakettePlatform.Current);
            var before = _device.Jobs.Count;
            if (session.Add(new PrintJob(template.Document, quantity, copies, values, starts) { Data = job.Context }, CancellationToken.None) is not null) return null;
            chain?.Advance(job);
            Assert.True(chain?.TryReserve() ?? true);
            var sent = await session.EndAsync(CancellationToken.None);
            Assert.True(sent.Success, sent.Message);
            if (chain is null) job.Settle(sent.SendState);
            else chain.Settle(sent.SendState);
            return (await _device.WaitForJobsAsync(before + 1, TimeSpan.FromSeconds(20)))[^1].Data;
        });

        /// <summary>Druckt eine Tabelle mit Plakette, eine Zeile je Auftrag, alles in einer Sendung.</summary>
        public Task<string> PlaketteRunAsync(Template template, IReadOnlyList<IReadOnlyDictionary<string, string>> rows) => InCultureAsync(async () =>
        {
            var chain = new DataJobChain { FollowsLastRun = true };
            var text = new StringBuilder();
            foreach (var values in rows)
            {
                var job = DataJob.Prepare(template.Document, 1, 1, values, new Dictionary<string, long>(), _clock, new DataJobOptions { LabelFilePath = template.File, GlobalVariablesPath = GlobalsPath, PrinterName = Printer.Name, Chain = chain }, reserve: false);
                var session = new PrintSession(Printer.Definition, _clock, () => PlakettePlatform.Current);
                var before = _device.Jobs.Count;
                Assert.Null(session.Add(new PrintJob(template.Document, 1, 1, values, new Dictionary<string, long>()) { Data = job.Context }, CancellationToken.None));
                Assert.True((await session.EndAsync(CancellationToken.None)).Success);
                text.Append((await _device.WaitForJobsAsync(before + 1, TimeSpan.FromSeconds(20)))[^1].Text);
                chain.Advance(job);
            }
            Assert.True(chain.TryReserve());
            chain.Complete();
            return text.ToString();
        });

        /// <summary>Druckt über den Server; null, wenn er ablehnt.</summary>
        public async Task<byte[]?> ServerAsync(Template template, IReadOnlyDictionary<string, string> values, int quantity, int copies, bool single = false, string? entry = null)
        {
            if (entry is not null) values = new Dictionary<string, string>(values) { ["N"] = entry };
            try
            {
                var job = await Server.Get<Setzerei.Core.Printing.IPrintService>().SubmitAsync(Server.System, new PrintRequest
                {
                    Template = template.Path, Printer = Printer.Id, Values = values, Quantity = quantity, Copies = copies, Source = single ? PrintSource.Web : PrintSource.Api,
                });
                return await DataAsync(job.Id);
            }
            catch (ApiException ex) when (ex.Status is 409 or 422)
            {
                return null;
            }
        }

        /// <summary>Was der Drucker für einen Auftrag bekam.</summary>
        public async Task<byte[]> DataAsync(string jobId)
        {
            var before = _device.Jobs.Count;
            var done = await Server.Get<Setzerei.Core.Printing.IPrintService>().WaitAsync(Server.System, jobId, TimeSpan.FromSeconds(30));
            Assert.True(done.State is PrintJobState.Sent or PrintJobState.Printed, done.State.ToString());
            Assert.InRange(_device.Jobs.Count, before, before + 1);
            return _device.Jobs[^1].Data;
        }

        private async Task<T> InCultureAsync<T>(Func<Task<T>> work)
        {
            var before = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = _culture;
            try
            {
                return await work();
            }
            finally
            {
                CultureInfo.CurrentCulture = before;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            await _device.DisposeAsync();
            _folder.Delete(recursive: true);
        }
    }

    /// <summary>Die Uhr des Servers in seiner Zeitzone.</summary>
    private sealed class ZoneClock(Clock clock, TimeZoneInfo zone) : IClock
    {
        public DateTimeOffset Now => TimeZoneInfo.ConvertTime(clock.Now, zone);
    }
}
