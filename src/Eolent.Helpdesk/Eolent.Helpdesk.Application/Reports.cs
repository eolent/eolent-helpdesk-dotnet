using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Errors;

namespace Eolent.Helpdesk.Application;

/// <summary>What a report covers (PRD Q1): the days from <paramref name="From"/> to <paramref name="To"/> inclusive, in UTC, and optionally one team, assignee, category, channel or company.</summary>
/// <param name="From">The first day.</param>
/// <param name="To">The last day.</param>
/// <param name="TeamId">Only tickets of this team.</param>
/// <param name="AssigneeId">Only tickets assigned to this person.</param>
/// <param name="Category">Only tickets of this category code.</param>
/// <param name="Channel">Only tickets that came in on this channel.</param>
/// <param name="CompanyId">Only tickets of this company.</param>
public sealed record ReportQuery(DateOnly From, DateOnly To, Guid? TeamId = null, Guid? AssigneeId = null, string? Category = null, string? Channel = null, Guid? CompanyId = null)
{
    /// <summary>The start of <see cref="From"/> in UTC.</summary>
    public DateTimeOffset FromInstant => new(From.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    /// <summary>The start of the day after <see cref="To"/> in UTC (exclusive end).</summary>
    public DateTimeOffset ToInstant => new(To.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
}

/// <summary>The date of a ticket that places it in a report's range.</summary>
public enum ReportDate
{
    /// <summary>The ticket was created in the range.</summary>
    Created,

    /// <summary>The ticket was solved in the range.</summary>
    Solved,

    /// <summary>The first answer was sent in the range.</summary>
    FirstResponded,

    /// <summary>A due time (first answer or solution) falls in the range.</summary>
    Due,
}

/// <summary>The part of a ticket the reports read.</summary>
public sealed record ReportTicket(
    Guid Id,
    string Channel,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SolvedAt,
    DateTimeOffset? FirstResponseDueAt,
    DateTimeOffset? ResolutionDueAt,
    DateTimeOffset? FirstRespondedAt,
    long? FirstResponseSeconds,
    long? ResolutionSeconds,
    long? FirstResponseBusinessSeconds,
    long? ResolutionBusinessSeconds);

/// <summary>A rating that was given, with the part of its ticket the reports read.</summary>
public sealed record ReportRating(Guid TicketId, string Score, string? Comment, DateTimeOffset RatedAt);

/// <summary>A time entry with the team and company of its ticket.</summary>
public sealed record ReportTime(Guid UserId, Guid? TeamId, Guid? CompanyId, bool Billable, int Minutes);

/// <summary>A ticket as the backlog report reads it: its values now.</summary>
public sealed record BacklogTicket(Guid Id, DateTimeOffset CreatedAt, string Status, Guid? TeamId);

/// <summary>A change of status or team of a ticket.</summary>
public sealed record BacklogChange(Guid TicketId, string Field, string? FromValue, string? ToValue, DateTimeOffset ChangedAt);

/// <summary>The persistence the reports need: read-only, always without spam, merged-away and erased tickets.</summary>
public interface IReportStore
{
    /// <summary>The tickets that match the query and whose <paramref name="placedBy"/> date lies in its range, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<ReportTicket>> TicketsAsync(ReportQuery query, ReportDate placedBy, int limit, CancellationToken cancellationToken);

    /// <summary>How many tickets that match the filters of the query (not its days) are not solved or closed and have a due time before <paramref name="now"/>: the first-answer count, and the resolution count.</summary>
    Task<(int FirstResponse, int Resolution)> OverdueAsync(ReportQuery query, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The ratings given in the range, newest first, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<ReportRating>> RatingsAsync(ReportQuery query, int limit, CancellationToken cancellationToken);

    /// <summary>The tickets that can have been open on some day of the range (created before <paramref name="until"/> (the later of the range's end and now), not closed before the range's start), with their current values, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<BacklogTicket>> BacklogTicketsAsync(ReportQuery query, DateTimeOffset until, int limit, CancellationToken cancellationToken);

    /// <summary>The status and team changes of those tickets, oldest first, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<BacklogChange>> BacklogChangesAsync(ReportQuery query, DateTimeOffset until, int limit, CancellationToken cancellationToken);

    /// <summary>The time entries of the range, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<ReportTime>> TimeAsync(ReportQuery query, int limit, CancellationToken cancellationToken);
}

/// <summary>Created and solved tickets of one day on one channel.</summary>
public sealed record VolumeRow(DateOnly Date, string Channel, int Created, int Solved);

/// <summary>The volume report (PRD Q2).</summary>
public sealed record VolumeReport(IReadOnlyList<VolumeRow> Items, int Created, int Solved, bool Truncated);

/// <summary>A median and a 90th percentile in seconds.</summary>
public sealed record Spread(int Count, long? Median, long? P90);

/// <summary>The times report (PRD Q4): calendar time and business hours.</summary>
public sealed record TimesReport(Spread FirstResponse, Spread FirstResponseBusiness, Spread Resolution, Spread ResolutionBusiness, bool Truncated);

/// <summary>How many due times of one kind were met, missed, or are still waiting.</summary>
public sealed record DueCount(int Met, int Missed, int Pending);

/// <summary>The due-time report (PRD Q5): the due times that fall in the range, and the tickets overdue now.</summary>
public sealed record DueReport(DueCount FirstResponse, DueCount Resolution, int OverdueFirstResponse, int OverdueResolution, bool Truncated);

/// <summary>A comment of a rating.</summary>
public sealed record RatingComment(Guid TicketId, string Score, string Comment, DateTimeOffset RatedAt);

/// <summary>The satisfaction report (PRD Q6).</summary>
public sealed record SatisfactionReport(int Good, int Bad, decimal? GoodShare, IReadOnlyList<RatingComment> Comments, bool Truncated);

/// <summary>Minutes logged by one person.</summary>
/// <param name="UserId">The person.</param>
/// <param name="Minutes">The minutes.</param>
public sealed record TimeByUser(Guid UserId, int Minutes);

/// <summary>Minutes logged on the tickets of one team; <c>TeamId</c> is null for tickets without a team.</summary>
/// <param name="TeamId">The team.</param>
/// <param name="Minutes">The minutes.</param>
public sealed record TimeByTeam(Guid? TeamId, int Minutes);

/// <summary>Minutes logged on the tickets of one company; <c>CompanyId</c> is null for tickets without a company.</summary>
/// <param name="CompanyId">The company.</param>
/// <param name="Minutes">The minutes.</param>
public sealed record TimeByCompany(Guid? CompanyId, int Minutes);

/// <summary>The logged-time report (PRD Q7).</summary>
public sealed record TimeReport(int Minutes, int BillableMinutes, IReadOnlyList<TimeByUser> ByUser, IReadOnlyList<TimeByTeam> ByTeam, IReadOnlyList<TimeByCompany> ByCompany, bool Truncated);

/// <summary>Open tickets in one status.</summary>
public sealed record BacklogStatus(string Status, int Count);

/// <summary>Open tickets of one team (<c>TeamId</c> null: no team).</summary>
public sealed record BacklogTeam(Guid? TeamId, int Count);

/// <summary>Open tickets of one age band: <c>under1d</c>, <c>1to3d</c>, <c>3to7d</c> or <c>over7d</c>.</summary>
public sealed record BacklogAge(string Band, int Count);

/// <summary>The backlog at one moment.</summary>
public sealed record BacklogPoint(DateTimeOffset At, int Open, IReadOnlyList<BacklogStatus> ByStatus, IReadOnlyList<BacklogTeam> ByTeam, IReadOnlyList<BacklogAge> ByAge);

/// <summary>Open tickets in one status, now. (Its own type: the OpenAPI generator cannot reference one list item type from two places.)</summary>
public sealed record BacklogNowStatus(string Status, int Count);

/// <summary>Open tickets of one team, now.</summary>
public sealed record BacklogNowTeam(Guid? TeamId, int Count);

/// <summary>Open tickets of one age band, now.</summary>
public sealed record BacklogNowAge(string Band, int Count);

/// <summary>The backlog now.</summary>
public sealed record BacklogNow(DateTimeOffset At, int Open, IReadOnlyList<BacklogNowStatus> ByStatus, IReadOnlyList<BacklogNowTeam> ByTeam, IReadOnlyList<BacklogNowAge> ByAge);

/// <summary>The backlog report (PRD Q3): at the end of each day of the range, and now. When <c>Truncated</c> is true, the days after the cut-off may be inaccurate.</summary>
public sealed record BacklogReport(IReadOnlyList<BacklogPoint> Days, BacklogNow Now, bool Truncated);

/// <summary>The reports (PRD Q1 to Q7): computed from the stored tickets for a range, read-only, nothing stored.</summary>
public sealed class ReportService(IReportStore store, TimeProvider time)
{
    /// <summary>The longest range, in days.</summary>
    public const int MaxDays = 366;

    /// <summary>The most rows a report reads; a report that had more says <c>truncated</c>.</summary>
    public const int MaxRows = 50000;

    /// <summary>The most comments a satisfaction report returns.</summary>
    public const int MaxComments = 200;

    /// <summary>Checks and builds a query from the raw parameters.</summary>
    public static ReportQuery Parse(string? from, string? to, string? team, string? assignee, string? category, string? channel, string? company)
    {
        var errors = new List<ValidationItem>();
        var fromDay = Day(from, "from", errors);
        var toDay = Day(to, "to", errors);
        if (fromDay is { } f && toDay is { } t && (t < f || t.DayNumber - f.DayNumber >= MaxDays))
        {
            errors.Add(ValidationItem.InvalidParameter("to"));
        }

        var teamId = Id(team, "team", errors);
        var assigneeId = Id(assignee, "assignee", errors);
        var companyId = Id(company, "company", errors);
        if (channel is not null && !TicketChannels.All.Contains(channel))
        {
            errors.Add(ValidationItem.InvalidParameter("channel"));
        }

        if (category is { Length: > 50 })
        {
            errors.Add(ValidationItem.InvalidParameter("category"));
        }

        return errors.Count > 0 ? throw new EolentValidationException(errors) : new ReportQuery(fromDay!.Value, toDay!.Value, teamId, assigneeId, string.IsNullOrWhiteSpace(category) ? null : category, channel, companyId);
    }

    /// <summary>The longest range of the backlog report, in days (it evaluates every ticket on every day).</summary>
    public const int MaxBacklogDays = 92;

    /// <summary>Open tickets per status, team and age band at the end of each day and now (PRD Q3), rebuilt from the history of status and team changes.</summary>
    public async Task<BacklogReport> BacklogAsync(ReportQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.To.DayNumber - query.From.DayNumber >= MaxBacklogDays)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("to")]);
        }

        var nowInstant = time.GetUtcNow();
        var until = nowInstant > query.ToInstant ? nowInstant : query.ToInstant;
        var (tickets, ticketsCut) = Cap(await store.BacklogTicketsAsync(query, until, MaxRows + 1, cancellationToken).ConfigureAwait(false));
        var (changes, changesCut) = Cap(await store.BacklogChangesAsync(query, until, MaxBacklogChanges + 1, cancellationToken).ConfigureAwait(false), MaxBacklogChanges);
        var history = changes.ToLookup(static c => (c.TicketId, c.Field));
        var rows = tickets.Select(t => new BacklogRow(t, [.. history[(t.Id, TicketFields.Status)].OrderBy(static c => c.ChangedAt)], [.. history[(t.Id, TicketFields.Team)].OrderBy(static c => c.ChangedAt)])).ToList();
        var days = new List<BacklogPoint>();
        for (var day = query.From; day <= query.To; day = day.AddDays(1))
        {
            days.Add(PointAt(rows, new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)));
        }

        var now = PointAt(rows, nowInstant);
        return new BacklogReport(
            days,
            new BacklogNow(now.At, now.Open, [.. now.ByStatus.Select(static s => new BacklogNowStatus(s.Status, s.Count))], [.. now.ByTeam.Select(static t => new BacklogNowTeam(t.TeamId, t.Count))], [.. now.ByAge.Select(static a => new BacklogNowAge(a.Band, a.Count))]),
            ticketsCut || changesCut);
    }

    /// <summary>The most status and team changes the backlog report reads.</summary>
    public const int MaxBacklogChanges = 200000;

    private sealed record BacklogRow(BacklogTicket Ticket, BacklogChange[] Status, BacklogChange[] Team);

    // The value of a field at a moment: the last change up to it; else what the first later change changed it from; else the value now.
    private static string? ValueAt(BacklogChange[] changes, DateTimeOffset at, string? now, string? initial)
    {
        BacklogChange? last = null;
        foreach (var c in changes)
        {
            if (c.ChangedAt > at)
            {
                return last is null ? c.FromValue ?? initial : last.ToValue;
            }

            last = c;
        }

        return last is null ? now : last.ToValue;
    }

    private static BacklogPoint PointAt(List<BacklogRow> rows, DateTimeOffset at)
    {
        var status = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var team = new Dictionary<Guid, int>();
        var age = new int[4];
        var open = 0;
        foreach (var row in rows)
        {
            if (row.Ticket.CreatedAt >= at)
            {
                continue;
            }

            var s = ValueAt(row.Status, at, row.Ticket.Status, TicketStatuses.New) ?? TicketStatuses.New;
            if (!TicketStatuses.IsActive(s))
            {
                continue;
            }

            open++;
            status[s] = status.GetValueOrDefault(s) + 1;
            var teamText = ValueAt(row.Team, at, row.Ticket.TeamId?.ToString(), null);
            var teamId = Guid.TryParse(teamText, out var g) ? g : Guid.Empty;
            team[teamId] = team.GetValueOrDefault(teamId) + 1;
            var days = (at - row.Ticket.CreatedAt).TotalDays;
            age[days < 1 ? 0 : days < 3 ? 1 : days < 7 ? 2 : 3]++;
        }

        string[] bands = ["under1d", "1to3d", "3to7d", "over7d"];
        return new BacklogPoint(
            at,
            open,
            [.. status.Select(static p => new BacklogStatus(p.Key, p.Value))],
            [.. team.OrderByDescending(static p => p.Value).ThenBy(static p => p.Key).Select(static p => new BacklogTeam(p.Key == Guid.Empty ? null : p.Key, p.Value))],
            [.. bands.Select((b, i) => new BacklogAge(b, age[i]))]);
    }

    /// <summary>Tickets created and solved per day and channel (PRD Q2).</summary>
    public async Task<VolumeReport> VolumeAsync(ReportQuery query, CancellationToken cancellationToken)
    {
        var (created, createdCut) = await TicketsAsync(query, ReportDate.Created, cancellationToken).ConfigureAwait(false);
        var (solved, solvedCut) = await TicketsAsync(query, ReportDate.Solved, cancellationToken).ConfigureAwait(false);
        var rows = new SortedDictionary<(DateOnly, string), (int Created, int Solved)>(Comparer<(DateOnly, string)>.Create(static (a, b) => a.Item1 != b.Item1 ? a.Item1.CompareTo(b.Item1) : string.CompareOrdinal(a.Item2, b.Item2)));
        foreach (var t in created)
        {
            var key = (DateOnly.FromDateTime(t.CreatedAt.UtcDateTime), t.Channel);
            rows[key] = rows.TryGetValue(key, out var v) ? (v.Created + 1, v.Solved) : (1, 0);
        }

        foreach (var t in solved)
        {
            var key = (DateOnly.FromDateTime(t.SolvedAt!.Value.UtcDateTime), t.Channel);
            rows[key] = rows.TryGetValue(key, out var v) ? (v.Created, v.Solved + 1) : (0, 1);
        }

        return new VolumeReport([.. rows.Select(static r => new VolumeRow(r.Key.Item1, r.Key.Item2, r.Value.Created, r.Value.Solved))], created.Count, solved.Count, createdCut || solvedCut);
    }

    /// <summary>First response and resolution time, median and 90th percentile (PRD Q4).</summary>
    public async Task<TimesReport> TimesAsync(ReportQuery query, CancellationToken cancellationToken)
    {
        var (responded, respondedCut) = await TicketsAsync(query, ReportDate.FirstResponded, cancellationToken).ConfigureAwait(false);
        var (solved, solvedCut) = await TicketsAsync(query, ReportDate.Solved, cancellationToken).ConfigureAwait(false);
        return new TimesReport(
            Measure(responded.Select(static t => t.FirstResponseSeconds)),
            Measure(responded.Select(static t => t.FirstResponseBusinessSeconds)),
            Measure(solved.Select(static t => t.ResolutionSeconds)),
            Measure(solved.Select(static t => t.ResolutionBusinessSeconds)),
            respondedCut || solvedCut);
    }

    /// <summary>Due times met and missed, and the tickets overdue now (PRD Q5).</summary>
    public async Task<DueReport> DueAsync(ReportQuery query, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var (tickets, ticketsCut) = await TicketsAsync(query, ReportDate.Due, cancellationToken).ConfigureAwait(false);
        var first = new int[3];
        var resolution = new int[3];
        foreach (var t in tickets)
        {
            if (t.FirstResponseDueAt is { } fd && fd >= query.FromInstant && fd < query.ToInstant)
            {
                first[Outcome(fd, t.FirstRespondedAt, now)]++;
            }

            if (t.ResolutionDueAt is { } rd && rd >= query.FromInstant && rd < query.ToInstant)
            {
                resolution[Outcome(rd, t.SolvedAt, now)]++;
            }
        }

        var (overdueFirst, overdueResolution) = await store.OverdueAsync(query, now, cancellationToken).ConfigureAwait(false);
        return new DueReport(new DueCount(first[0], first[1], first[2]), new DueCount(resolution[0], resolution[1], resolution[2]), overdueFirst, overdueResolution, ticketsCut);
    }

    /// <summary>The share of good ratings and the comments (PRD Q6).</summary>
    public async Task<SatisfactionReport> SatisfactionAsync(ReportQuery query, CancellationToken cancellationToken)
    {
        var (ratings, ratingsCut) = Cap(await store.RatingsAsync(query, MaxRows + 1, cancellationToken).ConfigureAwait(false));
        var good = ratings.Count(static r => r.Score == SatisfactionScores.Good);
        var bad = ratings.Count - good;
        var comments = ratings.Where(static r => !string.IsNullOrEmpty(r.Comment)).Take(MaxComments).Select(static r => new RatingComment(r.TicketId, r.Score, r.Comment!, r.RatedAt)).ToList();
        return new SatisfactionReport(good, bad, ratings.Count == 0 ? null : Math.Round((decimal)good / ratings.Count, 4), comments, ratingsCut);
    }

    /// <summary>Logged time per person, team, company and billable flag (PRD Q7).</summary>
    public async Task<TimeReport> TimeAsync(ReportQuery query, CancellationToken cancellationToken)
    {
        var (entries, entriesCut) = Cap(await store.TimeAsync(query, MaxRows + 1, cancellationToken).ConfigureAwait(false));
        return new TimeReport(
            entries.Sum(static e => e.Minutes),
            entries.Where(static e => e.Billable).Sum(static e => e.Minutes),
            [.. entries.GroupBy(static e => e.UserId).Select(static g => new TimeByUser(g.Key, g.Sum(static e => e.Minutes))).OrderByDescending(static g => g.Minutes).ThenBy(static g => g.UserId)],
            [.. entries.GroupBy(static e => e.TeamId).Select(static g => new TimeByTeam(g.Key, g.Sum(static e => e.Minutes))).OrderByDescending(static g => g.Minutes).ThenBy(static g => g.TeamId)],
            [.. entries.GroupBy(static e => e.CompanyId).Select(static g => new TimeByCompany(g.Key, g.Sum(static e => e.Minutes))).OrderByDescending(static g => g.Minutes).ThenBy(static g => g.CompanyId)],
            entriesCut);
    }

    private async Task<(IReadOnlyList<ReportTicket> Rows, bool Truncated)> TicketsAsync(ReportQuery query, ReportDate placedBy, CancellationToken cancellationToken)
        => Cap(await store.TicketsAsync(query, placedBy, MaxRows + 1, cancellationToken).ConfigureAwait(false));

    // The store is asked for one row more than the limit, so that exactly MaxRows rows are not reported as cut.
    private static (IReadOnlyList<T> Rows, bool Truncated) Cap<T>(IReadOnlyList<T> rows, int limit = MaxRows) => rows.Count > limit ? ([.. rows.Take(limit)], true) : (rows, false);

    // 0 = met, 1 = missed, 2 = still waiting.
    private static int Outcome(DateTimeOffset due, DateTimeOffset? done, DateTimeOffset now)
        => done is { } d ? (d <= due ? 0 : 1) : (due < now ? 1 : 2);

    private static Spread Measure(IEnumerable<long?> values)
    {
        var sorted = values.Where(static v => v.HasValue).Select(static v => v!.Value).Order().ToArray();
        return sorted.Length == 0 ? new Spread(0, null, null) : new Spread(sorted.Length, Percentile(sorted, 0.5), Percentile(sorted, 0.9));
    }

    // Nearest rank.
    private static long Percentile(long[] sorted, double p) => sorted[Math.Max(0, (int)Math.Ceiling(p * sorted.Length) - 1)];

    private static DateOnly? Day(string? text, string name, List<ValidationItem> errors)
    {
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            return day;
        }

        errors.Add(ValidationItem.InvalidParameter(name));
        return null;
    }

    private static Guid? Id(string? text, string name, List<ValidationItem> errors)
    {
        if (text is null)
        {
            return null;
        }

        if (Guid.TryParse(text, out var id))
        {
            return id;
        }

        errors.Add(ValidationItem.InvalidParameter(name));
        return null;
    }
}
