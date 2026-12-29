// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Core.Automation;

/// <summary>
/// Automatiken eines erfundenen Werks in jedem Zustand: zwei laufen, eine druckt morgens, eine steht, eine ist noch Entwurf. Einige Eingaben warten
/// schon und werden gleich nach dem Start verarbeitet, eine davon ist fehlerhaft.
/// </summary>
public sealed class AutomationDemo : IDemoSeeder
{
    /// <summary>Automatik, die im gestellten Verlauf der Aufträge vorkommt.</summary>
    internal const string LineName = "Ordner Linie 3";

    private const string LineFile = "Artikel;Bezeichnung;Einheit;Menge\r\nFM-10042;Kugellager 12 mm;ST;2\r\nFM-10110;Distanzhülse Messing;SA;1\r\nFM-10388;Federscheibe Edelstahl;SA;3\r\n";

    private const string Shipment = """
        {
          "lieferung": "L-48217",
          "versandart": "Paket",
          "empfaenger": { "name": "Pumpen Oster", "strasse": "Am Speicher 3", "plz": "28195", "ort": "Bremen" },
          "packstuecke": [
            { "nummer": 1, "sendung": "340212340000482171", "gewicht": "4,2" },
            { "nummer": 2, "sendung": "340212340000482188", "gewicht": "11,8" }
          ]
        }
        """;

    /// <inheritdoc/>
    public int Order => 600;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var admin = await context.AsAsync(DemoAccounts.Administrator, ct);
        var places = new DemoPlaces(context, admin);
        var root = Path.Combine(context.Get<DataFolder>().Root, "austausch");
        Directory.CreateDirectory(Path.Combine(root, "linie3"));
        await context.Get<Db>().WriteAsync(tx => context.Get<ISettings>().UpdateAsync<AutomationAccessSettings>(tx, admin.Actor, s => s with { Folders = [root], MailServers = ["imap.example.com:993"] }), ct);

        await FolderAsync(context, admin, places, root, ct);
        await DeliveriesAsync(context, admin, places, ct);
        await ScaleAsync(context, admin, places, ct);
        await MorningAsync(context, admin, places, ct);
        await MeasurementsAsync(context, admin, places, ct);

        // Warten schon im Ordner; die Datei „artikel_0714.csv“ nennt eine Einheit, aber keinen Artikel.
        await File.WriteAllTextAsync(Path.Combine(root, "linie3", "artikel_0713.csv"), LineFile, new UTF8Encoding(true), ct);
        await File.WriteAllTextAsync(Path.Combine(root, "linie3", "artikel_0714.csv"), "Artikel;Bezeichnung;Einheit;Menge\r\n;Linsenfassung M42;ST;4\r\n", new UTF8Encoding(true), ct);
    }

    private static async Task FolderAsync(DemoContext context, IAccess admin, DemoPlaces places, string root, CancellationToken ct)
    {
        var step = new PrintStep
        {
            Template = ValueRule.Of(await places.TemplateAsync("Lager/Artikeletikett", ct)), Printer = ValueRule.Of(await places.PrinterAsync("Linie 3 Karton", ct)), Quantity = ValueRule.From("Menge"),
            Values = new Dictionary<string, ValueRule> { ["Einheit"] = ValueRule.From("Einheit") with { Replacements = "Einheiten" } },
        };
        await CreateAsync(context, admin, LineName, "Artikeletiketten aus den Dateien der Fertigungsplanung", new AutomationDefinition
        {
            Source = new SourceDefinition { Kind = SourceKind.Folder, Folder = new FolderSource { Root = root, Path = "linie3", Pattern = "*.csv" } }, Format = new FormatDefinition(), Steps = [step], RunAs = places.Account,
        }, ("artikel_0712.csv", LineFile), start: true, ct);
    }

    private static async Task DeliveriesAsync(DemoContext context, IAccess admin, DemoPlaces places, CancellationToken ct)
    {
        var parcel = new PrintStep
        {
            Name = "Paket", Conditions = [new FieldCondition("versandart", ConditionOperator.Equals, "Paket")], Template = ValueRule.Of(await places.TemplateAsync("Versand/Versandetikett", ct)), Printer = ValueRule.Of(await places.PrinterAsync("Versand Tor 1", ct)),
            JobName = new ValueRule { Source = "Lieferung {lieferung}" },
            Values = new Dictionary<string, ValueRule>
            {
                ["Empfänger"] = ValueRule.From("empfaenger.name"), ["Straße"] = ValueRule.From("empfaenger.strasse"), ["Ort"] = new() { Source = "{empfaenger.plz} {empfaenger.ort}" }, ["Sendung"] = ValueRule.From("packstuecke.sendung"),
                ["Gewicht"] = ValueRule.From("packstuecke.gewicht"), ["Packstück"] = new() { Source = "{packstuecke.nummer}/{$records}" },
            },
        };
        var automation = await CreateAsync(context, admin, "Versandetiketten der Auftragsabwicklung", "Ein Etikett je Packstück, sobald eine Lieferung gepackt ist", new AutomationDefinition
        {
            Source = new SourceDefinition { Kind = SourceKind.Http, Http = new HttpSource() }, Format = new FormatDefinition { Kind = InputFormat.Json, RecordPath = "packstuecke" },
            Steps = [parcel, parcel with { Name = "Spedition", Conditions = [new FieldCondition("versandart", ConditionOperator.Equals, "Spedition")], Printer = ValueRule.Of(await places.PrinterAsync("Versand Tor 2", ct)) }],
            Reply = new ReplyDefinition { Answer = AnswerTime.Printed }, RunAs = places.Account,
        }, ("lieferung.json", Shipment), start: true, ct);

        var inputs = new[] { Shipment, Shipment.Replace("48217", "48221", StringComparison.Ordinal).Replace("\"Paket\"", "\"Spedition\"", StringComparison.Ordinal), Shipment.Replace("48217", "48225", StringComparison.Ordinal).Replace("4,2", "4,9", StringComparison.Ordinal) };
        await context.Get<RunStore>().AddAsync(automation.Id, new RepeatRule(RepeatHandling.Skip, 24), [.. inputs.Select((text, i) => new Delivery { Key = $"demo-{i}", Bytes = Encoding.UTF8.GetBytes(text), Name = "lieferung.json", Sender = "192.168.10.21" })], ct: ct);
    }

    private static async Task ScaleAsync(DemoContext context, IAccess admin, DemoPlaces places, CancellationToken ct)
    {
        var automation = await CreateAsync(context, admin, "Waage Wareneingang", "Die Waage schickt nach jeder Wägung eine Zeile", new AutomationDefinition
        {
            Source = new SourceDefinition { Kind = SourceKind.Tcp, Tcp = new TcpSource { Port = 9210, End = MessageEnd.Text, Answer = false } },
            Format = new FormatDefinition
            {
                Kind = InputFormat.Text, Fields =
                [
                    new TextField { Name = "Lieferant", Find = TextFind.Between, After = "LF:", Before = ";" }, new TextField { Name = "Netto", Find = TextFind.Between, After = "NET:", Before = "kg" },
                ],
            },
            Steps = [new PrintStep { Template = ValueRule.Of(await places.TemplateAsync("Lager/Wareneingang", ct)), Printer = ValueRule.Of(await places.PrinterAsync("Wareneingang", ct)), Values = new Dictionary<string, ValueRule> { ["Menge"] = ValueRule.From("Netto") } }],
            Repeats = RepeatHandling.Print, RunAs = places.Account,
        }, ("waage.txt", "LF:Stahlkontor Weser;NET:  250 kg"), start: true, ct);
        await context.Get<AutomationService>().StopAsync(admin, automation.Id, ct);
    }

    private static async Task MorningAsync(DemoContext context, IAccess admin, DemoPlaces places, CancellationToken ct) => await CreateAsync(context, admin, "Tagesetiketten Kühlhaus", "Jeden Werktag vor Schichtbeginn", new AutomationDefinition
    {
        Source = new SourceDefinition { Kind = SourceKind.Schedule, Schedule = new ScheduleSource { Times = ["05:30"], Days = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday] } },
        Format = new FormatDefinition { Kind = InputFormat.None },
        Steps = [new PrintStep { Template = ValueRule.Of(await places.TemplateAsync("Lager/Lagerplatz", ct)), Printer = ValueRule.Of(await places.PrinterAsync("Kühlhaus", ct)), Quantity = ValueRule.Of("4"), Values = new Dictionary<string, ValueRule> { ["Platz"] = ValueRule.Of("K-01"), ["Halle"] = ValueRule.Of("3") } }],
        Repeats = RepeatHandling.Print, RunAs = places.Account,
    }, null, start: true, ct);

    private static async Task MeasurementsAsync(DemoContext context, IAccess admin, DemoPlaces places, CancellationToken ct) => await CreateAsync(context, admin, "Prüfplaketten aus den Messwerten", "Je bestandener Prüfung eine Plakette", new AutomationDefinition
    {
        Source = new SourceDefinition { Kind = SourceKind.Database, Database = new DatabaseTableSource { ConnectionId = await places.ConnectionAsync("Prüfstand", ct) ?? "", Table = "ergebnisse", Selection = RowSelection.Flag, KeyColumn = "nr" } },
        Format = new FormatDefinition { Kind = InputFormat.Json },
        Steps = [new PrintStep { Template = ValueRule.Of(await places.TemplateAsync("Produktion/Qualitätssicherung/Prüfplakette", ct)), Conditions = [new FieldCondition("ergebnis", ConditionOperator.Equals, "bestanden")] }],
        Repeats = RepeatHandling.Print, RunAs = places.Account,
    }, null, start: false, ct);

    private static async Task<AutomationDetail> CreateAsync(DemoContext context, IAccess admin, string name, string description, AutomationDefinition definition, (string Name, string Text)? sample, bool start, CancellationToken ct)
    {
        var service = context.Get<AutomationService>();
        var automation = await service.CreateAsync(admin, new AutomationInput { Name = name, Description = description, Definition = definition }, ct);
        if (sample is { } example) await service.SetSampleAsync(admin, automation.Id, example.Name, Encoding.UTF8.GetBytes(example.Text), ct);
        if (definition.Source.Kind == SourceKind.Http) automation = (await service.RenewKeyAsync(admin, automation.Id, ct: ct)).Automation;
        return start ? await service.ActivateAsync(admin, automation.Id, (await service.GetAsync(admin, automation.Id, ct)).Version, false, ct) : automation;
    }

    /// <summary>Kennungen aus den Beispieldaten der anderen Module.</summary>
    private sealed class DemoPlaces(DemoContext context, IAccess admin)
    {
        public RunAsAccount Account { get; } = new(PrincipalKind.User, admin.Actor.ToRef().Id!);

        public async Task<string> TemplateAsync(string path, CancellationToken ct) => (await context.Get<ILibrary>().FindAsync(admin, path, ct)).Id;

        public async Task<string> PrinterAsync(string name, CancellationToken ct) => await FindAsync("printers", name, ct) ?? throw new InvalidOperationException($"Beispieldrucker „{name}“ fehlt.");

        public Task<string?> ConnectionAsync(string name, CancellationToken ct) => FindAsync("variables_connections", name, ct);

        private Task<string?> FindAsync(string table, string name, CancellationToken ct) => context.Get<Db>().ReadAsync(r => r.FirstAsync<string>($"SELECT id FROM {table} WHERE name = @name", new { name }), ct);
    }
}

/// <summary>
/// Ausführungen der letzten Wochen zu den Druckaufträgen, die der gestellte Verlauf dieser Automatik zuschreibt. Läuft nach den Aufträgen; Eingabe und
/// Werte entstehen aus ihnen, damit beides zusammenpasst.
/// </summary>
public sealed class AutomationHistoryDemo : IDemoSeeder
{
    /// <inheritdoc/>
    public int Order => 950;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var db = context.Get<Db>();
        var content = context.Get<IContentStore>();
        var now = context.Get<Clock>().Now;
        var runAs = (await context.AsAsync(DemoAccounts.Administrator, ct)).Actor.ToRef().ToColumn();
        await db.WriteAsync(async tx =>
        {
            var id = await tx.FirstAsync<string>("SELECT id FROM automation_automations WHERE name = @name", new { name = AutomationDemo.LineName });
            if (id is null) return;
            var jobs = await tx.QueryAsync<JobRow>(
                """
                SELECT j.id, j.state, j.file_id, j.file_name, j.printer_id, j.printer_name, j.labels, j.created_at, j.changed_at, j.error, i.input
                FROM print_jobs j LEFT JOIN print_job_inputs i ON i.job_id = j.id
                WHERE j.origin_id = @id AND j.state IN ('printed', 'failed', 'canceled') ORDER BY j.created_at, j.id
                """, new { id });
            var number = 0;
            foreach (var job in jobs)
            {
                number++;
                var input = SetzereiJson.Read<PrintInput>(job.Input);
                IReadOnlyList<IReadOnlyDictionary<string, string>> records = input?.Records ?? (input is null ? [] : [input.Values]);
                var kept = job.CreatedAt > now.AddDays(-14) && records.Count > 0;
                var text = Encoding.UTF8.GetBytes("Artikel;Bezeichnung;Einheit;Menge\r\n" + string.Concat(records.Select(r => string.Join(';', r.GetValueOrDefault("Artikel"), r.GetValueOrDefault("Bezeichnung"), r.GetValueOrDefault("Einheit"), "1") + "\r\n")));
                var plan = new PrintPlan([new PlannedJob { Step = 0, FirstRecord = 1, Template = new NamedRef(job.FileId!, job.FileName!), Printer = job.PrinterId, Quantity = 1, Copies = input?.Copies ?? 1, JobName = "", Records = records, Numbers = [.. Enumerable.Range(1, records.Count)] }],
                    records.Count, 0, records.Count > 0 ? records[0] : new Dictionary<string, string>());
                var run = Ids.New();
                await tx.ExecuteAsync(
                    """
                    INSERT INTO automation_runs (id, automation_id, number, state, is_open, trial, delivery_key, acknowledged, input_sha256, input_size, input_name, definition, run_as, plan_sha256,
                        received_at, started_at, finished_at, attempts, next_attempt_at, records, skipped, jobs, accepted, labels, printed, error)
                    VALUES (@run, @id, @number, @state, 0, 0, @run, 1, @sha, @size, @name, 1, @runAs, @plan, @received, @CreatedAt, @ChangedAt, 1, @received, @records, 0, 1, 1, @Labels, @printed, @error)
                    """, new
                    {
                        run, id, number, state = job.State == "printed" ? "done" : "failed", sha = kept ? await content.PutAsync(tx, text) : null, size = text.LongLength, name = $"artikel_{number:0000}.csv", runAs,
                        plan = kept ? await content.PutAsync(tx, JsonSerializer.SerializeToUtf8Bytes(plan, SetzereiJson.Column)) : null, received = job.CreatedAt.AddSeconds(-3), job.CreatedAt, job.ChangedAt, records = Math.Max(1, records.Count), job.Labels,
                        printed = job.State == "printed" ? job.Labels : 0, error = job.State == "printed" ? null : SetzereiJson.Write(Runner.NotPrinted(1, 1, new LocalizedText("printing.confirmedNotPrinted"), job.Id)),
                    });
                await tx.ExecuteAsync(
                    """
                    INSERT INTO automation_run_jobs (run_id, number, step, first_record, state, template_id, template_name, printer_id, printer_name, labels, submitted_at, job_id)
                    VALUES (@run, 1, 1, 1, @State, @FileId, @FileName, @PrinterId, @PrinterName, @Labels, @CreatedAt, @Id)
                    """, new { run, job.State, job.FileId, job.FileName, job.PrinterId, job.PrinterName, job.Labels, job.CreatedAt, job.Id });
            }
            await tx.ExecuteAsync("UPDATE automation_automations SET run_count = @number, last_run_at = @last WHERE id = @id", new { id, number, last = jobs.Count > 0 ? jobs[^1].CreatedAt : (DateTimeOffset?)null });
        }, ct);
    }

    private sealed record JobRow
    {
        public string Id { get; set; } = "";
        public string State { get; set; } = "";
        public string? FileId { get; set; }
        public string? FileName { get; set; }
        public string? PrinterId { get; set; }
        public string? PrinterName { get; set; }
        public int Labels { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset ChangedAt { get; set; }
        public string? Error { get; set; }
        public string? Input { get; set; }
    }
}
