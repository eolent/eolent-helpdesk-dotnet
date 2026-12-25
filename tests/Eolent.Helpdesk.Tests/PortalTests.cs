using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Helpdesk.Tests;

/// <summary>The requester's portal API: own tickets only, no notes (PRD PO1, PO2, AU2, M1).</summary>
public sealed class PortalTests
{
    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, object? body, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = body is null ? null : new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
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

    private static async Task<string> TicketOfAsync(HttpClient ann, Guid requester, string subject)
        => (await HelpdeskHost.ReadAsync(await SendAsync(ann, HttpMethod.Post, "/api/v1/helpdesk/tickets", new { requesterKind = "user", requesterId = requester, subject }))).GetProperty("id").GetString()!;

    [Fact]
    [Trait("requirement", "PO1")]
    [Trait("requirement", "M1")]
    public async Task A_requester_opens_reads_answers_and_solves_their_own_ticket_and_never_sees_a_note()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var eve = host.Client(HelpdeskHost.Eve);

        var opened = await SendAsync(eve, HttpMethod.Post, "/api/v1/helpdesk/portal/tickets", new { subject = "  My printer  ", body = "It smokes." });
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        var ticket = await HelpdeskHost.ReadAsync(opened);
        var id = ticket.GetProperty("id").GetString()!;
        Assert.Equal(("My printer", "new"), (ticket.GetProperty("subject").GetString(), ticket.GetProperty("status").GetString()));
        Assert.False(ticket.TryGetProperty("assigneeId", out _) || ticket.TryGetProperty("teamId", out _) || ticket.TryGetProperty("priority", out _));
        Assert.Equal("portal", (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + id))).GetProperty("channel").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(eve, HttpMethod.Post, "/api/v1/helpdesk/portal/tickets", new { subject = "No text", body = "  " })).StatusCode);

        Assert.Equal(HttpStatusCode.Created, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "Switch it off." })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/helpdesk/tickets/{id}/notes", new { body = "Requester is the CEO" })).StatusCode);

        var messages = (await HelpdeskHost.ReadAsync(await eve.GetAsync($"/api/v1/helpdesk/portal/tickets/{id}/messages"))).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["It smokes.", "Switch it off."], messages.Select(static m => m.GetProperty("body").GetString()!));
        Assert.All(messages, static m => Assert.False(m.TryGetProperty("authorId", out _)));
        Assert.Equal("waitingForRequester", (await HelpdeskHost.ReadAsync(await eve.GetAsync("/api/v1/helpdesk/portal/tickets/" + id))).GetProperty("status").GetString());

        // The requester's answer reopens the ticket.
        var answered = await SendAsync(eve, HttpMethod.Post, $"/api/v1/helpdesk/portal/tickets/{id}/messages", new { body = "Still smoking." });
        Assert.Equal(HttpStatusCode.Created, answered.StatusCode);
        Assert.Equal("open", (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + id))).GetProperty("status").GetString());
        var seenByAnn = (await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{id}/messages"))).GetProperty("items").EnumerateArray().Last();
        Assert.Equal(("requester", HelpdeskHost.Eve.ToString()), (seenByAnn.GetProperty("authorKind").GetString(), seenByAnn.GetProperty("authorId").GetString()));

        // Mark solved, then rate (SA1).
        var get = await eve.GetAsync("/api/v1/helpdesk/portal/tickets/" + id);
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await SendAsync(eve, HttpMethod.Post, $"/api/v1/helpdesk/portal/tickets/{id}/actions/solve", null)).StatusCode);
        var solved = await SendAsync(eve, HttpMethod.Post, $"/api/v1/helpdesk/portal/tickets/{id}/actions/solve", null, get.Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.OK, solved.StatusCode);
        Assert.Equal("solved", (await HelpdeskHost.ReadAsync(solved)).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(eve, HttpMethod.Put, $"/api/v1/helpdesk/tickets/{id}/rating", new { score = "good" })).StatusCode);

        var list = (await HelpdeskHost.ReadAsync(await eve.GetAsync("/api/v1/helpdesk/portal/tickets"))).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(id, Assert.Single(list).GetProperty("id").GetString());

        // The note is in no event.
        Assert.DoesNotContain(await host.OutboxAsync(), static e => e.Json.Contains("CEO", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("requirement", "PO2")]
    [Trait("requirement", "AU2")]
    public async Task A_requester_sees_only_their_own_tickets_and_only_a_requester_may_use_the_portal()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var eve = host.Client(HelpdeskHost.Eve);
        var mine = await TicketOfAsync(ann, HelpdeskHost.Eve, "Mine");
        var other = await TicketOfAsync(ann, HelpdeskHost.Bob, "Not mine");

        var ids = (await HelpdeskHost.ReadAsync(await eve.GetAsync("/api/v1/helpdesk/portal/tickets"))).GetProperty("items").EnumerateArray().Select(static t => t.GetProperty("id").GetString()).ToList();
        Assert.Equal([mine], ids);
        Assert.Equal(HttpStatusCode.OK, (await eve.GetAsync("/api/v1/helpdesk/portal/tickets/" + mine)).StatusCode);
        foreach (var url in new[] { $"/api/v1/helpdesk/portal/tickets/{other}", $"/api/v1/helpdesk/portal/tickets/{other}/messages" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await eve.GetAsync(url)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(eve, HttpMethod.Post, $"/api/v1/helpdesk/portal/tickets/{other}/messages", new { body = "Hi" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(eve, HttpMethod.Post, $"/api/v1/helpdesk/portal/tickets/{other}/actions/solve", null, "\"x\"")).StatusCode);

        // A closed own ticket stays in the list and readable; spam and erased ones are neither.
        var spam = await TicketOfAsync(ann, HelpdeskHost.Eve, "Spam");
        var erased = await TicketOfAsync(ann, HelpdeskHost.Eve, "Erased");
        var etag = (await ann.GetAsync("/api/v1/helpdesk/tickets/" + spam)).Headers.ETag!.ToString();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/helpdesk/tickets/{spam}/actions/mark-spam", null, etag)).StatusCode);
        etag = (await ann.GetAsync("/api/v1/helpdesk/tickets/" + erased)).Headers.ETag!.ToString();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/helpdesk/tickets/{erased}/actions/erase", null, etag)).StatusCode);
        var closed = await TicketOfAsync(ann, HelpdeskHost.Eve, "Closed");
        etag = (await ann.GetAsync("/api/v1/helpdesk/tickets/" + closed)).Headers.ETag!.ToString();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/helpdesk/tickets/{closed}/actions/set-status", new { status = "solved" }, etag)).StatusCode);
        await host.InScopeAsync(async sp =>
        {
            var context = sp.GetRequiredService<Eolent.Kernel.Data.EolentDbContext>();
            (await context.Set<Eolent.Helpdesk.Domain.Ticket>().SingleAsync(t => t.Id == Guid.Parse(closed))).SolvedAt = DateTimeOffset.UtcNow.AddDays(-8);
            await context.SaveChangesAsync();
            return await sp.GetRequiredService<Eolent.Helpdesk.Application.TimeRuleService>().RunAsync(System.Threading.CancellationToken.None);
        });
        Assert.Equal("closed", (await HelpdeskHost.ReadAsync(await eve.GetAsync("/api/v1/helpdesk/portal/tickets/" + closed))).GetProperty("status").GetString());
        var visible = (await HelpdeskHost.ReadAsync(await eve.GetAsync("/api/v1/helpdesk/portal/tickets"))).GetProperty("items").EnumerateArray().Select(static t => t.GetProperty("id").GetString()).ToList();
        Assert.Equal(new[] { closed, mine }.Order(), visible.Order());
        Assert.Equal(HttpStatusCode.NotFound, (await eve.GetAsync("/api/v1/helpdesk/portal/tickets/" + spam)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await eve.GetAsync("/api/v1/helpdesk/portal/tickets/" + erased)).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await eve.GetAsync("/api/v1/helpdesk/portal/tickets?limit=lots")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await eve.GetAsync("/api/v1/helpdesk/portal/tickets?limit=0")).StatusCode);

        // Support staff without the requester permission, and people without any, are refused.
        Assert.Equal(HttpStatusCode.Forbidden, (await ann.GetAsync("/api/v1/helpdesk/portal/tickets")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client(HelpdeskHost.Carol).GetAsync("/api/v1/helpdesk/portal/tickets")).StatusCode);
    }
}
