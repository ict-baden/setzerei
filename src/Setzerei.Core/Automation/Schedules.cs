// SPDX-License-Identifier: MIT
using System.Globalization;

namespace Setzerei.Core.Automation;

/// <summary>
/// Rechnet Termine. Feste Uhrzeiten gelten in der Zeitzone des Servers: Fällt eine wegen der Sommerzeit aus, gilt der erste Augenblick danach;
/// kommt sie zweimal vor, zählt nur das erste Mal.
/// </summary>
internal static class Schedules
{
    /// <summary>Liest <c>HH:mm</c>.</summary>
    public static bool TryTime(string? text, out TimeOnly time) => TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    /// <summary>Nächster Termin nach <paramref name="after"/>; <c>null</c>, wenn es keinen gibt.</summary>
    /// <param name="schedule">Zeitplan.</param>
    /// <param name="after">Letzter Termin oder Beginn.</param>
    /// <param name="zone">Zeitzone.</param>
    public static DateTimeOffset? Next(ScheduleSource schedule, DateTimeOffset after, TimeZoneInfo zone)
    {
        if (schedule.Kind == ScheduleKind.Interval) return after.AddMinutes(Math.Max(1, schedule.Minutes));
        var times = schedule.Times.Where(t => TryTime(t, out _)).Select(t => TimeOnly.ParseExact(t, "HH:mm", CultureInfo.InvariantCulture)).Distinct().Order().ToList();
        if (times.Count == 0) return null;
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(after, zone).DateTime);
        for (var i = 0; i < 9; i++, day = day.AddDays(1))
        {
            if (schedule.Days.Count > 0 && !schedule.Days.Contains(day.DayOfWeek)) continue;
            foreach (var time in times)
            {
                if (At(day, time, zone) is var at && at > after) return at;
            }
        }
        return null;
    }

    private static DateTimeOffset At(DateOnly day, TimeOnly time, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        // Mehrdeutig ist die Stunde, die im Herbst doppelt kommt; der größere Abstand zu UTC gehört zum ersten Mal.
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}
