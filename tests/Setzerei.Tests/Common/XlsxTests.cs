// SPDX-License-Identifier: MIT
using Setzerei.Core;

namespace Setzerei.Tests.Common;

/// <summary>Arbeitsmappen schreiben und lesen.</summary>
public sealed class XlsxTests
{
    [Fact]
    public async Task What_is_written_can_be_read()
    {
        using var target = new MemoryStream();
        var book = await XlsxWriter.StartAsync(target, "Drucker: Halle [1]", [new XlsxColumn("Name"), new XlsxColumn("Sprache", ["ZPL", "EPL"]), new XlsxColumn("Zahl"), new XlsxColumn("Zeit"), new XlsxColumn("An")], TimeZoneInfo.Utc);
        await book.RowAsync("=1+1 <b> & \"Ä\" \u0001 \U0001F600", "ZPL", 12.5m, new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero), true);
        await book.RowAsync(null, "EPL");
        await book.CompleteAsync();
        var bytes = target.ToArray();
        Assert.True(Xlsx.IsWorkbook(bytes));
        var rows = Xlsx.Read(bytes, 10);
        Assert.Equal(["Name", "Sprache", "Zahl", "Zeit", "An"], rows[0].Values);
        Assert.Equal(["=1+1 <b> & \"Ä\"  \U0001F600", "ZPL", "12.5", "2026-03-04 05:06:07", "1"], rows[1].Values);
        Assert.Equal(3, rows[2].Number);
        Assert.Equal(["", "EPL"], rows[2].Values);
        Assert.Equal(2, Xlsx.Read(bytes, 1).Count); // eine mehr als erlaubt, damit der Aufrufer es merkt
    }

    [Fact]
    public void Damaged_books_are_refused()
    {
        Assert.Throws<FormatException>(() => Xlsx.Read([1, 2, 3], 10));
        Assert.Throws<FormatException>(() => Xlsx.Read([(byte)'P', (byte)'K', 3, 4, 0, 0], 10));
    }
}
