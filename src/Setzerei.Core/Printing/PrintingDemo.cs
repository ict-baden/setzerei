// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.History;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printing;

/// <summary>
/// Zwei Monate Druck mit den Vorlagen und Druckern der Demo: fertige, abgebrochene, gescheiterte und nachgedruckte Aufträge, dazu einige offene.
/// Die alten laufen über dieselben Dienste wie im Betrieb, nur mit gestellter Uhr und ohne Gerät; so passen Warteschlange, Verlauf und Auswertung
/// zusammen. Die ersten offenen druckt der Server gleich nach dem Start auf die simulierten Drucker.
/// </summary>
public sealed class PrintingDemo : IDemoSeeder
{
    /// <summary>So viele Tage reicht der Verlauf zurück.</summary>
    internal const int Days = 62;

    private static readonly string[] Reasons = ["Etikett beim Aufkleben beschädigt", "Palette neu gepackt", "Druckbild zu blass"];
    private static readonly string[] Towns = ["34117 Kassel", "28195 Bremen", "4020 Linz", "89073 Ulm", "18055 Rostock", "5000 Aarau", "99084 Erfurt", "8010 Graz"];
    private static readonly string[] Streets = ["Lindenstraße 14", "Am Speicher 3", "Werkstraße 27", "Gartenweg 8", "Industriering 112", "Hafenstraße 41"];
    private static readonly string[] Customers = ["Sanitärhaus Ahrend", "Technik Birkner", "Brunnenbau Dorn", "Heizung Falk", "Gartenhof Igel", "Werkzeug Krämer", "Pumpen Oster", "Anlagenbau Pohl"];
    private static readonly (string Number, string Name, string Unit)[] Articles =
        [("FM-10042", "Kugellager 12 mm", "Stück"), ("FM-10043", "Kugellager 15 mm", "Stück"), ("FM-10110", "Distanzhülse Messing", "Satz"), ("FM-10310", "Linsenfassung M42", "Stück"), ("FM-10388", "Federscheibe Edelstahl", "Satz")];

    /// <summary>
    /// Wer was wo druckt. <paramref name="User"/> ist ein Beispielkonto oder, mit Leerzeichen oder groß geschrieben, der Name eines Programms;
    /// <paramref name="Values"/> liefert die Werte eines Datensatzes.
    /// </summary>
    private sealed record Kind(
        string Template, string[] Printers, int Weight, int MaxRecords, PrintSource Source, string User, string Computer, PrintOriginRef? Origin, Func<Random, int, Dictionary<string, string>> Values);

    private static readonly Kind[] Kinds =
    [
        new("Versand/Versandetikett", ["Versand Tor 1", "Versand Tor 2", "Versand Tor 3"], 9, 14, PrintSource.Api, "ERP", "ERP-01", null, (r, i) => new()
        {
            ["Empfänger"] = Pick(r, Customers), ["Straße"] = Pick(r, Streets), ["Ort"] = Pick(r, Towns), ["Sendung"] = $"34021234{r.Next(10_000_000, 99_999_999)}{r.Next(10, 99)}", ["Gewicht"] = $"{r.Next(1, 28)},{r.Next(0, 10)}",
            ["Packstück"] = $"{i}/{i}",
        }),
        new("Produktion/Typenschild", ["Linie 1 Typenschild", "Linie 2 Typenschild"], 5, 24, PrintSource.WebApp, DemoAccounts.Operator, "LINIE-1", new PrintOriginRef("webapp", "demo", "Typenschilder Montage"), (r, _) => new()
        {
            ["Typ"] = $"NF-{r.Next(12, 40) * 10} {(r.Next(2) == 0 ? "S" : "M")}", ["Baujahr"] = "2026",
        }),
        new("Lager/Artikeletikett", ["Linie 3 Karton"], 6, 30, PrintSource.Automation, "Ordner Linie 3", "LINIE-3", new PrintOriginRef("trigger", "demo", "Ordner Linie 3"), (r, _) =>
        {
            var (number, name, unit) = Pick(r, Articles);
            return new() { ["Artikel"] = number, ["Bezeichnung"] = name, ["Einheit"] = unit };
        }),
        new("Lager/Lagerplatz", ["Wareneingang", "Kühlhaus"], 3, 12, PrintSource.Web, DemoAccounts.Operator, "LAGER-02", null, (r, i) => new() { ["Platz"] = $"{(char)('A' + r.Next(6))}-{r.Next(1, 15):00}-{i:00}", ["Halle"] = $"{r.Next(1, 4)}" }),
        new("Produktion/Qualitätssicherung/Prüfplakette", ["Prüfplatz"], 2, 8, PrintSource.Web, DemoAccounts.Approver, "LABOR-01", null, (r, _) => new() { ["Monat"] = $"{r.Next(1, 13):00}", ["Jahr"] = "27", ["Prüfer"] = "FS" }),
        new("Lager/Wareneingang", ["Wareneingang"], 2, 3, PrintSource.Client, DemoAccounts.Operator, "LAGER-02", null, (r, _) => new() { ["Lieferant"] = Pick(r, Customers), ["Menge"] = $"{r.Next(1, 40) * 25}" }),
        new("Versand/Adressaufkleber", ["Versand Tor 2"], 1, 2, PrintSource.Web, DemoAccounts.Designer, "BUERO-05", null, (r, _) => new() { ["Name"] = Pick(r, Customers), ["Straße"] = Pick(r, Streets), ["Ort"] = Pick(r, Towns) }),
    ];

    /// <inheritdoc/>
    public int Order => 900;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var random = new Random(23); // gleiche Aufträge bei jedem Start
        var now = context.Get<Clock>().Now;
        var zone = (await context.Get<ISettings>().GetAsync<GeneralSettings>(ct)).Zone();
        var people = new Dictionary<string, IAccess>(StringComparer.Ordinal);
        foreach (var user in Kinds.Select(k => k.User).Distinct()) people[user] = context.UserIds.ContainsKey(user) ? await context.AsAsync(user, ct) : context.Get<IAccessFactory>().System(user);

        // Der Verlauf führt zu der Automatik und der Web-Anwendung, die es hier wirklich gibt.
        var origins = await context.Get<Db>().ReadAsync(r => r.QueryAsync<PrintOriginRef>("SELECT 'trigger' AS kind, id, name FROM automation_automations UNION ALL SELECT 'webapp' AS kind, id, name FROM webapps_apps"), ct);
        var kinds = Kinds.Select(k => k.Origin is { } origin ? k with { Origin = origins.FirstOrDefault(o => o.Kind == origin.Kind && o.Name == origin.Name) ?? origin } : k).ToArray();

        var anna = await context.AsAsync(DemoAccounts.Administrator, ct);
        var past = new Past(context, now);
        var pick = kinds.SelectMany(k => Enumerable.Repeat(k, k.Weight)).ToArray();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var number = 48_200;
        for (var day = today.AddDays(-Days); day <= today; day = day.AddDays(1))
        {
            var count = day == today ? 9 : day.DayOfWeek switch { DayOfWeek.Sunday => 0, DayOfWeek.Saturday => 2, _ => 7 + random.Next(6) };
            foreach (var at in Enumerable.Range(0, count).Select(_ => Moment(day)).Order().ToList())
            {
                var kind = pick[random.Next(pick.Length)];
                past.Time.Now = at;
                var job = await past.Jobs.SubmitAsync(people[kind.User], RequestFor(kind, random, number += random.Next(1, 9)), ct);
                var luck = random.Next(100);
                await past.EndAsync(job.Id, luck < 2 ? PrintJobState.Canceled : luck < 5 ? PrintJobState.Failed : luck == 5 ? PrintJobState.Unclear : PrintJobState.Printed, day < today || at < now.AddMinutes(-20), people[DemoAccounts.Operator], ct);
                var failed = luck is >= 2 and < 5;
                if (!failed && random.Next(24) != 0) continue;
                if (at.AddMinutes(9) > now) continue;
                past.Time.Now = at.AddMinutes(9);
                var again = await past.Jobs.ReprintAsync(anna, job.Id, new ReprintRequest { Reason = failed ? null : Pick(random, Reasons) }, ct);
                await past.EndAsync(again.Id, PrintJobState.Printed, true, people[DemoAccounts.Operator], ct);
            }
        }

        // Die Länge der Vergangenheit hängt von Wochentag und Uhrzeit ab. Offene Aufträge haben eine eigene Folge, sonst wären sie jeden Tag andere.
        random = new Random(24);

        // Bei einem ist noch offen, ob er gedruckt wurde.
        past.Time.Now = now.AddMinutes(-12);
        var open = await past.Jobs.SubmitAsync(people["ERP"], RequestFor(kinds[0] with { Printers = ["Versand Tor 2"] }, random, number += random.Next(1, 9)), ct);
        await past.EndAsync(open.Id, PrintJobState.Unclear, false, people[DemoAccounts.Operator], ct);

        // Offene Aufträge: Die ersten druckt der Server gleich nach dem Start, die übrigen warten auf ihren Drucker, ihre Zeit oder eine Freigabe.
        // Eigene Zahlenfolge: Der Verlauf davor verbraucht je nach Wochentag verschieden viele Zahlen, die offenen Aufträge sollen jeden Tag gleich aussehen.
        random = new Random(29);
        var printing = context.Get<PrintJobService>();
        var steady = new Random(11); // unabhängig vom Wochentag, von dem abhängt, wie viele Aufträge vorher kamen
        foreach (var (kind, printer, hold) in new[]
        {
            (kinds[0], "Versand Tor 1", null), (kinds[2], "Linie 3 Karton", null), (kinds[5], "Wareneingang", null), (kinds[0], "Versand Tor 3", null), (kinds[0], "Versand Tor 3", null), (kinds[1], "Linie 2 Typenschild", null),
            (kinds[3], "Kühlhaus", null), (kinds[4], "Prüfplatz", null), (kinds[1], "Linie 1 Typenschild", "Wartet auf die Freigabe der Charge"), (kinds[6], "Versand Tor 2", ""),
        })
        {
            var request = RequestFor(kind with { Printers = [printer] }, steady, number += steady.Next(1, 9));
            var job = await printing.SubmitAsync(people[kind.User], hold is { Length: 0 } ? request with { HoldUntil = now.AddHours(6) } : request, ct);
            if (hold is { Length: > 0 }) await printing.ControlAsync(context.System, job.Id, PrintJobAction.Hold, hold, ct);
        }

        DateTimeOffset Moment(DateOnly day)
        {
            if (day == today) return now.AddMinutes(-4 - (random.NextDouble() * 330));
            var local = day.ToDateTime(new TimeOnly(6, 0)).AddMinutes(random.Next(11 * 60)).AddSeconds(random.Next(60));
            return new DateTimeOffset(local, zone.GetUtcOffset(local));
        }
    }

    private static T Pick<T>(Random random, T[] list) => list[random.Next(list.Length)];

    private static PrintRequest RequestFor(Kind kind, Random random, int number)
    {
        var records = Math.Max(1, (int)(kind.MaxRecords * Math.Pow(random.NextDouble(), 2)));
        return new()
        {
            Template = kind.Template, Printer = Pick(random, kind.Printers), Source = kind.Source, Origin = kind.Origin, Computer = kind.Computer, Copies = random.Next(6) == 0 ? 2 : 1,
            Records = [.. Enumerable.Range(1, records).Select(i => kind.Values(random, i))],
            JobName = $"{kind.Template[(kind.Template.LastIndexOf('/') + 1)..]} {number}",
            Metadata = new Dictionary<string, string> { ["Auftrag"] = number.ToString(System.Globalization.CultureInfo.InvariantCulture), ["Kostenstelle"] = kind.Source == PrintSource.Api ? "4100" : "2300" },
        };
    }

    /// <summary>Die Druckdienste noch einmal, mit einer Uhr, die sich stellen lässt. Es wird nichts gesendet: Den Ablauf schreibt <see cref="EndAsync"/>.</summary>
    private sealed class Past
    {
        private readonly DemoContext _context;
        private readonly PrintJobStore _store;

        public Past(DemoContext context, DateTimeOffset now)
        {
            _context = context;
            Time = new SetTime { Now = now };
            var clock = new Clock(Time);
            _store = ActivatorUtilities.CreateInstance<PrintJobStore>(context.Services, clock, ActivatorUtilities.CreateInstance<EventLog>(context.Services, clock));
            Jobs = ActivatorUtilities.CreateInstance<PrintJobService>(context.Services, clock, _store, ActivatorUtilities.CreateInstance<PrintDataBuilder>(context.Services, clock));
        }

        public SetTime Time { get; }

        public PrintJobService Jobs { get; }

        /// <summary>
        /// Bringt einen Auftrag in seinen letzten Zustand. Gescheitert ist einer, bei dem die Verbindung abbrach und <paramref name="user"/> am Drucker
        /// nichts fand; ohne <paramref name="confirmed"/> hat noch niemand nachgesehen.
        /// </summary>
        public Task EndAsync(string id, PrintJobState to, bool confirmed, IAccess user, CancellationToken ct) => _context.Get<Db>().WriteAsync(async tx =>
        {
            var start = Time.Now;
            var job = await PrintJobStore.FindAsync(tx, id) ?? throw new InvalidOperationException($"Auftrag {id} fehlt.");
            if (to == PrintJobState.Canceled)
            {
                Time.Now = start.AddSeconds(40);
                await _store.ChangeAsync(tx, job, to, new JobEvent("cancel") { Actor = PrincipalRef.FromColumn(job.CreatedBy) });
                return;
            }
            job.Attempts = 1;
            Time.Now = start.AddSeconds(1);
            await _store.ChangeAsync(tx, job, PrintJobState.Sending, new JobEvent("sending") { Details = new Dictionary<string, object?> { ["printer"] = job.PrinterName } });
            if (to is PrintJobState.Unclear or PrintJobState.Failed)
            {
                Time.Now = start.AddSeconds(9);
                var error = PrintingErrors.Interrupted.Info(("sent", job.DataSize / 3), ("total", job.DataSize));
                job.Error = SetzereiJson.Write(error);
                await _store.ChangeAsync(tx, job, PrintJobState.Unclear, new JobEvent("unclear") { Error = error });
                if (!confirmed) return;
                Time.Now = start.AddMinutes(6);
                job.ConfirmedBy = user.Actor.ToRef().ToColumn();
                var printed = to == PrintJobState.Unclear;
                job.Error = printed ? null : SetzereiJson.Write(PrintingErrors.ConfirmedNotPrinted.Info());
                await _store.ChangeAsync(tx, job, printed ? PrintJobState.Printed : PrintJobState.Failed, new JobEvent(printed ? "confirmPrinted" : "confirmNotPrinted") { Actor = user.Actor.ToRef() });
                return;
            }
            Time.Now = start.AddSeconds(2 + (job.Labels / 10));
            job.SentAt = Time.Now.ToUnixTimeMilliseconds();
            await _store.ChangeAsync(tx, job, PrintJobState.Sent, new JobEvent("sent"));
            Time.Now = start.AddSeconds(4 + job.Labels);
            await _store.ChangeAsync(tx, job, to, new JobEvent("printed"));
        }, ct);
    }

    /// <summary>Uhr, die steht, bis jemand sie stellt.</summary>
    private sealed class SetTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
