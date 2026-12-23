using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Helpdesk.Tests;

/// <summary>Links of a ticket to other tickets and to records of other modules (PRD T5).</summary>
public sealed class LinkTests
{
    private static readonly Guid Person = Guid.Parse("11111111-0000-4000-8000-0000000000aa");

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = HelpdeskHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await client.SendAsync(request);
    }

    private static async Task<string> OpenAsync(HttpClient client)
    {
        var response = await PostAsync(client, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject = "Printer is on fire" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await HelpdeskHost.ReadAsync(response)).GetProperty("id").GetString()!;
    }

    private static async Task<List<JsonElement>> LinksAsync(HttpClient client, string id)
        => (await HelpdeskHost.ReadAsync(await client.GetAsync($"/api/v1/helpdesk/tickets/{id}/links"))).GetProperty("items").EnumerateArray().ToList();

    [Fact]
    [Trait("requirement", "T5")]
    public async Task A_ticket_is_linked_to_another_ticket_and_to_a_record_and_the_other_ticket_sees_it()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var a = await OpenAsync(ann);
        var b = await OpenAsync(ann);

        var related = await PostAsync(ann, $"/api/v1/helpdesk/tickets/{a}/links", new { kind = "duplicateOf", ticketId = b });
        Assert.Equal(HttpStatusCode.Created, related.StatusCode);
        var record = await PostAsync(ann, $"/api/v1/helpdesk/tickets/{a}/links", new { kind = "record", module = "crm", entityType = "Deal", entityId = "d-42" });
        Assert.Equal(HttpStatusCode.Created, record.StatusCode);

        var own = await LinksAsync(ann, a);
        Assert.Equal(["duplicateOf", "record"], own.Select(static l => l.GetProperty("kind").GetString()));
        Assert.Equal(["out", "out"], own.Select(static l => l.GetProperty("direction").GetString()));
        Assert.Equal(b, own[0].GetProperty("ticketId").GetString());
        Assert.Equal("d-42", own[1].GetProperty("entityId").GetString());

        var other = Assert.Single(await LinksAsync(ann, b));
        Assert.Equal("in", other.GetProperty("direction").GetString());
        Assert.Equal(a, other.GetProperty("ticketId").GetString());

        var id = own[1].GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await ann.DeleteAsync($"/api/v1/helpdesk/tickets/{a}/links/{id}")).StatusCode);
        Assert.Single(await LinksAsync(ann, a));
        Assert.Equal(HttpStatusCode.NotFound, (await ann.DeleteAsync($"/api/v1/helpdesk/tickets/{a}/links/{id}")).StatusCode);
    }

    [Fact]
    [Trait("requirement", "T5")]
    public async Task A_link_to_oneself_to_nothing_to_a_reserved_kind_or_without_its_fields_is_refused_and_so_is_a_reader()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var a = await OpenAsync(ann);
        var b = await OpenAsync(ann);
        var url = $"/api/v1/helpdesk/tickets/{a}/links";

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, url, new { kind = "related", ticketId = a })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, url, new { kind = "related", ticketId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, url, new { kind = "mergedInto", ticketId = b })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, url, new { kind = "record", module = "bad module", entityType = "X", entityId = "1" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, url, new { kind = "record", module = "crm", entityType = "X" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(host.Client(HelpdeskHost.Bob), url, new { kind = "related", ticketId = b })).StatusCode);
        Assert.Empty(await LinksAsync(ann, a));
    }

    [Fact]
    [Trait("requirement", "T5")]
    public async Task A_pair_of_tickets_counts_once_per_kind_from_either_end_and_records_with_a_separator_stay_apart()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var a = await OpenAsync(ann);
        var b = await OpenAsync(ann);
        var url = $"/api/v1/helpdesk/tickets/{a}/links";

        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, url, new { kind = "related", ticketId = b })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(ann, url, new { kind = "related", ticketId = b })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{b}/links", new { kind = "related", ticketId = a })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, url, new { kind = "duplicateOf", ticketId = b })).StatusCode);

        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, url, new { kind = "record", module = "crm", entityType = "A|B", entityId = "C" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, url, new { kind = "record", module = "crm", entityType = "A", entityId = "B|C" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(ann, url, new { kind = "record", module = "crm", entityType = "A", entityId = "B|C" })).StatusCode);
    }

    [Fact]
    [Trait("requirement", "T5")]
    public async Task A_twenty_first_link_is_refused()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var a = await OpenAsync(ann);
        var url = $"/api/v1/helpdesk/tickets/{a}/links";

        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, url, new { kind = "record", module = "crm", entityType = "Deal", entityId = "d-" + i })).StatusCode);
        }

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PostAsync(ann, url, new { kind = "record", module = "crm", entityType = "Deal", entityId = "d-21" })).StatusCode);
        Assert.Equal(20, (await LinksAsync(ann, a)).Count);
    }

    [Fact]
    [Trait("requirement", "T5")]
    public async Task A_closed_ticket_takes_no_link()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var a = await OpenAsync(ann);
        var b = await OpenAsync(ann);
        var marked = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/helpdesk/tickets/{a}/actions/mark-spam");
        marked.Headers.TryAddWithoutValidation("If-Match", (await ann.GetAsync("/api/v1/helpdesk/tickets/" + a)).Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(marked)).StatusCode);

        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{a}/links", new { kind = "related", ticketId = b })).StatusCode);
    }
}
