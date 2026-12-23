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
using Eolent.Kernel.Mail;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Helpdesk.Tests;

/// <summary>Merging a ticket into another of the same requester (PRD T6).</summary>
public sealed class MergeTests
{
    private const string Requester = "requester@example.test";

    private static InboundMailMessage Mail(string id, string from, string to, string subject, string text)
        => new(id, new InboundMailAddress(from), [new InboundMailAddress(to)], subject, DateTimeOffset.UtcNow, [], null, null, null, text, null);

    private static async Task<HelpdeskHost> HostAsync()
    {
        var host = new HelpdeskHost();
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/helpdesk/support-addresses") { Content = HelpdeskHost.Json(new { address = HelpdeskHost.Support }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, (await host.Client(HelpdeskHost.Ann).SendAsync(request)).StatusCode);
        return host;
    }

    private static async Task<(string Id, string Token)> OpenByMailAsync(HelpdeskHost host, string from, string messageId, string text)
    {
        var before = (await TicketIdsAsync(host)).ToHashSet();
        await host.ReceiveAsync(Mail(messageId, from, HelpdeskHost.Support, "Question " + messageId, text));
        var id = (await TicketIdsAsync(host)).Single(i => !before.Contains(i));
        var token = await host.InScopeAsync(async sp => (await sp.GetRequiredService<TicketService>().GetRequiredAsync(Guid.Parse(id), CancellationToken.None)).Token);
        return (id, token);
    }

    private static async Task<List<string>> TicketIdsAsync(HelpdeskHost host)
    {
        var ids = new List<string>();
        foreach (var status in new[] { "new", "open", "waitingForRequester", "closed" })
        {
            var page = await HelpdeskHost.ReadAsync(await host.Client(HelpdeskHost.Ann).GetAsync("/api/v1/helpdesk/tickets?filter[status]=" + status));
            ids.AddRange(page.GetProperty("items").EnumerateArray().Select(static t => t.GetProperty("id").GetString()!));
        }

        return ids;
    }

    private static async Task<HttpResponseMessage> MergeAsync(HelpdeskHost host, HttpClient client, string id, object body)
    {
        var etag = (await client.GetAsync("/api/v1/helpdesk/tickets/" + id)).Headers.ETag!.ToString();
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/helpdesk/tickets/{id}/actions/merge") { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await client.SendAsync(request);
    }

    private static async Task<List<string?>> TextsAsync(HttpClient client, string id)
        => (await HelpdeskHost.ReadAsync(await client.GetAsync($"/api/v1/helpdesk/tickets/{id}/messages"))).GetProperty("items").EnumerateArray().Select(static m => m.GetProperty("body").GetString()).ToList();

    [Fact]
    [Trait("requirement", "T6")]
    public async Task A_merged_ticket_is_closed_its_messages_and_links_move_and_a_link_says_where_it_went()
    {
        await using var host = await HostAsync();
        var ann = host.Client(HelpdeskHost.Ann);
        var (a, _) = await OpenByMailAsync(host, Requester, "<m1@x>", "First question.");
        var (b, _) = await OpenByMailAsync(host, Requester, "<m2@x>", "Second question.");
        var record = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/helpdesk/tickets/{a}/links") { Content = HelpdeskHost.Json(new { kind = "record", module = "crm", entityType = "Deal", entityId = "d-1" }) };
        record.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, (await ann.SendAsync(record)).StatusCode);

        var merged = await MergeAsync(host, ann, a, new { targetId = b });
        Assert.Equal(HttpStatusCode.OK, merged.StatusCode);
        Assert.Equal(b, (await HelpdeskHost.ReadAsync(merged)).GetProperty("id").GetString());

        Assert.Equal(["Second question.", "First question."], (await TextsAsync(ann, b)).OrderBy(static t => t == "First question." ? 1 : 0).ToList());
        Assert.Empty(await TextsAsync(ann, a));
        var source = await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + a));
        Assert.Equal("closed", source.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, source.GetProperty("closedAt").ValueKind);

        var sourceLinks = (await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{a}/links"))).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["mergedInto"], sourceLinks.Select(static l => l.GetProperty("kind").GetString()));
        var survivorLinks = (await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{b}/links"))).GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(survivorLinks, static l => l.GetProperty("kind").GetString() == "record" && l.GetProperty("entityId").GetString() == "d-1" && l.GetProperty("direction").GetString() == "out");

        // The record link of the merged ticket is gone from it and the merge link cannot be removed by hand.
        var mergeLinkId = sourceLinks[0].GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.Conflict, (await ann.DeleteAsync($"/api/v1/helpdesk/tickets/{a}/links/{mergeLinkId}")).StatusCode);
    }

    [Fact]
    [Trait("requirement", "T6")]
    public async Task A_message_to_a_merged_ticket_is_added_to_the_survivor_and_opens_nothing()
    {
        await using var host = await HostAsync();
        var ann = host.Client(HelpdeskHost.Ann);
        var (a, tokenA) = await OpenByMailAsync(host, Requester, "<n1@x>", "First question.");
        var (b, _) = await OpenByMailAsync(host, Requester, "<n2@x>", "Second question.");
        Assert.Equal(HttpStatusCode.OK, (await MergeAsync(host, ann, a, new { targetId = b })).StatusCode);
        var before = (await TicketIdsAsync(host)).Count;

        await host.ReceiveAsync(Mail("<n3@x>", Requester, TicketMail.ReplyAddress(HelpdeskHost.Support, tokenA), "Re: Question", "Any news?"));

        Assert.Equal(before, (await TicketIdsAsync(host)).Count);
        Assert.Contains("Any news?", await TextsAsync(ann, b));
        Assert.Empty(await TextsAsync(ann, a));
    }

    [Fact]
    [Trait("requirement", "T6")]
    public async Task A_reply_that_names_an_old_message_of_a_merged_chain_reaches_the_last_survivor()
    {
        await using var host = await HostAsync();
        var ann = host.Client(HelpdeskHost.Ann);
        var (a, _) = await OpenByMailAsync(host, Requester, "<q1@x>", "First.");
        var (b, _) = await OpenByMailAsync(host, Requester, "<q2@x>", "Second.");
        var (c, _) = await OpenByMailAsync(host, Requester, "<q3@x>", "Third.");
        Assert.Equal(HttpStatusCode.OK, (await MergeAsync(host, ann, a, new { targetId = b })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await MergeAsync(host, ann, b, new { targetId = c })).StatusCode);
        var before = (await TicketIdsAsync(host)).Count;

        // Only a header names the old message: the message moved with the merges, so the header finds the last survivor.
        await host.ReceiveAsync(new InboundMailMessage("<q4@x>", new InboundMailAddress(Requester), [new InboundMailAddress(HelpdeskHost.Support)], "Unrelated subject", DateTimeOffset.UtcNow, [], "<q1@x>", null, null, "Still there?", null));

        Assert.Equal(before, (await TicketIdsAsync(host)).Count);
        Assert.Contains("Still there?", await TextsAsync(ann, c));
        Assert.Equal(HttpStatusCode.OK, (await ann.GetAsync("/api/v1/helpdesk/tickets/" + a)).StatusCode);
    }

    [Fact]
    [Trait("requirement", "T6")]
    public async Task Only_tickets_of_the_same_requester_that_are_open_are_merged_by_someone_who_may()
    {
        await using var host = await HostAsync();
        var ann = host.Client(HelpdeskHost.Ann);
        var (a, _) = await OpenByMailAsync(host, Requester, "<p1@x>", "One.");
        var (other, _) = await OpenByMailAsync(host, "someone.else@example.test", "<p2@x>", "Two.");
        var (c, _) = await OpenByMailAsync(host, Requester, "<p3@x>", "Three.");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await MergeAsync(host, ann, a, new { targetId = other })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await MergeAsync(host, ann, a, new { targetId = a })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await MergeAsync(host, ann, a, new { targetId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await MergeAsync(host, host.Client(HelpdeskHost.Bob), a, new { targetId = c })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await MergeAsync(host, ann, a, new { targetId = c })).StatusCode);
        // The merged ticket is closed: it is neither merged again nor the target of another merge.
        Assert.Equal(HttpStatusCode.Conflict, (await MergeAsync(host, ann, a, new { targetId = c })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await MergeAsync(host, ann, other, new { targetId = a })).StatusCode);
    }
}
