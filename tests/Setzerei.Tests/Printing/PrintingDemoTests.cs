// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;

namespace Setzerei.Tests.Printing;

/// <summary>Beispielaufträge der Demo.</summary>
public sealed class PrintingDemoTests
{
    /// <summary>
    /// Die Vergangenheit ist je nach Wochentag und Uhrzeit verschieden lang. Die angehaltenen Aufträge sind trotzdem immer dieselben, und die
    /// Typenschilder haben mehrere Datensätze, damit ihre Vorschau etwas zu blättern hat.
    /// </summary>
    [Fact]
    public async Task Held_jobs_are_the_same_on_every_day()
    {
        var first = await HeldAsync(TimeSpan.Zero);
        Assert.Equal(2, first.Count);
        Assert.StartsWith("Typenschild", first[0].FileName);
        Assert.True(first[0].Quantity > 1);
        Assert.Equal(first, await HeldAsync(TimeSpan.FromHours(29)));
        Assert.Equal(first, await HeldAsync(TimeSpan.FromHours(75)));
    }

    private static async Task<IReadOnlyList<Held>> HeldAsync(TimeSpan later)
    {
        // Wie die echte Demo: Die Daten entstehen beim Start, bevor die Warteschlangen laufen und die Aufträge der Vergangenheit senden könnten.
        var time = new ShiftedTime();
        time.Advance(later);
        await using var server = await SetzereiFixture.StartEmptyAsync(configure: o => o with { Demo = true }, services: s => s.AddSingleton<TimeProvider>(time));
        return await server.Db.ReadAsync(r => r.QueryAsync<Held>("SELECT file_name, printer_name, quantity, copies FROM print_jobs WHERE state = 'held' ORDER BY id"));
    }

    private sealed record Held
    {
        public string FileName { get; init; } = "";
        public string PrinterName { get; init; } = "";
        public long Quantity { get; init; }
        public long Copies { get; init; }
    }
}
