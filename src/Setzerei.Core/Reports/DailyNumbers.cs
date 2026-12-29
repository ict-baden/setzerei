// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using Setzerei.Core.Data;
using Setzerei.Core.History;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Reports;

/// <summary>
/// Führt die Tageszahlen in der Transaktion des Verlaufs. Der Beitrag eines Auftrags folgt allein aus seiner Zeile: Ändert sie sich, wird der alte
/// Beitrag abgezogen und der neue gezählt. So stimmen die Zahlen auch, wenn ein unklarer Auftrag später bestätigt wird.
/// </summary>
internal sealed class DailyNumbers(ISettings settings) : IHistoryNumbers
{
    public async Task JobChangedAsync(DbTx tx, JobRow? before, JobRow after)
    {
        var old = before is null ? null : RowOf(before);
        // Der Tag bleibt, wie er zuerst gezählt wurde: Eine andere Zeitzone des Servers verschiebt keine alten Zahlen.
        after.CountedDay = after.CountedDay is { } day && before?.CreatedAt == after.CreatedAt ? day : await DayAsync(tx, after.CreatedAt);
        var current = RowOf(after);
        if (old == current) return;
        foreach (var row in new[] { old is null ? null : old with { Labels = -old.Labels, Jobs = -old.Jobs, Errors = -old.Errors }, current }.OfType<DailyRow>().OrderBy(r => r.Id, StringComparer.Ordinal))
        {
            await AddAsync(tx, row);
        }
    }

    public async Task ErrorAsync(DbTx tx, EventRow row)
    {
        var day = await DayAsync(tx, row.At);
        var template = KeyOf(row.FileId, row.FileName);
        var printer = KeyOf(row.PrinterId, row.PrinterName);
        await tx.ExecuteAsync(
            """
            INSERT INTO report_errors (id, day, type, error, source, template, template_name, printer, printer_name, printer_group_id, computer, errors)
            VALUES (@id, @day, @Type, @ErrorKey, @Source, @template, @FileName, @printer, @PrinterName, @PrinterGroupId, @Computer, 1)
            ON CONFLICT (id) DO UPDATE SET errors = report_errors.errors + 1, printer_name = excluded.printer_name, template_name = excluded.template_name
            """,
            new { id = Hash(day.ToString(System.Globalization.CultureInfo.InvariantCulture), row.Type, row.ErrorKey, row.Source, template, printer, row.PrinterGroupId, row.Computer), day, row.Type, row.ErrorKey, row.Source, template, row.FileName, printer, row.PrinterName, row.PrinterGroupId, row.Computer });
    }

    /// <summary>Nimmt Personen aus Tageszahlen vor <paramref name="before"/>; die Zeilen verschmelzen mit denen ohne Person.</summary>
    public static async Task<int> AnonymizeAsync(DbTx tx, int before, int limit)
    {
        // Löschen und lesen in einem: Was ein anderer gerade dazuzählt, ginge sonst verloren.
        var rows = await tx.QueryAsync<StoredRow>("DELETE FROM report_daily WHERE id IN (SELECT id FROM report_daily WHERE person_kind = 'user' AND day < @before ORDER BY id LIMIT @limit) RETURNING *", new { before, limit });
        foreach (var row in rows.Select(r => r.ToRow() with { PersonKind = null, Person = null, PersonName = null }).OrderBy(r => r.Id, StringComparer.Ordinal)) await AddAsync(tx, row);
        return rows.Count;
    }

    /// <summary>Kennung eines Dings; ohne Kennung (nur am Arbeitsplatz bekannt) zählt der Name.</summary>
    public static string? KeyOf(string? id, string? name) => !string.IsNullOrEmpty(id) ? id : string.IsNullOrEmpty(name) ? null : "~" + NameKey.Of(name);

    private static Task<int> AddAsync(DbTx tx, DailyRow row) => row is { Labels: 0, Jobs: 0, Errors: 0 } ? Task.FromResult(0) : tx.ExecuteAsync(
        """
        INSERT INTO report_daily (id, day, template, template_name, printer, printer_name, printer_group_id, person_kind, person, person_name, source, origin, origin_name, computer, material, labels, jobs, errors)
        VALUES (@Id, @Day, @Template, @TemplateName, @Printer, @PrinterName, @PrinterGroupId, @PersonKind, @Person, @PersonName, @Source, @Origin, @OriginName, @Computer, @Material, @Labels, @Jobs, @Errors)
        ON CONFLICT (id) DO UPDATE SET labels = report_daily.labels + excluded.labels, jobs = report_daily.jobs + excluded.jobs, errors = report_daily.errors + excluded.errors,
            template_name = excluded.template_name, printer_name = excluded.printer_name, person_name = excluded.person_name, origin_name = excluded.origin_name
        """, row);

    private async Task<int> DayAsync(DbTx tx, DateTimeOffset time) => DayOf(time, (await settings.GetAsync<GeneralSettings>(tx)).Zone());

    /// <summary>Tag eines Zeitpunkts in einer Zeitzone.</summary>
    public static int DayOf(DateTimeOffset time, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time, zone).DateTime).DayNumber;

    private static DailyRow? RowOf(JobRow job)
    {
        if (job.Incomplete || job.CountedDay is not { } day) return null;
        var good = job.StateGroup == "good";
        var bad = job.StateGroup == "bad";
        return !good && !bad ? null : new DailyRow(day, KeyOf(job.TemplateId, job.TemplateName), job.TemplateName, KeyOf(job.PrinterId, job.PrinterName), job.PrinterName, job.PrinterGroupId,
            job.PersonKind, job.PersonId, job.PersonName, job.Source, job.OriginId, job.OriginName, job.Computer, job.MaterialKey, good ? job.Labels : 0, 1, bad ? 1 : 0);
    }

    private static string Hash(params string?[] parts) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(SetzereiJson.Write(parts))).AsSpan(0, 16));

    private sealed record DailyRow(
        int Day, string? Template, string? TemplateName, string? Printer, string? PrinterName, string? PrinterGroupId, string? PersonKind, string? Person, string? PersonName, string Source,
        string? Origin, string? OriginName, string? Computer, string? Material, long Labels, long Jobs, long Errors)
    {
        public string Id => Hash(Day.ToString(System.Globalization.CultureInfo.InvariantCulture), Template, Printer, PrinterGroupId, PersonKind, Person, Source, Origin, Computer, Material);
    }

    private sealed class StoredRow
    {
        public string Id { get; set; } = "";
        public int Day { get; set; }
        public string? Template { get; set; }
        public string? TemplateName { get; set; }
        public string? Printer { get; set; }
        public string? PrinterName { get; set; }
        public string? PrinterGroupId { get; set; }
        public string? PersonKind { get; set; }
        public string? Person { get; set; }
        public string? PersonName { get; set; }
        public string Source { get; set; } = "";
        public string? Origin { get; set; }
        public string? OriginName { get; set; }
        public string? Computer { get; set; }
        public string? Material { get; set; }
        public long Labels { get; set; }
        public long Jobs { get; set; }
        public long Errors { get; set; }

        public DailyRow ToRow() => new(Day, Template, TemplateName, Printer, PrinterName, PrinterGroupId, PersonKind, Person, PersonName, Source, Origin, OriginName, Computer, Material, Labels, Jobs, Errors);
    }
}
