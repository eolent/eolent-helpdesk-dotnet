using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Helpdesk.Tests;

/// <summary>Views: the built-in ones and the filters a tenant saves (PRD AS1).</summary>
public sealed class ViewTests
{
    private static readonly string[] UrgentOnly = ["urgent"];
    private static readonly string[] ExtremeOnly = ["extreme"];
    private static readonly string[] NormalOnly = ["normal"];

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

    private static async Task<string> TicketAsync(HttpClient ann, string subject, object? extra = null, string? status = null)
    {
        var body = new System.Collections.Generic.Dictionary<string, object?> { ["requesterKind"] = "person", ["requesterId"] = Guid.Parse("11111111-0000-4000-8000-0000000000bb"), ["subject"] = subject };
        if (extra is not null)
        {
            foreach (var p in extra.GetType().GetProperties())
            {
                body[p.Name] = p.GetValue(extra);
            }
        }

        var id = (await HelpdeskHost.ReadAsync(await SendAsync(ann, HttpMethod.Post, "/api/v1/helpdesk/tickets", body))).GetProperty("id").GetString()!;
        if (status is not null)
        {
            var etag = (await ann.GetAsync("/api/v1/helpdesk/tickets/" + id)).Headers.ETag!.ToString();
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/helpdesk/tickets/{id}/actions/set-status", new { status }, etag)).StatusCode);
        }

        return id;
    }

    private static async Task<string[]> SubjectsAsync(HttpClient client, string view)
    {
        var response = await client.GetAsync($"/api/v1/helpdesk/views/{view}/tickets");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return [.. (await HelpdeskHost.ReadAsync(response)).GetProperty("items").EnumerateArray().Select(static t => t.GetProperty("subject").GetString()!).Order()];
    }

    [Fact]
    [Trait("requirement", "AS1")]
    public async Task The_built_in_views_show_the_tickets_the_caller_works_and_the_unassigned_ones_of_their_teams()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var listed = (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/views"))).GetProperty("items");
        Assert.Equal(["mine", "my-teams-unassigned", "all-open", "overdue", "waiting"], listed.EnumerateArray().Select(static v => v.GetProperty("id").GetString()!));

        var team = (await HelpdeskHost.ReadAsync(await SendAsync(ann, HttpMethod.Post, "/api/v1/helpdesk/teams", new { name = "Support" }))).GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/helpdesk/teams/{team}/members", new { userId = HelpdeskHost.Ann })).StatusCode);
        await TicketAsync(ann, "Mine open", new { assigneeId = HelpdeskHost.Ann });
        await TicketAsync(ann, "Mine solved", new { assigneeId = HelpdeskHost.Ann }, "solved");
        await TicketAsync(ann, "Team free", new { teamId = Guid.Parse(team) });
        await TicketAsync(ann, "Nobody free");
        await TicketAsync(ann, "Waiting", null, "waitingForRequester");
        var late = await TicketAsync(ann, "Late");
        var etag = (await ann.GetAsync("/api/v1/helpdesk/tickets/" + late)).Headers.ETag!.ToString();
        using var patch = new HttpRequestMessage(HttpMethod.Patch, "/api/v1/helpdesk/tickets/" + late) { Content = new StringContent(JsonSerializer.Serialize(new { resolutionDueAt = DateTimeOffset.UtcNow.AddHours(-2) }), Encoding.UTF8, "application/merge-patch+json") };
        patch.Headers.TryAddWithoutValidation("If-Match", etag);
        Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(patch)).StatusCode);

        Assert.Equal(["Mine open"], await SubjectsAsync(ann, "mine"));
        Assert.Equal(["Team free"], await SubjectsAsync(ann, "my-teams-unassigned"));
        Assert.Equal(["Late", "Mine open", "Nobody free", "Team free", "Waiting"], await SubjectsAsync(ann, "all-open"));
        Assert.Equal(["Waiting"], await SubjectsAsync(ann, "waiting"));
        Assert.Equal(["Late"], await SubjectsAsync(ann, "overdue"));

        // Overdue and due before a later moment must both hold: the earlier moment counts, so only the overdue ticket shows.
        var both = (await HelpdeskHost.ReadAsync(await SendAsync(ann, HttpMethod.Post, "/api/v1/helpdesk/views", new { name = "Both", filter = new { overdue = true, dueBefore = DateTimeOffset.UtcNow.AddDays(1) } }))).GetProperty("id").GetString()!;
        Assert.Equal(["Late"], await SubjectsAsync(ann, both));

        // A reader who works nothing and belongs to no team sees empty personal views, never everybody's.
        var bob = host.Client(HelpdeskHost.Bob);
        Assert.Empty(await SubjectsAsync(bob, "mine"));
        Assert.Empty(await SubjectsAsync(bob, "my-teams-unassigned"));
        Assert.Equal(HttpStatusCode.NotFound, (await ann.GetAsync("/api/v1/helpdesk/views/nope/tickets")).StatusCode);
    }

    [Fact]
    [Trait("requirement", "AS1")]
    public async Task A_tenant_defines_a_view_by_filters_changes_it_and_a_bad_filter_is_refused()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        await TicketAsync(ann, "Urgent one", new { priority = "urgent" });
        await TicketAsync(ann, "Urgent two", new { priority = "urgent" });
        await TicketAsync(ann, "Normal");

        var created = await SendAsync(ann, HttpMethod.Post, "/api/v1/helpdesk/views", new { name = "Urgent", filter = new { priority = UrgentOnly } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var etag = created.Headers.ETag!.ToString();
        var view = (await HelpdeskHost.ReadAsync(created)).GetProperty("id").GetString()!;
        Assert.Equal(["Urgent one", "Urgent two"], await SubjectsAsync(ann, view));
        var paged = await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/views/{view}/tickets?limit=1"));
        Assert.Single(paged.GetProperty("items").EnumerateArray());

        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(ann, HttpMethod.Post, "/api/v1/helpdesk/views", new { name = "urgent" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, HttpMethod.Post, "/api/v1/helpdesk/views", new { name = "Bad", filter = new { priority = ExtremeOnly } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, HttpMethod.Post, "/api/v1/helpdesk/views", new { name = "Typo", filter = new { prioritty = UrgentOnly } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, HttpMethod.Post, "/api/v1/helpdesk/views", new { name = "Who", filter = new { assignee = "everybody" } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, HttpMethod.Post, "/api/v1/helpdesk/views", new { name = "Team", filter = new { teamId = new[] { Guid.NewGuid() } } })).StatusCode);

        var changed = await SendAsync(ann, HttpMethod.Patch, "/api/v1/helpdesk/views/" + view, new { filter = new { priority = NormalOnly } }, etag);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(["Normal"], await SubjectsAsync(ann, view));

        // The built-in views cannot be changed, and a reader cannot define one.
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(ann, HttpMethod.Patch, "/api/v1/helpdesk/views/mine", new { name = "x" }, etag)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(host.Client(HelpdeskHost.Bob), HttpMethod.Post, "/api/v1/helpdesk/views", new { name = "Mine too" })).StatusCode);
        var inactive = await SendAsync(ann, HttpMethod.Patch, "/api/v1/helpdesk/views/" + view, new { active = false }, changed.Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.OK, inactive.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ann.GetAsync($"/api/v1/helpdesk/views/{view}/tickets")).StatusCode);
        Assert.DoesNotContain((await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/views?active=true"))).GetProperty("items").EnumerateArray(), v => v.GetProperty("id").GetString() == view);
    }
}
