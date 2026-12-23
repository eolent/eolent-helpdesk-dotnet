using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Helpdesk.Application;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Jobs;

namespace Eolent.Helpdesk.Tests;

/// <summary>Opening hours, calendars and the business time of a team (PRD DU2, DU4).</summary>
public sealed class BusinessHoursTests
{
    private static readonly Guid Person = Guid.Parse("11111111-0000-4000-8000-0000000000cc");

    private static readonly string[] BadIntervals = ["9:00-17:00", "17:00-09:00", "09:00-09:00", "09:00", "09:00-25:00", "ab-cd"];
    private static readonly string[] Morning = ["09:00-12:00", "11:00-13:00"];
    private static readonly string[] Weekdays = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];
    private static readonly string[] Backwards = ["17:00-09:00"];
    private static readonly string[] Always = ["00:00-24:00"];

    private static BusinessSchedule Prague()
    {
        var hours = OpeningHours.Parse(OpeningHours.Normalise(new Dictionary<string, string[]>
        {
            ["mon"] = ["09:00-17:00"],
            ["tue"] = ["09:00-17:00"],
            ["wed"] = ["09:00-17:00"],
            ["thu"] = ["09:00-17:00"],
            ["fri"] = ["09:00-17:00"],
        }));
        return new BusinessSchedule(TimeZoneInfo.FindSystemTimeZoneById("Europe/Prague"), WorkingDayCalendars.BuiltIn("workingDays:CZ"), hours);
    }

    private static DateTimeOffset Local(int month, int day, int hour) => new DateTimeOffset(2026, month, day, hour, 0, 0, TimeSpan.FromHours(1));

    [Fact]
    [Trait("requirement", "DU2")]
    public void Only_the_hours_the_team_is_open_count()
    {
        var schedule = Prague();

        // Friday 16:00 to Monday 10:00 in Prague: one hour on each side of the weekend.
        Assert.Equal(7200, schedule.SecondsBetween(Local(12, 11, 16), Local(12, 14, 10)));
        // A whole Monday (7 December 00:00 to the next midnight) holds the eight open hours.
        Assert.Equal(8 * 3600, schedule.SecondsBetween(Local(12, 7, 0), Local(12, 7, 0).AddDays(1)));
        // Saturday and Sunday are closed.
        Assert.Equal(0, schedule.SecondsBetween(Local(12, 12, 9), Local(12, 12, 9).AddDays(1).AddHours(8)));
        Assert.Equal(0, schedule.SecondsBetween(Local(12, 8, 12), Local(12, 8, 10)));
    }

    [Fact]
    [Trait("requirement", "DU2")]
    public void Public_holidays_of_the_calendar_do_not_count_and_business_hours_can_be_added()
    {
        var schedule = Prague();

        // 24 to 26 December 2026 are holidays in Czechia: two hours from Wednesday 16:00 end on Monday 28th at 10:00.
        Assert.Equal(Local(12, 28, 10).ToUniversalTime(), schedule.AddSeconds(Local(12, 23, 16), 2 * 3600));
        Assert.Equal(7200, schedule.SecondsBetween(Local(12, 23, 16), Local(12, 28, 10)));
        Assert.Equal(Local(12, 9, 10).ToUniversalTime(), schedule.AddSeconds(Local(12, 9, 9), 3600));
    }

    [Fact]
    [Trait("requirement", "DU2")]
    public void Hours_that_start_inside_a_clock_gap_start_after_the_gap()
    {
        // In Prague the clock jumps from 02:00 to 03:00 on 29 March 2026: hours from 02:30 to 04:00 are open from 03:00.
        var sunday = OpeningHours.Parse(OpeningHours.Normalise(new Dictionary<string, string[]> { ["sun"] = ["02:30-04:00"] }));
        var schedule = new BusinessSchedule(TimeZoneInfo.FindSystemTimeZoneById("Europe/Prague"), null, sunday);

        Assert.Equal(3600, schedule.SecondsBetween(new DateTimeOffset(2026, 3, 29, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 3, 30, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero), schedule.AddSeconds(new DateTimeOffset(2026, 3, 29, 0, 0, 0, TimeSpan.Zero), 0));
    }

    [Fact]
    [Trait("requirement", "DU2")]
    public void Opening_hours_are_checked_and_stored_in_order()
    {
        var stored = OpeningHours.Normalise(new Dictionary<string, string[]> { ["tue"] = ["13:00-17:00", "09:00-12:00"], ["mon"] = ["00:00-24:00"] });
        Assert.Equal("""{"mon":["00:00-24:00"],"tue":["09:00-12:00","13:00-17:00"]}""", stored);
        Assert.Null(OpeningHours.Normalise(new Dictionary<string, string[]>()));

        foreach (var bad in BadIntervals)
        {
            Assert.Throws<EolentValidationException>(() => OpeningHours.Normalise(new Dictionary<string, string[]> { ["mon"] = [bad] }));
        }

        Assert.Throws<EolentValidationException>(() => OpeningHours.Normalise(new Dictionary<string, string[]> { ["mon"] = Morning }));
        Assert.Throws<EolentValidationException>(() => OpeningHours.Normalise(new Dictionary<string, string[]> { ["funday"] = ["09:00-12:00"] }));
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = HelpdeskHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await client.SendAsync(request);
    }

    [Fact]
    [Trait("requirement", "DU2")]
    [Trait("requirement", "DU4")]
    public async Task A_team_keeps_its_calendar_zone_and_hours_and_its_tickets_are_measured_in_them()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var allWeek = Weekdays.ToDictionary(static d => d, static _ => Always);

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/teams", new { name = "A", calendar = "workingDays:XX" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/teams", new { name = "B", timeZone = "Mars/Olympus" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/teams", new { name = "C", openingHours = new { mon = Backwards } })).StatusCode);

        var created = await PostAsync(ann, "/api/v1/helpdesk/teams", new { name = "Round the clock", timeZone = "Europe/Prague", openingHours = allWeek });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var team = await HelpdeskHost.ReadAsync(created);
        Assert.Equal("Europe/Prague", team.GetProperty("timeZone").GetString());
        Assert.Equal("00:00-24:00", team.GetProperty("openingHours").GetProperty("mon")[0].GetString());
        var teamId = team.GetProperty("id").GetString()!;

        var ticket = await HelpdeskHost.ReadAsync(await PostAsync(ann, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject = "Hours", teamId }));
        var id = ticket.GetProperty("id").GetString()!;
        Assert.Equal(JsonValueKind.Null, ticket.GetProperty("firstResponseBusinessSeconds").ValueKind);
        await Task.Delay(1200);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "On it.", status = "solved" })).StatusCode);
        var after = await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + id));

        // Open round the clock every day: the business time is the calendar time, up to the second lost by cutting each part.
        var calendar = after.GetProperty("firstResponseSeconds").GetInt64();
        var business = after.GetProperty("firstResponseBusinessSeconds").GetInt64();
        Assert.InRange(business, calendar - 1, calendar);
        Assert.True(calendar >= 1);
        Assert.InRange(after.GetProperty("resolutionBusinessSeconds").GetInt64(), after.GetProperty("resolutionSeconds").GetInt64() - 1, after.GetProperty("resolutionSeconds").GetInt64());

        // A value is measured once, at its event: a team that loses its hours later does not change the first response, and a ticket solved afterwards gets no business resolution time.
        var late = await HelpdeskHost.ReadAsync(await PostAsync(ann, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject = "Later", teamId }));
        var lateId = late.GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{lateId}/messages", new { body = "Hello." })).StatusCode);
        var teamUrl = "/api/v1/helpdesk/teams/" + teamId;
        using var clear = new HttpRequestMessage(HttpMethod.Patch, teamUrl) { Content = HelpdeskHost.Json(new { openingHours = new { } }) };
        clear.Headers.TryAddWithoutValidation("If-Match", (await ann.GetAsync(teamUrl)).Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(clear)).StatusCode);
        using var solve = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/helpdesk/tickets/{lateId}/actions/set-status") { Content = HelpdeskHost.Json(new { status = "solved" }) };
        solve.Headers.TryAddWithoutValidation("If-Match", (await ann.GetAsync("/api/v1/helpdesk/tickets/" + lateId)).Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(solve)).StatusCode);
        var solved = await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + lateId));
        Assert.NotEqual(JsonValueKind.Null, solved.GetProperty("firstResponseBusinessSeconds").ValueKind);
        Assert.Equal(JsonValueKind.Null, solved.GetProperty("resolutionBusinessSeconds").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, solved.GetProperty("resolutionSeconds").ValueKind);

        // A team without hours measures nothing in business time.
        var plain = await HelpdeskHost.ReadAsync(await PostAsync(ann, "/api/v1/helpdesk/teams", new { name = "Plain" }));
        var other = await HelpdeskHost.ReadAsync(await PostAsync(ann, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject = "None", teamId = plain.GetProperty("id").GetString() }));
        var otherId = other.GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{otherId}/messages", new { body = "Hi." })).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + otherId))).GetProperty("firstResponseBusinessSeconds").ValueKind);
    }
}
