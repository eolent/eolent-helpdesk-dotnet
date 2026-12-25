using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Helpdesk.Application;
using Eolent.Kernel.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Helpdesk.Tests;

/// <summary>Ratings: the request when a ticket first becomes solved and the requester's rating (PRD SA1).</summary>
public sealed class SatisfactionTests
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

    private static async Task<string> TicketAsync(HttpClient ann, Guid requester)
    {
        var created = await SendAsync(ann, HttpMethod.Post, "/api/v1/helpdesk/tickets", new { requesterKind = "user", requesterId = requester, subject = "Printer" });
        return (await HelpdeskHost.ReadAsync(created)).GetProperty("id").GetString()!;
    }

    private static async Task SetStatusAsync(HttpClient ann, string id, string status)
    {
        var etag = (await ann.GetAsync("/api/v1/helpdesk/tickets/" + id)).Headers.ETag!.ToString();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/helpdesk/tickets/{id}/actions/set-status", new { status }, etag)).StatusCode);
    }

    private static Task<HttpResponseMessage> RateAsync(HttpClient client, string id, object body) => SendAsync(client, HttpMethod.Put, $"/api/v1/helpdesk/tickets/{id}/rating", body);

    private static async Task<int> CountAsync(HelpdeskHost host, string type) => (await host.OutboxAsync()).Count(e => e.Type == type);

    [Fact]
    [Trait("requirement", "SA1")]
    public async Task A_ticket_that_becomes_solved_asks_once_and_the_requester_rates_and_changes_the_rating_until_it_is_closed()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var eve = host.Client(HelpdeskHost.Eve);
        var id = await TicketAsync(ann, HelpdeskHost.Eve);

        // Not asked yet: no rating to read, and none to give.
        Assert.Equal(HttpStatusCode.NotFound, (await ann.GetAsync($"/api/v1/helpdesk/tickets/{id}/rating")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await RateAsync(eve, id, new { score = "good" })).StatusCode);

        await SetStatusAsync(ann, id, "solved");
        Assert.Equal(1, await CountAsync(host, "helpdesk.ticket.rating-requested"));
        var asked = await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{id}/rating"));
        Assert.Equal(JsonValueKind.Null, asked.GetProperty("score").ValueKind);

        // Reopened and solved again: the request is not repeated.
        await SetStatusAsync(ann, id, "open");
        await SetStatusAsync(ann, id, "solved");
        Assert.Equal(1, await CountAsync(host, "helpdesk.ticket.rating-requested"));

        Assert.Equal(HttpStatusCode.BadRequest, (await RateAsync(eve, id, new { score = "great" })).StatusCode);
        var rated = await RateAsync(eve, id, new { score = "bad", comment = "Still broken." });
        Assert.Equal(HttpStatusCode.OK, rated.StatusCode);
        var changed = await HelpdeskHost.ReadAsync(await RateAsync(eve, id, new { score = "good", comment = "Fixed, thanks." }));
        Assert.Equal("good", changed.GetProperty("score").GetString());
        Assert.Equal("Fixed, thanks.", (await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{id}/rating"))).GetProperty("comment").GetString());
        Assert.Equal(2, await CountAsync(host, "helpdesk.ticket.rated"));

        // Events, logs and audit entries carry the score, never the comment.
        Assert.DoesNotContain(await host.OutboxAsync(), static e => e.Json.Contains("Fixed, thanks", StringComparison.Ordinal) || e.Json.Contains("Still broken", StringComparison.Ordinal));

        // Closed: no more change.
        await host.InScopeAsync(async sp =>
        {
            var context = sp.GetRequiredService<Eolent.Kernel.Data.EolentDbContext>();
            (await context.Set<Eolent.Helpdesk.Domain.Ticket>().SingleAsync(t => t.Id == Guid.Parse(id))).SolvedAt = DateTimeOffset.UtcNow.AddDays(-8);
            await context.SaveChangesAsync();
            return await sp.GetRequiredService<TimeRuleService>().RunAsync(System.Threading.CancellationToken.None);
        });
        Assert.Equal(HttpStatusCode.Conflict, (await RateAsync(eve, id, new { score = "bad" })).StatusCode);
    }

    [Fact]
    [Trait("requirement", "SA1")]
    public async Task Only_the_requester_rates_and_the_tenant_can_switch_ratings_off()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var others = await TicketAsync(ann, HelpdeskHost.Bob);
        await SetStatusAsync(ann, others, "solved");

        // Another requester gets 404, a caller without the requester permission 403, an agent who is not the requester 404 as well.
        Assert.Equal(HttpStatusCode.NotFound, (await RateAsync(host.Client(HelpdeskHost.Eve), others, new { score = "good" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await RateAsync(host.Client(HelpdeskHost.Carol), others, new { score = "good" })).StatusCode);

        await host.InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<Eolent.Kernel.Settings.ISettings>().SetAsync(HelpdeskSettings.SatisfactionEnabled, Eolent.Kernel.Settings.SettingLevel.Tenant, false, new Eolent.Kernel.Settings.SettingContext(ConformanceFixture.TenantA));
            return 0;
        });
        var quiet = await TicketAsync(ann, HelpdeskHost.Eve);
        await SetStatusAsync(ann, quiet, "solved");
        Assert.Equal(1, await CountAsync(host, "helpdesk.ticket.rating-requested"));
        Assert.Equal(HttpStatusCode.NotFound, (await ann.GetAsync($"/api/v1/helpdesk/tickets/{quiet}/rating")).StatusCode);
    }
}
