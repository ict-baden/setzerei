// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Printing;

namespace Setzerei.Tests.Automation;

/// <summary>
/// Misst Automatiken mit den Zeiten des echten Betriebs: Eingaben über HTTP an mehrere Automatiken, viele Dateien in einem Ordner und eine große
/// Datei. Gezählt wird, bis die Aufträge an die simulierten Drucker übertragen und die Ausführungen abgeschlossen sind.
/// </summary>
internal static class AutomationThroughput
{
    public static async Task RunAsync(DatabaseKind kind, int inputs, int automations, int callers)
    {
        var reported = 0L;
        await using var server = await AutomationServer.StartAsync(kind, s =>
        {
            s.AddSingleton(new QueueTimes());
            s.AddSingleton(new EngineTimes());
        });
        for (var i = 2; i <= automations; i++) await server.AddPrinterAsync($"Versand {i}");
        await server.SettingsAsync("automation.runs", new { parallel = Math.Clamp(automations, 4, 32), maxInputMegabytes = 50, keepDays = 90, keepInputDays = 14 });
        Console.WriteLine($"{kind}: {automations} Automatiken, {callers} Aufrufer, {Environment.ProcessorCount} Prozessoren");

        await HttpAsync("HTTP, Antwort sofort", AnswerTime.Accepted, inputs, callers);
        await HttpAsync("HTTP, Antwort nach dem Druck", AnswerTime.Printed, inputs / 4, callers);
        await FilesAsync(Math.Min(inputs / 4, 2000));
        await LargeFileAsync(Math.Min(inputs * 2, 10000));

        async Task HttpAsync(string title, AnswerTime answer, int count, int parallel)
        {
            var targets = new List<(string Id, string? Key)>();
            for (var i = 1; i <= automations; i++) targets.Add(await server.ActivateAsync(server.Http(answer) with { Steps = [AutomationServer.Step(printer: $"Versand {i}")] }, $"{title} {i}"));
            await SendAsync(targets.Count * 3, -1_000_000); // aufwärmen
            await ClosedAsync();
            var watch = Stopwatch.StartNew();
            var times = await SendAsync(count, 0);
            var accepted = watch.Elapsed.TotalSeconds;
            await ClosedAsync();
            var closed = watch.Elapsed.TotalSeconds;
            Array.Sort(times);
            Console.WriteLine($"  {title}: {count} Eingaben, angenommen {count / accepted:0}/s, gedruckt {count / closed:0}/s; Antwortzeit Mitte {times[count / 2]:0} ms, 95 % {times[count * 95 / 100]:0} ms, höchstens {times[^1]:0} ms");
            await ReportAsync();

            async Task<double[]> SendAsync(int number, int offset)
            {
                var next = -1;
                var took = new double[number];
                await Task.WhenAll(Enumerable.Range(0, parallel).Select(_ => Task.Run(async () =>
                {
                    while (Interlocked.Increment(ref next) is var i && i < number)
                    {
                        var start = Stopwatch.GetTimestamp();
                        var body = $$"""{"Artikel":"{{Math.Abs(offset) + i}}"}""";
                        // Jeder Aufrufer versucht es wie ein echtes Programm wieder, solange die Warteschlange voll ist.
                        while (true)
                        {
                            var response = await server.SendAsync(targets[i % targets.Count], body);
                            if ((int)response.Status is 200 or 202) break;
                            if ((int)response.Status != 503) throw new InvalidOperationException(response.Text);
                            await Task.Delay(100);
                        }
                        took[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    }
                })));
                return took;
            }
        }

        async Task FilesAsync(int count)
        {
            for (var i = 0; i < count; i++) server.Drop($"{i:D6}.csv", $"Artikel;Menge\n{i};1\n");
            var watch = Stopwatch.StartNew();
            await server.ActivateAsync(server.Folder(), "Ordner");
            await ClosedAsync(count);
            Console.WriteLine($"  Ordner: {count} Dateien mit je einem Etikett nacheinander, {count / watch.Elapsed.TotalSeconds:0}/s");
            await ReportAsync();
        }

        async Task LargeFileAsync(int records)
        {
            var text = new StringBuilder("Artikel;Menge\n");
            for (var i = 0; i < records; i++) text.Append(CultureInfo.InvariantCulture, $"{i};1\n");
            var folder = Directory.CreateDirectory(Path.Combine(server.Root, "gross")).FullName;
            await File.WriteAllTextAsync(Path.Combine(folder, "gross.csv"), text.ToString());
            var watch = Stopwatch.StartNew();
            await server.ActivateAsync(server.Folder(f => f with { Path = "gross" }), "Große Datei");
            await ClosedAsync(1);
            Console.WriteLine($"  Eine Datei mit {records} Datensätzen: {watch.Elapsed.TotalSeconds:0.0} s, {records / watch.Elapsed.TotalSeconds:0} Etiketten/s");
            await ReportAsync();
        }

        // Wartet, bis alles abgeschlossen ist und seit dem letzten Bericht mindestens so viele Ausführungen dazukamen.
        async Task ClosedAsync(int atLeast = 0)
        {
            for (var i = 0; i < 12000; i++)
            {
                var (open, closed) = await CountAsync();
                if (open == 0 && closed - reported >= atLeast) return;
                await Task.Delay(50);
            }
            Console.WriteLine("  Abbruch: nach zehn Minuten sind noch Ausführungen offen");
        }

        async Task<(long Open, long Closed)> CountAsync() => await server.Server.Db.ReadAsync(async r =>
            (await r.ScalarAsync<long>("SELECT COUNT(*) FROM automation_runs WHERE is_open = 1"), await r.ScalarAsync<long>("SELECT COUNT(*) FROM automation_runs WHERE is_open = 0")));

        async Task ReportAsync()
        {
            reported = (await CountAsync()).Closed;
            var bad = await server.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM automation_runs WHERE state <> 'done'"));
            if (bad > 0) Console.WriteLine($"    davon nicht in Ordnung: {bad}");
        }
    }
}
