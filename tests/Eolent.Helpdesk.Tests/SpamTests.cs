using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Mail;

namespace Eolent.Helpdesk.Tests;

/// <summary>Spam: a ticket marked as spam is closed and leaves the lists, and its sender can be blocked (PRD T8, CH5).</summary>
public sealed class SpamTests
{
    private const string Spammer = "spammer@example.test";

    private static InboundMailMessage Mail(string id, string from)
        => new(id, new InboundMailAddress(from), [new InboundMailAddress(HelpdeskHost.Support)], "Cheap pills", DateTimeOffset.UtcNow, [], null, null, null, "Buy now.", null);

    private static async Task<HelpdeskHost> HostAsync()
    {
        var host = new HelpdeskHost();
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/helpdesk/support-addresses") { Content = HelpdeskHost.Json(new { address = HelpdeskHost.Support }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, (await host.Client(HelpdeskHost.Ann).SendAsync(request)).StatusCode);
        return host;
    }

    private static async Task<(string Id, string ETag)> OpenAsync(HelpdeskHost host, string from, string messageId)
    {
        await host.ReceiveAsync(Mail(messageId, from));
        var list = await HelpdeskHost.ReadAsync(await host.Client(HelpdeskHost.Ann).GetAsync("/api/v1/helpdesk/tickets?filter[status]=new"));
        var id = list.GetProperty("items").EnumerateArray().Last().GetProperty("id").GetString()!;
        var response = await host.Client(HelpdeskHost.Ann).GetAsync("/api/v1/helpdesk/tickets/" + id);
        return (id, response.Headers.ETag!.ToString());
    }

    private static Task<HttpResponseMessage> MarkAsync(HelpdeskHost host, string id, string? etag, string? json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/helpdesk/tickets/{id}/actions/mark-spam");
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        return host.Client(HelpdeskHost.Ann).SendAsync(request);
    }

    private static async Task<int> OpenTicketsAsync(HelpdeskHost host)
    {
        var total = 0;
        foreach (var status in new[] { "new", "open", "waitingForRequester", "closed" })
        {
            total += (await HelpdeskHost.ReadAsync(await host.Client(HelpdeskHost.Ann).GetAsync("/api/v1/helpdesk/tickets?filter[status]=" + status))).GetProperty("items").GetArrayLength();
        }

        return total;
    }

    [Fact]
    [Trait("requirement", "T8")]
    [Trait("requirement", "CH5")]
    public async Task A_ticket_marked_as_spam_is_closed_leaves_every_list_and_its_sender_is_blocked_when_asked()
    {
        await using var host = await HostAsync();
        var (id, etag) = await OpenAsync(host, Spammer, "<s1@x>");
        Assert.Equal(1, await OpenTicketsAsync(host));

        var marked = await MarkAsync(host, id, etag, """{"blockSender":true}""");
        Assert.Equal(HttpStatusCode.OK, marked.StatusCode);
        var body = await HelpdeskHost.ReadAsync(marked);
        Assert.True(body.GetProperty("senderBlocked").GetBoolean());
        Assert.Equal("closed", body.GetProperty("ticket").GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, body.GetProperty("ticket").GetProperty("closedAt").ValueKind);
        Assert.Equal(0, await OpenTicketsAsync(host));

        // The sender is blocked: a new mail is dropped and counted (CH5).
        await host.ReceiveAsync(Mail("<s2@x>", Spammer.ToUpperInvariant()));
        Assert.Equal(0, await OpenTicketsAsync(host));
        var list = await HelpdeskHost.ReadAsync(await host.Client(HelpdeskHost.Ann).GetAsync("/api/v1/helpdesk/blocked-senders"));
        Assert.Equal(Spammer, list.GetProperty("items")[0].GetProperty("address").GetString());
        Assert.Equal(1, list.GetProperty("items")[0].GetProperty("droppedCount").GetInt64());

        // A closed ticket takes no more changes, spam or not.
        var again = await MarkAsync(host, id, body.GetProperty("ticket").GetProperty("version").GetString() is { } v ? "\"" + v + "\"" : null, null);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    [Trait("requirement", "T8")]
    public async Task Without_the_flag_the_sender_stays_unblocked_and_a_precondition_and_a_permission_are_needed()
    {
        await using var host = await HostAsync();
        var (id, etag) = await OpenAsync(host, Spammer, "<s3@x>");

        Assert.Equal(HttpStatusCode.PreconditionRequired, (await MarkAsync(host, id, null, null)).StatusCode);
        var bob = host.Client(HelpdeskHost.Bob);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.PostAsync($"/api/v1/helpdesk/tickets/{id}/actions/mark-spam", null)).StatusCode);

        var marked = await HelpdeskHost.ReadAsync(await MarkAsync(host, id, etag, null));
        Assert.False(marked.GetProperty("senderBlocked").GetBoolean());
        var list = await HelpdeskHost.ReadAsync(await host.Client(HelpdeskHost.Ann).GetAsync("/api/v1/helpdesk/blocked-senders"));
        Assert.Equal(0, list.GetProperty("items").GetArrayLength());
    }

    [Fact]
    [Trait("requirement", "T8")]
    public async Task A_reply_to_a_spam_ticket_opens_nothing_even_when_the_sender_is_not_blocked()
    {
        await using var host = await HostAsync();
        var (id, etag) = await OpenAsync(host, Spammer, "<s4@x>");
        var token = await host.InScopeAsync(async sp => (await Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Eolent.Helpdesk.Application.TicketService>(sp).GetRequiredAsync(Guid.Parse(id), default)).Token);
        Assert.Equal(HttpStatusCode.OK, (await MarkAsync(host, id, etag, null)).StatusCode);

        await host.ReceiveAsync(new InboundMailMessage("<s5@x>", new InboundMailAddress(Spammer), [new InboundMailAddress(Eolent.Helpdesk.Application.TicketMail.ReplyAddress(HelpdeskHost.Support, token))], "Re: Cheap pills", DateTimeOffset.UtcNow, [], null, null, null, "More.", null));

        Assert.Equal(0, await OpenTicketsAsync(host));
    }
}
