using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Jobs;

namespace Eolent.Helpdesk.Application;

/// <summary>The opening hours of a team as a client sends and reads them: per weekday (<c>mon</c> to <c>sun</c>), a list of <c>HH:mm-HH:mm</c> intervals (PRD DU2).</summary>
public static class OpeningHours
{
    /// <summary>The weekday keys, Monday first.</summary>
    public static IReadOnlyList<string> Days { get; } = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>The most intervals one day may have.</summary>
    public const int MaxIntervalsPerDay = 6;

    /// <summary>Checks the hours and returns the normalised JSON to store (days in order, intervals sorted), or null for no hours.</summary>
    public static string? Normalise(IReadOnlyDictionary<string, string[]>? hours)
    {
        if (hours is null || hours.Count == 0)
        {
            return null;
        }

        var result = new Dictionary<string, string[]>();
        foreach (var day in Days)
        {
            if (!hours.TryGetValue(day, out var list) || list is null || list.Length == 0)
            {
                continue;
            }

            if (list.Length > MaxIntervalsPerDay)
            {
                throw Invalid();
            }

            var parsed = list.Select(ParseInterval).OrderBy(static i => i.From).ToList();
            for (var i = 1; i < parsed.Count; i++)
            {
                if (parsed[i].From < parsed[i - 1].To)
                {
                    throw Invalid();
                }
            }

            result[day] = [.. parsed.Select(static p => Format(p))];
        }

        if (hours.Keys.Any(k => !Days.Contains(k)))
        {
            throw Invalid();
        }

        return result.Count == 0 ? null : JsonSerializer.Serialize(result, Options);
    }

    /// <summary>Reads stored JSON back into per-weekday intervals (index 0 is Monday); a missing day has none.</summary>
    public static IReadOnlyList<(TimeOnly From, TimeOnly To)>[] Parse(string? json)
    {
        var week = new IReadOnlyList<(TimeOnly From, TimeOnly To)>[7];
        Array.Fill(week, []);
        if (string.IsNullOrWhiteSpace(json))
        {
            return week;
        }

        var stored = JsonSerializer.Deserialize<Dictionary<string, string[]>>(json, Options) ?? [];
        for (var i = 0; i < 7; i++)
        {
            if (stored.TryGetValue(Days[i], out var list))
            {
                week[i] = [.. list.Select(ParseInterval)];
            }
        }

        return week;
    }

    /// <summary>The stored JSON as the object the API shows.</summary>
    public static IReadOnlyDictionary<string, string[]> Show(string? json)
        => string.IsNullOrWhiteSpace(json) ? new Dictionary<string, string[]>() : JsonSerializer.Deserialize<Dictionary<string, string[]>>(json, Options) ?? [];

    private static (TimeOnly From, TimeOnly To) ParseInterval(string? text)
    {
        var parts = (text ?? string.Empty).Split('-');
        if (parts.Length != 2
            || !TimeOnly.TryParseExact(parts[0], "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
            || !(TimeOnly.TryParseExact(parts[1], "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to) || parts[1] == "24:00")
            || (parts[1] == "24:00" ? TimeOnly.MaxValue : to) <= from)
        {
            throw Invalid();
        }

        return (from, parts[1] == "24:00" ? TimeOnly.MaxValue : to);
    }

    private static string Format((TimeOnly From, TimeOnly To) i)
        => string.Create(CultureInfo.InvariantCulture, $"{i.From:HH\\:mm}-{(i.To == TimeOnly.MaxValue ? "24:00" : i.To.ToString("HH:mm", CultureInfo.InvariantCulture))}");

    private static EolentValidationException Invalid() => new([ValidationItem.Invalid("openingHours")]);
}

/// <summary>The hours a team is open, with the days its calendar allows, in its time zone (PRD DU2): counts business seconds and adds business hours.</summary>
public sealed class BusinessSchedule
{
    private const int MaxDays = 3660;
    private readonly TimeZoneInfo _zone;
    private readonly IWorkingDayCalendar? _calendar;
    private readonly IReadOnlyList<(TimeOnly From, TimeOnly To)>[] _week;

    /// <summary>Creates a schedule from a zone, an optional calendar and the intervals per weekday (index 0 is Monday).</summary>
    /// <param name="zone">The time zone of the hours.</param>
    /// <param name="calendar">The days that count, or null for every day.</param>
    /// <param name="week">The intervals per weekday, Monday first.</param>
    public BusinessSchedule(TimeZoneInfo zone, IWorkingDayCalendar? calendar, IReadOnlyList<(TimeOnly From, TimeOnly To)>[] week)
    {
        _zone = zone;
        _calendar = calendar;
        _week = week;
    }

    /// <summary>The seconds between two moments in which the team is open; zero when <paramref name="to"/> is not after <paramref name="from"/>. At most ten years (3660 days) from <paramref name="from"/> are scanned: a longer span is counted only that far.</summary>
    public long SecondsBetween(DateTimeOffset from, DateTimeOffset to)
    {
        long total = 0;
        if (to <= from)
        {
            return 0;
        }

        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(from, _zone).DateTime);
        var last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(to, _zone).DateTime);
        for (var n = 0; day <= last && n < MaxDays; day = day.AddDays(1), n++)
        {
            foreach (var (start, end) in OpenIntervals(day))
            {
                var s = start > from ? start : from;
                var e = end < to ? end : to;
                if (e > s)
                {
                    total += (long)(e - s).TotalSeconds;
                }
            }
        }

        return total;
    }

    /// <summary>The moment that lies <paramref name="seconds"/> of open time after <paramref name="from"/>; null when the team is not open for that long within ten years (3660 days).</summary>
    public DateTimeOffset? AddSeconds(DateTimeOffset from, long seconds)
    {
        var left = Math.Max(0, seconds);
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(from, _zone).DateTime);
        for (var n = 0; n < MaxDays; day = day.AddDays(1), n++)
        {
            foreach (var (start, end) in OpenIntervals(day))
            {
                var s = start > from ? start : from;
                if (end <= s)
                {
                    continue;
                }

                var room = (long)(end - s).TotalSeconds;
                if (left <= room)
                {
                    return s.AddSeconds(left);
                }

                left -= room;
            }
        }

        return null;
    }

    private IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> OpenIntervals(DateOnly day)
    {
        if (_calendar is not null && !_calendar.IsWorkingDay(day))
        {
            yield break;
        }

        foreach (var (from, to) in _week[((int)day.DayOfWeek + 6) % 7])
        {
            yield return (At(day, from), to == TimeOnly.MaxValue ? At(day.AddDays(1), TimeOnly.MinValue) : At(day, to));
        }
    }

    private DateTimeOffset At(DateOnly day, TimeOnly time)
    {
        var local = day.ToDateTime(time, DateTimeKind.Unspecified);
        while (_zone.IsInvalidTime(local))
        {
            // The clock skips this moment: the hours start at the first moment after the gap.
            local = local.AddMinutes(1);
        }

        return new DateTimeOffset(local, _zone.GetUtcOffset(local)).ToUniversalTime();
    }
}

/// <summary>Builds the <see cref="BusinessSchedule"/> of a team (PRD DU2). A team without opening hours has none: nothing is counted in business time for it.</summary>
public sealed class BusinessHours(ITeamStore teams, IEnumerable<CalendarRegistration> registrations)
{
    private readonly Dictionary<string, IWorkingDayCalendar> _own = registrations.ToDictionary(static r => r.Name, static r => r.Calendar, StringComparer.Ordinal);

    /// <summary>Whether a calendar name is a built-in calendar of the kernel or one the application registered.</summary>
    public bool KnowsCalendar(string name) => WorkingDayCalendars.IsBuiltIn(name) || _own.ContainsKey(name);

    /// <summary>The schedule of the team, or null for no team or no opening hours. A calendar name that no longer resolves counts every day, as a team without a calendar does.</summary>
    public async Task<BusinessSchedule?> ForTeamAsync(Guid? teamId, CancellationToken cancellationToken)
    {
        if (teamId is not { } id || await teams.GetAsync(id, cancellationToken).ConfigureAwait(false) is not { OpeningHours: { Length: > 0 } hours } team)
        {
            return null;
        }

        var zone = team.TimeZone is { Length: > 0 } name && TryZone(name) is { } found ? found : TimeZoneInfo.Utc;
        IWorkingDayCalendar? calendar = null;
        if (team.Calendar is { Length: > 0 } calendarName)
        {
            calendar = WorkingDayCalendars.BuiltIn(calendarName) ?? (_own.TryGetValue(calendarName, out var own) ? own : null);
        }

        return new BusinessSchedule(zone, calendar, OpeningHours.Parse(hours));
    }

    /// <summary>The time zone of that IANA name, or null when the system does not know it.</summary>
    public static TimeZoneInfo? TryZone(string name)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(name);
        }
        catch (TimeZoneNotFoundException)
        {
            return null;
        }
        catch (InvalidTimeZoneException)
        {
            return null;
        }
    }
}
