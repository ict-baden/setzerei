// SPDX-License-Identifier: MIT
using System.Diagnostics;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Printing;

/// <summary>
/// Misst den Durchsatz mit den Zeiten des echten Betriebs: viele Aufrufer reichen über die Druck-API Aufträge für viele simulierte Drucker ein.
/// Jeder Auftrag wird aus der Vorlage erzeugt, gespeichert und vollständig übertragen. Nur der Netzwerkweg vom Aufrufer zum Server fehlt.
/// </summary>
internal static class Throughput
{
    public static async Task RunAsync(DatabaseKind kind, int jobs, int printers, int callers)
    {
        // Zeiten wie im Betrieb statt der kurzen der Tests
        await using var print = await PrintServer.StartAsync(kind, new QueueTimes());
        var devices = new List<PrinterSimulator> { print.Device };
        for (var i = 2; i <= printers; i++) devices.Add(print.AddPrinter($"Versand {i}").Device);
        var parcel = print.Stubs.Library.Add("Versand/Paketaufkleber", StubTemplates.Parcel());
        var role = await print.Server.BuiltInRoleAsync(BuiltInRoles.Operator);
        var key = (await print.Server.Get<ApiClientService>().CreateAsync(print.System, new ApiClientInput { Name = "Messung", RoleIds = new[] { role }, RequestsPerMinute = 0 })).Key;

        await SubmitAsync(Math.Min(jobs, printers * 5)); // aufwärmen
        await SettledAsync(PrintJobState.Queued, PrintJobState.Sending, PrintJobState.Waiting);
        var printed = devices.Sum(d => d.Jobs.Count);

        var watch = Stopwatch.StartNew();
        var times = await SubmitAsync(jobs);
        var accepted = watch.Elapsed.TotalSeconds;
        await SettledAsync(PrintJobState.Queued, PrintJobState.Sending, PrintJobState.Waiting);
        var sent = watch.Elapsed.TotalSeconds;
        await SettledAsync(PrintJobState.Queued, PrintJobState.Sending, PrintJobState.Waiting, PrintJobState.Sent);
        var confirmed = watch.Elapsed.TotalSeconds;

        var bad = await print.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM print_jobs WHERE state NOT IN ('sent', 'printed')"));
        Array.Sort(times);
        Console.WriteLine($"{kind}: {jobs} Aufträge, {printers} Drucker, {callers} Aufrufer, {Environment.ProcessorCount} Prozessoren");
        Console.WriteLine($"  angenommen {jobs / accepted:0}/s in {accepted:0.0} s, Antwortzeit Mitte {times[jobs / 2]:0} ms, 95 % {times[jobs * 95 / 100]:0} ms, höchstens {times[^1]:0} ms");
        Console.WriteLine($"  gesendet   {jobs / sent:0}/s in {sent:0.0} s, bestätigt nach {confirmed:0.0} s");
        Console.WriteLine($"  an den Druckern angekommen {devices.Sum(d => d.Jobs.Count) - printed}, weder gesendet noch gedruckt {bad}");

        async Task<double[]> SubmitAsync(int count)
        {
            var next = -1;
            var took = new double[count];
            await Task.WhenAll(Enumerable.Range(0, callers).Select(_ => Task.Run(async () =>
            {
                var client = print.Server.Anonymous();
                client.Bearer = key;
                while (Interlocked.Increment(ref next) is var i && i < count)
                {
                    var start = Stopwatch.GetTimestamp();
                    await client.PostAsync("/print/jobs", new { template = parcel.File.Id, printer = $"Versand {(i % printers) + 1}", values = new { Empfaenger = $"Empfänger {i}", Sendung = $"{i:D12}" } }).Ok();
                    took[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }
            })));
            return took;
        }

        async Task SettledAsync(params PrintJobState[] open)
        {
            var names = JsonList.Of([.. open.Select(s => s.ToString().ToLowerInvariant())]);
            for (var i = 0; i < 6000; i++)
            {
                if (await print.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM print_jobs WHERE state {IN names}", new { names })) == 0) return;
                await Task.Delay(50);
            }
            Console.WriteLine("  Abbruch: nach fünf Minuten sind noch Aufträge offen");
        }
    }
}
