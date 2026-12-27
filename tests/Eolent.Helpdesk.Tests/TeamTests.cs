using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Mail;

namespace Eolent.Helpdesk.Tests;

/// <summary>Teams, their members, tickets that belong to a team and support addresses that belong to one (PRD TM1, T4, CH1).</summary>
public sealed class TeamTests
{
    private static readonly Guid Person = Guid.Parse("11111111-0000-4000-8000-0000000000aa");

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = HelpdeskHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, object body, string mediaType = "application/json")
    {
        var etag = (await client.GetAsync(url)).Headers.ETag!.ToString();
        var request = new HttpRequestMessage(method, url) { Content = new StringContent(body is string text ? text : JsonSerializer.Serialize(body), Encoding.UTF8, mediaType) };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await client.SendAsync(request);
    }

    private static async Task<string> TeamAsync(HttpClient client, string name, string? priority = null, params Guid[] members)
    {
        var created = await PostAsync(client, "/api/v1/helpdesk/teams", new { name, defaultPriority = priority });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await HelpdeskHost.ReadAsync(created)).GetProperty("id").GetString()!;
        foreach (var member in members)
        {
            Assert.Equal(HttpStatusCode.Created, (await PostAsync(client, $"/api/v1/helpdesk/teams/{id}/members", new { userId = member })).StatusCode);
        }

        return id;
    }

    private static async Task<JsonElement> TicketAsync(HttpClient client, string id) => await HelpdeskHost.ReadAsync(await client.GetAsync("/api/v1/helpdesk/tickets/" + id));

    [Fact]
    [Trait("requirement", "TM1")]
    public async Task A_team_has_a_unique_name_members_who_are_active_users_and_is_deactivated_not_deleted()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var id = await TeamAsync(ann, "Billing", "high", HelpdeskHost.Bob);

        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(ann, "/api/v1/helpdesk/teams", new { name = " billing " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/teams", new { name = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/teams", new { name = "Odd", defaultPriority = "whenever" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(ann, $"/api/v1/helpdesk/teams/{id}/members", new { userId = HelpdeskHost.Bob })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, $"/api/v1/helpdesk/teams/{id}/members", new { userId = HelpdeskHost.Ghost })).StatusCode);

        var team = await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/teams/" + id));
        Assert.Equal("high", team.GetProperty("defaultPriority").GetString());
        Assert.Equal(HelpdeskHost.Bob, Assert.Single(team.GetProperty("members").EnumerateArray()).GetProperty("userId").GetGuid());

        var away = await PostAsync(ann, $"/api/v1/helpdesk/teams/{id}/members/{HelpdeskHost.Bob}/actions/set-away", new { away = true });
        Assert.Equal(HttpStatusCode.OK, away.StatusCode);
        Assert.True((await HelpdeskHost.ReadAsync(away)).GetProperty("away").GetBoolean());

        var renamed = await SendAsync(ann, HttpMethod.Patch, "/api/v1/helpdesk/teams/" + id, new { name = "Accounts", active = false });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var body = await HelpdeskHost.ReadAsync(renamed);
        Assert.Equal("Accounts", body.GetProperty("name").GetString());
        Assert.False(body.GetProperty("active").GetBoolean());
        var list = (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/teams"))).GetProperty("items");
        Assert.Equal(1, list.GetArrayLength());

        var cleared = await SendAsync(ann, HttpMethod.Patch, "/api/v1/helpdesk/teams/" + id, """{"defaultPriority":null}""");
        Assert.Equal(JsonValueKind.Null, (await HelpdeskHost.ReadAsync(cleared)).GetProperty("defaultPriority").ValueKind);

        Assert.Equal(HttpStatusCode.NoContent, (await ann.DeleteAsync($"/api/v1/helpdesk/teams/{id}/members/{HelpdeskHost.Bob}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ann.DeleteAsync($"/api/v1/helpdesk/teams/{id}/members/{HelpdeskHost.Bob}")).StatusCode);

        // Only a manager changes teams; a user without the permission reads nothing.
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(host.Client(HelpdeskHost.Bob), "/api/v1/helpdesk/teams", new { name = "Mine" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client(HelpdeskHost.Carol).GetAsync("/api/v1/helpdesk/teams")).StatusCode);
    }

    [Fact]
    [Trait("requirement", "T4")]
    [Trait("requirement", "TM1")]
    public async Task A_ticket_of_a_team_takes_its_default_priority_and_an_assignee_who_is_a_member_of_it()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var billing = await TeamAsync(ann, "Billing", "high", HelpdeskHost.Bob);
        var support = await TeamAsync(ann, "Support", null, HelpdeskHost.Carol);

        var created = await PostAsync(ann, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject = "Invoice", teamId = billing });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var ticket = await HelpdeskHost.ReadAsync(created);
        Assert.Equal("high", ticket.GetProperty("priority").GetString());
        Assert.Equal(billing, ticket.GetProperty("teamId").GetString());
        var id = ticket.GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject = "x", teamId = billing, assigneeId = HelpdeskHost.Carol })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject = "x", teamId = Guid.NewGuid() })).StatusCode);

        var url = "/api/v1/helpdesk/tickets/" + id;
        // A member can be the assignee, a user outside the team cannot.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, HttpMethod.Patch, url, $$"""{"assigneeId":"{{HelpdeskHost.Bob}}"}""", "application/merge-patch+json")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, HttpMethod.Patch, url, $$"""{"assigneeId":"{{HelpdeskHost.Carol}}"}""", "application/merge-patch+json")).StatusCode);

        // Sending back the assignee a ticket already has is no change, even when the member has left the team since.
        Assert.Equal(HttpStatusCode.NoContent, (await ann.DeleteAsync($"/api/v1/helpdesk/teams/{billing}/members/{HelpdeskHost.Bob}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, HttpMethod.Patch, url, $$"""{"assigneeId":"{{HelpdeskHost.Bob}}","subject":"Invoice 2"}""", "application/merge-patch+json")).StatusCode);

        // Moving the ticket to another team clears an assignee who is not in it, and the history says so.
        var moved = await SendAsync(ann, HttpMethod.Patch, url, $$"""{"teamId":"{{support}}"}""", "application/merge-patch+json");
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        var after = await HelpdeskHost.ReadAsync(moved);
        Assert.Equal(support, after.GetProperty("teamId").GetString());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("assigneeId").ValueKind);
        var fields = (await HelpdeskHost.ReadAsync(await ann.GetAsync(url + "/history"))).GetProperty("items").EnumerateArray().Select(static h => h.GetProperty("field").GetString()).ToList();
        Assert.Contains("team", fields);

        var byTeam = (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets?filter[team]=" + support))).GetProperty("items");
        Assert.Equal(id, Assert.Single(byTeam.EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(0, (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets?filter[team]=" + billing))).GetProperty("items").GetArrayLength());

        // An inactive team cannot be given to a ticket; null clears the team.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, HttpMethod.Patch, "/api/v1/helpdesk/teams/" + billing, new { active = false })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, HttpMethod.Patch, url, $$"""{"teamId":"{{billing}}"}""", "application/merge-patch+json")).StatusCode);
        var cleared = await SendAsync(ann, HttpMethod.Patch, url, """{"teamId":null}""", "application/merge-patch+json");
        Assert.Equal(JsonValueKind.Null, (await HelpdeskHost.ReadAsync(cleared)).GetProperty("teamId").ValueKind);
    }

    [Fact]
    [Trait("requirement", "CH1")]
    [Trait("requirement", "TM1")]
    public async Task Mail_to_the_support_address_of_a_team_opens_a_ticket_of_that_team_with_its_priority()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var team = await TeamAsync(ann, "Billing", "urgent");
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/support-addresses", new { address = "billing@helpdesk.example.test", teamId = Guid.NewGuid() })).StatusCode);
        var added = await PostAsync(ann, "/api/v1/helpdesk/support-addresses", new { address = "billing@helpdesk.example.test", teamId = team });
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        Assert.Equal(team, (await HelpdeskHost.ReadAsync(added)).GetProperty("teamId").GetString());
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, "/api/v1/helpdesk/support-addresses", new { address = HelpdeskHost.Support })).StatusCode);

        await host.ReceiveAsync(new InboundMailMessage("<t1@x>", new InboundMailAddress("someone@example.test"), [new InboundMailAddress("billing@helpdesk.example.test")], "Invoice", DateTimeOffset.UtcNow, [], null, null, null, "Hello.", null));
        await host.ReceiveAsync(new InboundMailMessage("<t2@x>", new InboundMailAddress("other@example.test"), [new InboundMailAddress(HelpdeskHost.Support)], "General", DateTimeOffset.UtcNow, [], null, null, null, "Hello.", null));

        var items = (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets?filter[status]=new"))).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        var billing = items.Single(t => t.GetProperty("subject").GetString() == "Invoice");
        Assert.Equal(team, billing.GetProperty("teamId").GetString());
        Assert.Equal("urgent", billing.GetProperty("priority").GetString());
        var general = items.Single(t => t.GetProperty("subject").GetString() == "General");
        Assert.Equal(JsonValueKind.Null, general.GetProperty("teamId").ValueKind);
        Assert.Equal("normal", general.GetProperty("priority").GetString());

        // A team that was deactivated owns no new tickets and gives them no priority.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, HttpMethod.Patch, "/api/v1/helpdesk/teams/" + team, new { active = false })).StatusCode);
        await host.ReceiveAsync(new InboundMailMessage("<t3@x>", new InboundMailAddress("third@example.test"), [new InboundMailAddress("billing@helpdesk.example.test")], "Late", DateTimeOffset.UtcNow, [], null, null, null, "Hello.", null));
        var late = (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets?filter[status]=new"))).GetProperty("items").EnumerateArray().Single(t => t.GetProperty("subject").GetString() == "Late");
        Assert.Equal(JsonValueKind.Null, late.GetProperty("teamId").ValueKind);
        Assert.Equal("normal", late.GetProperty("priority").GetString());
    }

    [Fact]
    [Trait("requirement", "AS3")]
    public async Task A_member_marks_themselves_away_and_back_and_a_stranger_to_the_team_cannot()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var dora = host.Client(HelpdeskHost.Dora);
        var bob = host.Client(HelpdeskHost.Bob);
        var id = (await HelpdeskHost.ReadAsync(await PostAsync(ann, "/api/v1/helpdesk/teams", new { name = "Billing" }))).GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/teams/{id}/members", new { userId = HelpdeskHost.Dora })).StatusCode);

        var away = await PostAsync(dora, $"/api/v1/helpdesk/teams/{id}/actions/set-my-away", new { away = true });
        Assert.Equal(HttpStatusCode.OK, away.StatusCode);
        Assert.True((await HelpdeskHost.ReadAsync(away)).GetProperty("away").GetBoolean());
        Assert.False((await HelpdeskHost.ReadAsync(await PostAsync(dora, $"/api/v1/helpdesk/teams/{id}/actions/set-my-away", new { away = false }))).GetProperty("away").GetBoolean());

        // Bob cannot update tickets and is not a member: refused, and Dora's switch is out of his reach.
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(bob, $"/api/v1/helpdesk/teams/{id}/actions/set-my-away", new { away = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(ann, $"/api/v1/helpdesk/teams/{id}/actions/set-my-away", new { away = true })).StatusCode);
    }
}
