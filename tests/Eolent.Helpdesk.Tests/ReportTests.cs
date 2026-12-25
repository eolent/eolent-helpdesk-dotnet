using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Application;
using Eolent.Kernel.Errors;

namespace Eolent.Helpdesk.Tests;

/// <summary>Reports: computed from stored tickets for a range, read-only (PRD Q1 to Q7).</summary>
public sealed class ReportTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeStore(List<ReportTicket> tickets, List<ReportRating> ratings, List<ReportTime> times, List<BacklogTicket>? backlog = null, List<BacklogChange>? changes = null) : IReportStore
    {
        public Task<IReadOnlyList<BacklogTicket>> BacklogTicketsAsync(ReportQuery query, DateTimeOffset until, int limit, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<BacklogTicket>>([.. (backlog ?? []).Where(t => t.CreatedAt < until)]);

        public Task<IReadOnlyList<BacklogChange>> BacklogChangesAsync(ReportQuery query, DateTimeOffset until, int limit, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<BacklogChange>>(changes ?? []);

        public Task<IReadOnlyList<ReportTicket>> TicketsAsync(ReportQuery query, ReportDate placedBy, int limit, CancellationToken cancellationToken)
        {
            bool In(DateTimeOffset? at) => at >= query.FromInstant && at < query.ToInstant;
            IReadOnlyList<ReportTicket> found = [.. tickets.Where(t => placedBy switch
            {
                ReportDate.Created => In(t.CreatedAt),
                ReportDate.Solved => In(t.SolvedAt),
                ReportDate.FirstResponded => In(t.FirstRespondedAt),
                _ => In(t.FirstResponseDueAt) || In(t.ResolutionDueAt),
            }).Take(limit)];
            return Task.FromResult(found);
        }

        public Task<(int FirstResponse, int Resolution)> OverdueAsync(ReportQuery query, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var open = tickets.Where(static t => t.Status is not ("solved" or "closed")).ToList();
            return Task.FromResult((open.Count(t => t.FirstRespondedAt is null && t.FirstResponseDueAt < now), open.Count(t => t.ResolutionDueAt < now)));
        }

        public Task<IReadOnlyList<ReportRating>> RatingsAsync(ReportQuery query, int limit, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ReportRating>>(ratings);

        public Task<IReadOnlyList<ReportTime>> TimeAsync(ReportQuery query, int limit, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ReportTime>>(times);
    }

    private static ReportTicket Ticket(string channel, string status, DateTimeOffset created, DateTimeOffset? solved = null, DateTimeOffset? responded = null, DateTimeOffset? firstDue = null, DateTimeOffset? resolutionDue = null, long? firstSeconds = null, long? resolutionSeconds = null, long? firstBusiness = null, long? resolutionBusiness = null)
        => new(Guid.NewGuid(), channel, status, created, solved, firstDue, resolutionDue, responded, firstSeconds, resolutionSeconds, firstBusiness, resolutionBusiness);

    private static ReportQuery December => ReportService.Parse("2026-12-01", "2026-12-10", null, null, null, null, null);

    private static DateTimeOffset At(int day, int hour = 10) => new(2026, 12, day, hour, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("requirement", "Q2")]
    public async Task Volume_counts_created_and_solved_per_day_and_channel()
    {
        var service = new ReportService(new FakeStore(
        [
            Ticket("email", "solved", At(2), solved: At(3)),
            Ticket("email", "open", At(2)),
            Ticket("api", "solved", At(2), solved: At(2, 15)),
            Ticket("email", "solved", At(9), solved: At(2)),
            Ticket("email", "open", new DateTimeOffset(2026, 11, 30, 23, 0, 0, TimeSpan.Zero)),
        ], [], []), new FixedTime());

        var report = await service.VolumeAsync(December, CancellationToken.None);
        Assert.Equal((4, 3), (report.Created, report.Solved));
        Assert.Equal(
            ["2026-12-02 api 1 1", "2026-12-02 email 2 1", "2026-12-03 email 0 1", "2026-12-09 email 1 0"],
            report.Items.Select(static r => $"{r.Date:yyyy-MM-dd} {r.Channel} {r.Created} {r.Solved}"));
        Assert.False(report.Truncated);
    }

    [Fact]
    [Trait("requirement", "Q4")]
    public async Task Times_give_the_median_and_the_ninetieth_percentile_in_calendar_time_and_business_hours()
    {
        var tickets = Enumerable.Range(1, 10).Select(i => Ticket("email", "solved", At(1), solved: At(2), responded: At(1, 11), firstSeconds: i * 100, resolutionSeconds: i * 1000, firstBusiness: i * 10, resolutionBusiness: null)).ToList();
        tickets.Add(Ticket("email", "open", At(1)));
        var report = await new ReportService(new FakeStore(tickets, [], []), new FixedTime()).TimesAsync(December, CancellationToken.None);

        Assert.Equal(new Spread(10, 500, 900), report.FirstResponse);
        Assert.Equal(new Spread(10, 50, 90), report.FirstResponseBusiness);
        Assert.Equal(new Spread(10, 5000, 9000), report.Resolution);
        Assert.Equal(new Spread(0, null, null), report.ResolutionBusiness);
    }

    [Fact]
    [Trait("requirement", "Q5")]
    public async Task Due_times_are_met_missed_or_pending_and_overdue_tickets_are_counted_now()
    {
        var service = new ReportService(new FakeStore(
        [
            // Answered in time, solved late.
            Ticket("email", "solved", At(1), solved: At(9), responded: At(2), firstDue: At(3), resolutionDue: At(5)),
            // Never answered and the time has passed; still open and past its resolution time.
            Ticket("email", "open", At(1), firstDue: At(4), resolutionDue: At(6)),
            // Both in the range but not yet reached (due at the very end of the range is still before "now" + 1 day here).
            Ticket("email", "open", At(1), firstDue: At(10, 20), resolutionDue: At(10, 23)),
            // Due before the range: not counted in the due times, but still overdue now.
            Ticket("email", "open", At(1), firstDue: new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero), resolutionDue: new DateTimeOffset(2026, 11, 21, 0, 0, 0, TimeSpan.Zero)),
        ], [], []), new FixedTime());

        var report = await service.DueAsync(December, CancellationToken.None);
        Assert.Equal(new DueCount(1, 1, 1), report.FirstResponse);
        Assert.Equal(new DueCount(0, 2, 1), report.Resolution);
        Assert.Equal(2, report.OverdueFirstResponse);
        Assert.Equal(2, report.OverdueResolution);
    }

    [Fact]
    [Trait("requirement", "Q6")]
    public async Task Satisfaction_gives_the_good_share_and_the_comments()
    {
        var ratings = new List<ReportRating>
        {
            new(Guid.NewGuid(), "good", null, At(3)),
            new(Guid.NewGuid(), "good", "Quick", At(4)),
            new(Guid.NewGuid(), "bad", "Slow", At(5)),
            new(Guid.NewGuid(), "good", "", At(6)),
        };
        var report = await new ReportService(new FakeStore([], ratings, []), new FixedTime()).SatisfactionAsync(December, CancellationToken.None);
        Assert.Equal((3, 1, 0.75m), (report.Good, report.Bad, report.GoodShare));
        Assert.Equal(["Quick", "Slow"], report.Comments.Select(static c => c.Comment));
        var empty = await new ReportService(new FakeStore([], [], []), new FixedTime()).SatisfactionAsync(December, CancellationToken.None);
        Assert.Null(empty.GoodShare);
    }

    [Fact]
    [Trait("requirement", "Q7")]
    public async Task Time_is_summed_per_person_team_and_company_and_by_billable_flag()
    {
        Guid a = Guid.Parse("a0000000-0000-4000-8000-000000000001"), b = Guid.Parse("b0000000-0000-4000-8000-000000000002"), team = Guid.Parse("c0000000-0000-4000-8000-000000000003");
        var report = await new ReportService(new FakeStore([], [], [new(a, team, null, true, 30), new(a, null, null, false, 15), new(b, team, team, true, 60)]), new FixedTime()).TimeAsync(December, CancellationToken.None);
        Assert.Equal((105, 90), (report.Minutes, report.BillableMinutes));
        Assert.Equal([(b, 60), (a, 45)], report.ByUser.Select(static g => (g.UserId, g.Minutes)));
        Assert.Equal([(team, 90), (null, 15)], report.ByTeam.Select(static g => (g.TeamId, g.Minutes)));
        Assert.Equal([(team, 60), (null, 45)], report.ByCompany.Select(static g => (g.CompanyId, g.Minutes)));
    }

    [Fact]
    [Trait("requirement", "Q3")]
    public async Task The_backlog_is_rebuilt_from_the_history_for_the_end_of_each_day_and_now()
    {
        Guid x = Guid.Parse("00000000-0000-4000-8000-0000000000a1"), y = Guid.Parse("00000000-0000-4000-8000-0000000000a2");
        BacklogTicket T(int n, DateTimeOffset created, string status, Guid? team = null) => new(Guid.Parse($"10000000-0000-4000-8000-{n:D12}"), created, status, team);
        BacklogChange C(int n, string field, string? from, string? to, DateTimeOffset at) => new(Guid.Parse($"10000000-0000-4000-8000-{n:D12}"), field, from, to, at);
        var tickets = new List<BacklogTicket>
        {
            T(1, At(1), "open"),
            T(2, At(8, 9), "solved", x),
            T(3, At(10, 8), "open"),
            T(4, At(1), "closed"),
            T(5, At(1), "open", y),
        };
        var changes = new List<BacklogChange>
        {
            C(2, "status", "new", "open", At(8, 10)),
            C(2, "team", null, x.ToString(), At(8, 11)),
            C(2, "status", "open", "solved", At(9, 10)),
            C(3, "status", "new", "open", At(10, 9)),
            C(4, "status", "new", "open", At(2)),
            C(4, "status", "open", "waitingForRequester", At(9, 8)),
            C(4, "status", "waitingForRequester", "closed", At(9, 20)),
            C(5, "team", x.ToString(), y.ToString(), At(9, 12)),
        };
        var report = await new ReportService(new FakeStore([], [], [], tickets, changes), new FixedTime()).BacklogAsync(ReportService.Parse("2026-12-08", "2026-12-10", null, null, null, null, null), CancellationToken.None);

        string Show(BacklogPoint p) => $"{p.Open} | {string.Join(',', p.ByStatus.Select(static s => $"{s.Status}={s.Count}"))} | {string.Join(',', p.ByTeam.Select(t => $"{(t.TeamId is null ? "-" : t.TeamId == x ? "x" : "y")}={t.Count}"))} | {string.Join(',', p.ByAge.Select(static a => a.Count))}";
        Assert.Equal(
            [
                "4 | open=4 | -=2,x=2 | 1,0,0,3",
                "2 | open=2 | -=1,y=1 | 0,0,0,2",
                "3 | open=3 | -=2,y=1 | 1,0,0,2",
            ],
            report.Days.Select(Show));
        Assert.Equal("3 | open=3 | -=2,y=1 | 1,0,0,2", Show(new BacklogPoint(report.Now.At, report.Now.Open, [.. report.Now.ByStatus.Select(static v => new BacklogStatus(v.Status, v.Count))], [.. report.Now.ByTeam.Select(static v => new BacklogTeam(v.TeamId, v.Count))], [.. report.Now.ByAge.Select(static v => new BacklogAge(v.Band, v.Count))])));
        Assert.Equal(new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero), report.Days[0].At);
        Assert.False(report.Truncated);
        await Assert.ThrowsAsync<EolentValidationException>(() => new ReportService(new FakeStore([], [], []), new FixedTime()).BacklogAsync(ReportService.Parse("2026-01-01", "2026-06-01", null, null, null, null, null), CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "Q3")]
    public async Task The_backlog_now_counts_tickets_opened_after_the_end_of_the_range()
    {
        var late = new BacklogTicket(Guid.NewGuid(), At(10, 8), "open", null);
        var report = await new ReportService(new FakeStore([], [], [], [late], []), new FixedTime()).BacklogAsync(ReportService.Parse("2026-12-01", "2026-12-05", null, null, null, null, null), CancellationToken.None);
        Assert.All(report.Days, static d => Assert.Equal(0, d.Open));
        Assert.Equal(1, report.Now.Open);
    }

    [Fact]
    [Trait("requirement", "Q1")]
    public void The_range_and_the_filters_are_checked()
    {
        Assert.Equal(new DateOnly(2026, 12, 1), December.From);
        foreach (var bad in new[] { (null, "2026-12-10"), ("2026-12-10", "2026-12-01"), ("2026-12-01", "2026-13-01"), ("2025-01-01", "2026-12-10"), ("12/01/2026", "2026-12-10") })
        {
            Assert.Throws<EolentValidationException>(() => ReportService.Parse(bad.Item1, bad.Item2, null, null, null, null, null));
        }

        Assert.Throws<EolentValidationException>(() => ReportService.Parse("2026-12-01", "2026-12-10", "nope", null, null, null, null));
        Assert.Throws<EolentValidationException>(() => ReportService.Parse("2026-12-01", "2026-12-10", null, null, null, "fax", null));
        Assert.Equal(new DateOnly(2027, 1, 1), ReportService.Parse("2026-01-01", "2027-01-01", null, null, null, null, null).To);
        Assert.Throws<EolentValidationException>(() => ReportService.Parse("2026-01-01", "2027-01-02", null, null, null, null, null));
    }

    [Fact]
    [Trait("requirement", "Q1")]
    public async Task A_report_is_truncated_only_when_more_rows_exist_than_the_limit()
    {
        ReportTicket Row(int i) => Ticket("email", "open", At(2).AddSeconds(i));
        var exact = await new ReportService(new FakeStore([.. Enumerable.Range(0, ReportService.MaxRows).Select(Row)], [], []), new FixedTime()).VolumeAsync(December, CancellationToken.None);
        Assert.False(exact.Truncated);
        Assert.Equal(ReportService.MaxRows, exact.Created);
        var over = await new ReportService(new FakeStore([.. Enumerable.Range(0, ReportService.MaxRows + 5).Select(Row)], [], []), new FixedTime()).VolumeAsync(December, CancellationToken.None);
        Assert.True(over.Truncated);
        Assert.Equal(ReportService.MaxRows, over.Created);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await client.SendAsync(request);
    }

    [Fact]
    [Trait("requirement", "Q1")]
    [Trait("requirement", "Q2")]
    [Trait("requirement", "Q7")]
    public async Task The_reports_are_read_through_the_api_for_those_who_may_read_them()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var requester = Guid.Parse("11111111-0000-4000-8000-0000000000bb");
        var ids = new List<string>();
        foreach (var channel in new[] { "api", "api", "agent" })
        {
            ids.Add((await HelpdeskHost.ReadAsync(await PostAsync(ann, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = requester, subject = "Report " + ids.Count, channel }))).GetProperty("id").GetString()!);
        }

        var today = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{ids[0]}/time-entries", new { minutes = 20, workDate = today, billable = true })).StatusCode);

        var volume = await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/reports/volume?from={today}&to={today}"));
        Assert.Equal(3, volume.GetProperty("created").GetInt32());
        var byChannel = await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/reports/volume?from={today}&to={today}&channel=api"));
        Assert.Equal(2, byChannel.GetProperty("created").GetInt32());

        var time = await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/reports/time?from={today}&to={today}"));
        Assert.Equal((20, 20), (time.GetProperty("minutes").GetInt32(), time.GetProperty("billableMinutes").GetInt32()));
        foreach (var report in new[] { "times", "due", "satisfaction" })
        {
            Assert.Equal(HttpStatusCode.OK, (await ann.GetAsync($"/api/v1/helpdesk/reports/{report}?from={today}&to={today}")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync("/api/v1/helpdesk/reports/volume?from=today&to=today")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client(HelpdeskHost.Bob).GetAsync($"/api/v1/helpdesk/reports/volume?from={today}&to={today}")).StatusCode);
    }
}
