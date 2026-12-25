using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Application;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Helpdesk.Tests;

/// <summary>Time-based rules: the job, the once-per-ticket guarantee, due-time reminders and the checks on writing one (PRD TR3, DU3).</summary>
public sealed class TimeRuleTests
{
    private static readonly Guid Person = Guid.Parse("11111111-0000-4000-8000-0000000000bb");

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, string? json, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = json is null ? null : new StringContent(json, Encoding.UTF8, method == HttpMethod.Patch ? "application/merge-patch+json" : "application/json") };
        if (method == HttpMethod.Post)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> RuleAsync(HttpClient client, string json) => await SendAsync(client, HttpMethod.Post, "/api/v1/helpdesk/triggers", json);

    private static async Task<string> TicketAsync(HttpClient client, string subject, string? status = null)
    {
        var created = await SendAsync(client, HttpMethod.Post, "/api/v1/helpdesk/tickets", JsonSerializer.Serialize(new { requesterKind = "person", requesterId = Person, subject }));
        var id = (await HelpdeskHost.ReadAsync(created)).GetProperty("id").GetString()!;
        if (status is not null)
        {
            var etag = (await client.GetAsync("/api/v1/helpdesk/tickets/" + id)).Headers.ETag!.ToString();
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Post, $"/api/v1/helpdesk/tickets/{id}/actions/set-status", JsonSerializer.Serialize(new { status }), etag)).StatusCode);
        }

        return id;
    }

    private static Task<int> EditAsync(HelpdeskHost host, string id, Action<Ticket> change) => host.InScopeAsync(async sp =>
    {
        var context = sp.GetRequiredService<EolentDbContext>();
        change(await context.Set<Ticket>().SingleAsync(t => t.Id == Guid.Parse(id)));
        await context.SaveChangesAsync();
        return 0;
    });

    private static Task<int> RunJobAsync(HelpdeskHost host) => host.InScopeAsync(sp => sp.GetRequiredService<TimeRuleService>().RunAsync(CancellationToken.None));

    private static async Task<string[]> TagsAsync(HttpClient client, string id)
        => [.. (await HelpdeskHost.ReadAsync(await client.GetAsync($"/api/v1/helpdesk/tickets/{id}/tags"))).GetProperty("items").EnumerateArray().Select(static t => t.GetString()!)];

    [Fact]
    [Trait("requirement", "TR3")]
    [Trait("requirement", "TR2")]
    public async Task A_rule_for_days_waiting_or_solved_fires_once_per_ticket_however_often_the_job_runs_and_what_it_changes_fires_changed()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        Assert.Equal(HttpStatusCode.Created, (await RuleAsync(ann, "{\"name\":\"Nudge\",\"event\":\"time\",\"condition\":{\"time\":{\"kind\":\"waiting\",\"days\":7}},\"actions\":[{\"type\":\"addTag\",\"label\":\"stale\"},{\"type\":\"setPriority\",\"value\":\"high\"}]}")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await RuleAsync(ann, "{\"name\":\"Tidy\",\"event\":\"time\",\"condition\":{\"time\":{\"kind\":\"solved\",\"days\":3}},\"actions\":[{\"type\":\"addNote\",\"text\":\"Solved for days.\"}]}")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await RuleAsync(ann, "{\"name\":\"Escalated\",\"event\":\"changed\",\"condition\":{\"priority\":[\"high\"]},\"actions\":[{\"type\":\"addTag\",\"label\":\"escalated\"}]}")).StatusCode);

        var old = await TicketAsync(ann, "Waiting long", "waitingForRequester");
        var recent = await TicketAsync(ann, "Waiting briefly", "waitingForRequester");
        var open = await TicketAsync(ann, "Open", "open");
        var solved = await TicketAsync(ann, "Solved", "solved");
        await EditAsync(host, old, t => t.StatusChangedAt = DateTimeOffset.UtcNow.AddDays(-8));
        await EditAsync(host, open, t => t.StatusChangedAt = DateTimeOffset.UtcNow.AddDays(-30));
        await EditAsync(host, solved, t => t.SolvedAt = DateTimeOffset.UtcNow.AddDays(-4));

        Assert.Equal(2, await RunJobAsync(host));
        Assert.Equal(0, await RunJobAsync(host));
        Assert.Equal(["stale", "escalated"], await TagsAsync(ann, old));
        Assert.Empty(await TagsAsync(ann, recent));
        Assert.Empty(await TagsAsync(ann, open));
        Assert.Equal("high", (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + old))).GetProperty("priority").GetString());
        Assert.Equal("normal", (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + recent))).GetProperty("priority").GetString());
        var notes = (await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{solved}/messages"))).GetProperty("items");
        Assert.Equal("system", Assert.Single(notes.EnumerateArray()).GetProperty("authorKind").GetString());
        var history = (await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{old}/history"))).GetProperty("items").EnumerateArray();
        Assert.Contains(history, static c => c.GetProperty("source").GetString() == "trigger" && c.GetProperty("field").GetString() == "priority");

        // A ticket that qualifies later is picked up by a later run.
        await EditAsync(host, recent, t => t.StatusChangedAt = DateTimeOffset.UtcNow.AddDays(-9));
        Assert.Equal(1, await RunJobAsync(host));
        Assert.Equal(["stale", "escalated"], await TagsAsync(ann, recent));
    }

    [Fact]
    [Trait("requirement", "T2")]
    public async Task A_ticket_solved_for_the_close_days_is_closed_by_the_job_as_a_change_of_the_system_and_the_setting_moves_the_limit()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var old = await TicketAsync(ann, "Solved long ago", "solved");
        var recent = await TicketAsync(ann, "Solved lately", "solved");
        var waiting = await TicketAsync(ann, "Waiting", "waitingForRequester");
        await EditAsync(host, old, t => t.SolvedAt = DateTimeOffset.UtcNow.AddDays(-8));
        await EditAsync(host, recent, t => t.SolvedAt = DateTimeOffset.UtcNow.AddDays(-3));
        await EditAsync(host, waiting, t => t.StatusChangedAt = DateTimeOffset.UtcNow.AddDays(-30));

        Assert.Equal(1, await RunJobAsync(host));
        Assert.Equal(0, await RunJobAsync(host));
        var closed = await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + old));
        Assert.Equal("closed", closed.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, closed.GetProperty("closedAt").ValueKind);
        Assert.Equal("solved", (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + recent))).GetProperty("status").GetString());
        Assert.Equal("waitingForRequester", (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + waiting))).GetProperty("status").GetString());
        var history = (await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{old}/history"))).GetProperty("items").EnumerateArray();
        Assert.Contains(history, static c => c.GetProperty("source").GetString() == "system" && c.GetProperty("field").GetString() == "status" && c.GetProperty("to").GetString() == "closed");

        await host.InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<Eolent.Kernel.Settings.ISettings>().SetAsync(HelpdeskSettings.CloseDays, Eolent.Kernel.Settings.SettingLevel.Tenant, 2, new Eolent.Kernel.Settings.SettingContext(ConformanceFixture.TenantA));
            return 0;
        });
        Assert.Equal(1, await RunJobAsync(host));
        Assert.Equal("closed", (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + recent))).GetProperty("status").GetString());
    }

    [Fact]
    [Trait("requirement", "TR3")]
    [Trait("requirement", "DU3")]
    public async Task A_rule_before_a_due_time_fires_inside_the_hours_for_a_due_time_that_is_not_met_and_publishes_a_reminder()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        Assert.Equal(HttpStatusCode.Created, (await RuleAsync(ann, "{\"name\":\"Soon\",\"event\":\"time\",\"condition\":{\"time\":{\"kind\":\"beforeDue\",\"due\":\"resolution\",\"hours\":4}},\"actions\":[{\"type\":\"addTag\",\"label\":\"due-soon\"}]}")).StatusCode);
        var near = await TicketAsync(ann, "Near");
        var far = await TicketAsync(ann, "Far");
        var late = await TicketAsync(ann, "Late");
        var done = await TicketAsync(ann, "Done", "solved");
        await EditAsync(host, near, t => t.ResolutionDueAt = DateTimeOffset.UtcNow.AddHours(3));
        await EditAsync(host, far, t => t.ResolutionDueAt = DateTimeOffset.UtcNow.AddHours(10));
        await EditAsync(host, late, t => t.ResolutionDueAt = DateTimeOffset.UtcNow.AddHours(-1));
        await EditAsync(host, done, t => t.ResolutionDueAt = DateTimeOffset.UtcNow.AddHours(2));

        Assert.Equal(1, await RunJobAsync(host));
        Assert.Equal(["due-soon"], await TagsAsync(ann, near));
        Assert.Empty(await TagsAsync(ann, far));
        Assert.Empty(await TagsAsync(ann, late));
        Assert.Empty(await TagsAsync(ann, done));
        var reminders = (await host.OutboxAsync()).Where(static m => m.Type == "helpdesk.ticket.due-reminder").ToList();
        var reminder = Assert.Single(reminders);
        Assert.Contains(near, reminder.Json, StringComparison.Ordinal);

        // The due time moves in, the rule has fired for that ticket already.
        await EditAsync(host, far, t => t.ResolutionDueAt = DateTimeOffset.UtcNow.AddHours(1));
        Assert.Equal(1, await RunJobAsync(host));
        Assert.Equal(0, await RunJobAsync(host));
        Assert.Equal(["due-soon"], await TagsAsync(ann, far));
    }

    [Fact]
    [Trait("requirement", "TR3")]
    public async Task A_time_rule_for_a_team_only_leaves_tickets_of_other_teams_alone_and_a_rule_that_fails_is_switched_off()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var team = (await HelpdeskHost.ReadAsync(await SendAsync(ann, HttpMethod.Post, "/api/v1/helpdesk/teams", "{\"name\":\"Billing\"}"))).GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.Created, (await RuleAsync(ann, "{\"name\":\"Billing only\",\"event\":\"time\",\"condition\":{\"teamId\":[\"" + team + "\"],\"time\":{\"kind\":\"waiting\",\"days\":1}},\"actions\":[{\"type\":\"addTag\",\"label\":\"b\"}]}")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await RuleAsync(ann, "{\"name\":\"Broken\",\"event\":\"time\",\"condition\":{\"time\":{\"kind\":\"waiting\",\"days\":1}},\"actions\":[{\"type\":\"setTeam\",\"teamId\":\"" + team + "\"},{\"type\":\"setAssignee\",\"userId\":\"" + HelpdeskHost.Dora + "\"}]}")).StatusCode);
        var mine = await TicketAsync(ann, "Mine", "waitingForRequester");
        var other = await TicketAsync(ann, "Other", "waitingForRequester");
        foreach (var id in new[] { mine, other })
        {
            await EditAsync(host, id, t => t.StatusChangedAt = DateTimeOffset.UtcNow.AddDays(-2));
        }

        await EditAsync(host, mine, t => t.TeamId = Guid.Parse(team!));
        await RunJobAsync(host);
        Assert.Equal(["b"], await TagsAsync(ann, mine));
        Assert.Empty(await TagsAsync(ann, other));
        var rules = (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/triggers"))).GetProperty("items").EnumerateArray().ToList();
        var broken = rules.Single(static r => r.GetProperty("name").GetString() == "Broken");
        Assert.False(broken.GetProperty("enabled").GetBoolean());
        Assert.Equal("failed", broken.GetProperty("disabledReason").GetString());
        Assert.True(rules.Single(static r => r.GetProperty("name").GetString() == "Billing only").GetProperty("enabled").GetBoolean());
    }

    [Theory]
    [Trait("requirement", "TR3")]
    [InlineData("{\"name\":\"x\",\"event\":\"time\",\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"condition\":{\"time\":{\"kind\":\"waiting\",\"days\":1}},\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"time\",\"condition\":{\"time\":{\"kind\":\"later\",\"days\":1}},\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"time\",\"condition\":{\"time\":{\"kind\":\"waiting\",\"days\":0}},\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"time\",\"condition\":{\"time\":{\"kind\":\"waiting\",\"days\":366}},\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"time\",\"condition\":{\"time\":{\"kind\":\"waiting\",\"hours\":2}},\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"time\",\"condition\":{\"time\":{\"kind\":\"beforeDue\",\"hours\":2}},\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"time\",\"condition\":{\"time\":{\"kind\":\"beforeDue\",\"due\":\"first\",\"hours\":2}},\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"time\",\"condition\":{\"time\":{\"kind\":\"beforeDue\",\"due\":\"resolution\",\"hours\":10001}},\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"time\",\"condition\":{\"time\":{\"kind\":\"solved\",\"days\":1,\"due\":\"resolution\"}},\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    public async Task A_time_rule_needs_exactly_one_valid_time_test_and_no_other_trigger_has_one(string body)
    {
        await using var host = new HelpdeskHost();
        Assert.Equal(HttpStatusCode.BadRequest, (await RuleAsync(host.Client(HelpdeskHost.Ann), body)).StatusCode);
    }
}
