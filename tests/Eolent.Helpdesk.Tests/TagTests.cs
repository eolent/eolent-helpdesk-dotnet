using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace Eolent.Helpdesk.Tests;

/// <summary>Tags on tickets (PRD T4).</summary>
public sealed class TagTests
{
    private static readonly Guid Person = Guid.Parse("11111111-0000-4000-8000-0000000000bb");

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = HelpdeskHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await client.SendAsync(request);
    }

    private static async Task<string> TicketAsync(HttpClient client, string subject = "Printer")
        => (await HelpdeskHost.ReadAsync(await PostAsync(client, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject }))).GetProperty("id").GetString()!;

    private static async Task<string[]> TagsAsync(HttpClient client, string ticket)
        => [.. (await HelpdeskHost.ReadAsync(await client.GetAsync($"/api/v1/helpdesk/tickets/{ticket}/tags"))).GetProperty("items").EnumerateArray().Select(static t => t.GetString()!)];

    [Fact]
    [Trait("requirement", "T4")]
    public async Task A_user_tags_a_ticket_and_the_list_filters_by_tag_without_regard_to_case()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var bob = host.Client(HelpdeskHost.Bob);
        var one = await TicketAsync(ann);
        var two = await TicketAsync(ann, "Mail");

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(bob, $"/api/v1/helpdesk/tickets/{one}/tags", new { label = "vip" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{one}/tags", new { label = "  VIP  " })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{one}/tags", new { label = "vip" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{one}/tags", new { label = "Billing issue" })).StatusCode);
        Assert.Equal(["VIP", "Billing issue"], await TagsAsync(bob, one));
        Assert.Empty(await TagsAsync(bob, two));

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{one}/tags", new { label = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{one}/tags", new { label = new string('x', 51) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{one}/tags", new { label = "billing/urgent" })).StatusCode);

        var tagged = await HelpdeskHost.ReadAsync(await bob.GetAsync("/api/v1/helpdesk/tickets?filter[tag]=vip"));
        Assert.Equal(one, Assert.Single(tagged.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
        Assert.Empty((await HelpdeskHost.ReadAsync(await bob.GetAsync("/api/v1/helpdesk/tickets?filter[tag]=other"))).GetProperty("items").EnumerateArray());

        Assert.Equal(HttpStatusCode.NotFound, (await ann.DeleteAsync($"/api/v1/helpdesk/tickets/{one}/tags/none")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ann.DeleteAsync($"/api/v1/helpdesk/tickets/{one}/tags/vip")).StatusCode);
        Assert.Equal(["Billing issue"], await TagsAsync(ann, one));
        Assert.Equal(HttpStatusCode.NoContent, (await ann.DeleteAsync($"/api/v1/helpdesk/tickets/{one}/tags/Billing%20issue")).StatusCode);
        Assert.Empty(await TagsAsync(ann, one));
    }

    [Fact]
    [Trait("requirement", "T4")]
    public async Task A_ticket_takes_twenty_tags_and_a_closed_ticket_none()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var ticket = await TicketAsync(ann);
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{ticket}/tags", new { label = "t" + i })).StatusCode);
        }

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{ticket}/tags", new { label = "one too many" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{ticket}/tags", new { label = "T3" })).StatusCode);

        using var spam = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/helpdesk/tickets/{ticket}/actions/mark-spam");
        spam.Headers.TryAddWithoutValidation("If-Match", (await ann.GetAsync("/api/v1/helpdesk/tickets/" + ticket)).Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(spam)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{ticket}/tags", new { label = "late" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await ann.DeleteAsync($"/api/v1/helpdesk/tickets/{ticket}/tags/t1")).StatusCode);
    }
}
