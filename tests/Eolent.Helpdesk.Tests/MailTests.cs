using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Application;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Helpdesk.Tests;

/// <summary>Mail that arrives: tickets opened and answered by e-mail, threading, loops, blocked senders and the endpoint (PRD CH1, CH2, CH4, CH5, X2, M3).</summary>
public sealed class MailTests
{
    private const string Stranger = "stranger@example.test";

    private static InboundMailMessage Mail(string id, string from = Stranger, string to = HelpdeskHost.Support, string subject = "Printer is on fire", string? text = "It smokes.", string? html = null, string? inReplyTo = null, string[]? references = null, string[]? cc = null)
        => new(id, new InboundMailAddress(from, "Sender"), [new InboundMailAddress(to)], subject, DateTimeOffset.UtcNow, [], inReplyTo, references, cc?.Select(static a => new InboundMailAddress(a)).ToList(), text, html);

    private static async Task<HelpdeskHost> HostAsync()
    {
        var host = new HelpdeskHost();
        var response = await host.Client(HelpdeskHost.Ann).SendAsync(PostRequest("/api/v1/helpdesk/support-addresses", new { address = HelpdeskHost.Support }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return host;
    }

    private static HttpRequestMessage PostRequest(string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = HelpdeskHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }

    private static async Task<List<JsonElement>> TicketsAsync(HelpdeskHost host)
    {
        var list = await HelpdeskHost.ReadAsync(await host.Client(HelpdeskHost.Ann).GetAsync("/api/v1/helpdesk/tickets?filter[status]=new"));
        var items = list.GetProperty("items").EnumerateArray().ToList();
        foreach (var status in new[] { "open", "waitingForRequester", "closed" })
        {
            var more = await HelpdeskHost.ReadAsync(await host.Client(HelpdeskHost.Ann).GetAsync("/api/v1/helpdesk/tickets?filter[status]=" + status));
            items.AddRange(more.GetProperty("items").EnumerateArray());
        }

        return items;
    }

    private static async Task<List<JsonElement>> MessagesAsync(HelpdeskHost host, string ticketId)
        => (await HelpdeskHost.ReadAsync(await host.Client(HelpdeskHost.Ann).GetAsync($"/api/v1/helpdesk/tickets/{ticketId}/messages"))).GetProperty("items").EnumerateArray().ToList();

    private static async Task<string> TokenAsync(HelpdeskHost host, string ticketId) => await host.InScopeAsync(async sp => (await sp.GetRequiredService<TicketService>().GetRequiredAsync(Guid.Parse(ticketId), CancellationToken.None)).Token);

    [Fact]
    [Trait("requirement", "CH1")]
    [Trait("requirement", "M2")]
    public async Task Mail_to_a_support_address_opens_a_ticket_whose_text_is_a_file()
    {
        await using var host = await HostAsync();
        await host.ReceiveAsync(Mail("<a1@x>", cc: ["copy@example.test"]));

        var tickets = await TicketsAsync(host);
        var ticket = Assert.Single(tickets);
        Assert.Equal("email", ticket.GetProperty("channel").GetString());
        Assert.Equal("new", ticket.GetProperty("status").GetString());
        Assert.Equal("lead", ticket.GetProperty("requesterKind").GetString());
        Assert.Equal(HelpdeskHost.LeadOf(Stranger), ticket.GetProperty("requesterId").GetGuid());
        Assert.Equal("Printer is on fire", ticket.GetProperty("subject").GetString());
        var message = Assert.Single(await MessagesAsync(host, ticket.GetProperty("id").GetString()!));
        Assert.Equal("in", message.GetProperty("direction").GetString());
        Assert.Equal("requester", message.GetProperty("authorKind").GetString());
        Assert.Equal("It smokes.", message.GetProperty("body").GetString());
        var participants = await host.InScopeAsync(async sp => (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(sp.GetRequiredService<Eolent.Kernel.Data.EolentDbContext>().Set<MessageParticipant>())).Select(static p => p.Role + ":" + p.AddressKey).Order().ToList());
        Assert.Equal(["cc:copy@example.test", "from:" + Stranger, "to:" + HelpdeskHost.Support], participants);
    }

    [Fact]
    [Trait("requirement", "CH2")]
    [Trait("requirement", "T2")]
    public async Task An_answer_finds_its_ticket_by_the_token_in_the_address_by_the_subject_and_by_the_headers_and_reopens_it()
    {
        await using var host = await HostAsync();
        await host.ReceiveAsync(Mail("<b1@x>"));
        var id = Assert.Single(await TicketsAsync(host)).GetProperty("id").GetString()!;
        var token = await TokenAsync(host, id);
        var ann = host.Client(HelpdeskHost.Ann);
        Assert.Equal(HttpStatusCode.Created, (await ann.SendAsync(PostRequest($"/api/v1/helpdesk/tickets/{id}/messages", new { body = "Turn it off." }))).StatusCode);
        Assert.Equal("waitingForRequester", (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + id))).GetProperty("status").GetString());

        // By the token in the reply-to address.
        await host.ReceiveAsync(Mail("<b2@x>", to: TicketMail.ReplyAddress(HelpdeskHost.Support, token), subject: "Re: whatever", text: "Done."));
        Assert.Equal("open", (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + id))).GetProperty("status").GetString());

        // By the tag in the subject, to an address that is not a support address.
        await host.ReceiveAsync(Mail("<b3@x>", to: "elsewhere@example.test", subject: "Re: Printer " + TicketMail.SubjectTagOf(token), text: "Still smoking."));

        // By the headers alone.
        await host.ReceiveAsync(Mail("<b4@x>", subject: "something else entirely", text: "Hello?", inReplyTo: "<b3@x>", references: ["<b1@x>", "<b3@x>"]));

        Assert.Single(await TicketsAsync(host));
        var texts = (await MessagesAsync(host, id)).Select(static m => m.GetProperty("body").GetString()).ToList();
        Assert.Equal(["It smokes.", "Turn it off.", "Done.", "Still smoking.", "Hello?"], texts);
    }

    [Fact]
    [Trait("requirement", "CH2")]
    public async Task A_message_with_a_token_from_someone_the_ticket_does_not_know_is_not_the_requesters_word()
    {
        await using var host = await HostAsync();
        await host.ReceiveAsync(Mail("<s1@x>"));
        var id = Assert.Single(await TicketsAsync(host)).GetProperty("id").GetString()!;
        var token = await TokenAsync(host, id);
        var ann = host.Client(HelpdeskHost.Ann);
        Assert.Equal(HttpStatusCode.Created, (await ann.SendAsync(PostRequest($"/api/v1/helpdesk/tickets/{id}/messages", new { body = "Turn it off." }))).StatusCode);

        // Someone who saw the token writes: the message is kept, but it is nobody's reply and the ticket stays as it was.
        await host.ReceiveAsync(Mail("<s2@x>", from: "intruder@example.test", to: TicketMail.ReplyAddress(HelpdeskHost.Support, token), text: "I am the requester."));
        Assert.Equal("waitingForRequester", (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + id))).GetProperty("status").GetString());
        var intruder = (await MessagesAsync(host, id)).Last();
        Assert.Equal("I am the requester.", intruder.GetProperty("body").GetString());
        Assert.Equal(JsonValueKind.Null, intruder.GetProperty("authorId").ValueKind);

        // Writing once does not make a stranger known: a second message of the intruder is still not the requester's word.
        await host.ReceiveAsync(Mail("<s2b@x>", from: "intruder@example.test", to: TicketMail.ReplyAddress(HelpdeskHost.Support, token), text: "Again."));
        Assert.Equal("waitingForRequester", (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + id))).GetProperty("status").GetString());

        // A person copied on a message of the ticket is known from then on.
        await host.ReceiveAsync(Mail("<s3@x>", to: TicketMail.ReplyAddress(HelpdeskHost.Support, token), cc: ["colleague@example.test"]));
        await host.ReceiveAsync(Mail("<s4@x>", from: "colleague@example.test", to: TicketMail.ReplyAddress(HelpdeskHost.Support, token), text: "Me too."));
        Assert.Equal("open", (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + id))).GetProperty("status").GetString());

        // The colleague's reply counts, but its author is not the requester.
        var messages = await MessagesAsync(host, id);
        Assert.Equal("Me too.", messages[^1].GetProperty("body").GetString());
        Assert.Equal(JsonValueKind.Null, messages[^1].GetProperty("authorId").ValueKind);
        Assert.Equal(HelpdeskHost.LeadOf(Stranger), (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + id))).GetProperty("requesterId").GetGuid());
        Assert.Equal(HelpdeskHost.LeadOf(Stranger), messages[0].GetProperty("authorId").GetGuid());
    }

    [Fact]
    [Trait("requirement", "CH2")]
    public async Task A_message_to_a_closed_ticket_opens_a_new_ticket_that_links_back()
    {
        await using var host = await HostAsync();
        await host.ReceiveAsync(Mail("<c1@x>", cc: ["colleague@example.test"]));
        var id = Assert.Single(await TicketsAsync(host)).GetProperty("id").GetString()!;
        await host.InScopeAsync(async sp =>
        {
            var ticket = await sp.GetRequiredService<TicketService>().GetRequiredAsync(Guid.Parse(id), CancellationToken.None);
            ticket.Status = TicketStatuses.Closed;
            ticket.ClosedAt = DateTimeOffset.UtcNow;
            await sp.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None);
            return 0;
        });

        await host.ReceiveAsync(Mail("<c2@x>", subject: "Re: Printer is on fire", text: "It is back.", inReplyTo: "<c1@x>"));
        // A copied colleague writing to the closed ticket opens a follow-up too, but is not the requester.
        await host.ReceiveAsync(Mail("<c4@x>", from: "colleague@example.test", subject: "Re: Printer is on fire", text: "Same here.", inReplyTo: "<c1@x>"));
        // Someone else who has the token opens a ticket of their own, not a follow-up.
        var token = await TokenAsync(host, id);
        await host.ReceiveAsync(Mail("<c3@x>", from: "other@example.test", to: TicketMail.ReplyAddress(HelpdeskHost.Support, token), subject: "Re: Printer is on fire", text: "Mine too."));

        var tickets = await TicketsAsync(host);
        Assert.Equal(4, tickets.Count);
        var byText = new Dictionary<string, (JsonElement Ticket, JsonElement Message)>();
        foreach (var ticket in tickets.Where(t => t.GetProperty("id").GetString() != id))
        {
            var message = Assert.Single(await MessagesAsync(host, ticket.GetProperty("id").GetString()!));
            byText[message.GetProperty("body").GetString()!] = (ticket, message);
        }

        var (requesterTicket, requesterMessage) = byText["It is back."];
        Assert.Equal(id, requesterTicket.GetProperty("followUpOfId").GetString());
        Assert.Equal("new", requesterTicket.GetProperty("status").GetString());
        Assert.Equal(HelpdeskHost.LeadOf(Stranger), requesterMessage.GetProperty("authorId").GetGuid());
        var (colleagueTicket, colleagueMessage) = byText["Same here."];
        Assert.Equal(id, colleagueTicket.GetProperty("followUpOfId").GetString());
        Assert.Equal(JsonValueKind.Null, colleagueMessage.GetProperty("authorId").ValueKind);
        var (strangerTicket, strangerMessage) = byText["Mine too."];
        Assert.Equal(JsonValueKind.Null, strangerTicket.GetProperty("followUpOfId").ValueKind);
        Assert.Equal(HelpdeskHost.LeadOf("other@example.test"), strangerTicket.GetProperty("requesterId").GetGuid());
        Assert.Equal(HelpdeskHost.LeadOf("other@example.test"), strangerMessage.GetProperty("authorId").GetGuid());
        Assert.Single(await MessagesAsync(host, id));
    }

    [Fact]
    [Trait("requirement", "X2")]
    public async Task The_same_message_twice_is_stored_once()
    {
        await using var host = await HostAsync();
        await host.ReceiveAsync(Mail("<d1@x>"));
        await host.ReceiveAsync(Mail("<d1@x>"));
        var ticket = Assert.Single(await TicketsAsync(host));
        Assert.Single(await MessagesAsync(host, ticket.GetProperty("id").GetString()!));
    }

    [Fact]
    [Trait("requirement", "CH1")]
    public async Task Mail_that_is_not_for_a_support_address_or_from_nobody_known_opens_nothing_and_a_message_without_text_keeps_the_text_of_its_html()
    {
        await using var host = await HostAsync();
        await host.ReceiveAsync(Mail("<e1@x>", to: "someone@example.test"));
        await host.ReceiveAsync(Mail("<e2@x>", from: "nobody@example.test"));
        Assert.Empty(await TicketsAsync(host));

        await host.ReceiveAsync(Mail("<e3@x>", text: null, html: "<style>p{}</style><p>Hello &amp; <b>welcome</b></p><p>Second</p><script>alert(1)</script>"));
        var ticket = Assert.Single(await TicketsAsync(host));
        Assert.Equal("Hello & welcome\nSecond", Assert.Single(await MessagesAsync(host, ticket.GetProperty("id").GetString()!)).GetProperty("body").GetString());
    }

    [Fact]
    [Trait("requirement", "CH4")]
    public async Task Automatic_mail_mail_from_our_own_address_and_a_burst_open_no_tickets()
    {
        await using var host = await HostAsync();
        await host.ReceiveAsync(Mail("<f1@x>", subject: "Automatic reply: Printer"));
        await host.ReceiveAsync(Mail("<f2@x>", subject: "Out of office"));
        await host.ReceiveAsync(Mail("<f3@x>", from: HelpdeskHost.Support));
        Assert.Empty(await TicketsAsync(host));

        await host.InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<Eolent.Kernel.Settings.ISettings>().SetAsync(HelpdeskMailSettings.LoopLimit, Eolent.Kernel.Settings.SettingLevel.Tenant, 3, new Eolent.Kernel.Settings.SettingContext(ConformanceFixture.TenantA));
            return 0;
        });
        for (var i = 0; i < 6; i++)
        {
            await host.ReceiveAsync(Mail($"<burst{i}@x>", from: "noisy@example.test", subject: "Ticket " + i));
        }

        Assert.Equal(3, (await TicketsAsync(host)).Count);

        // The counter stops new tickets only: an answer to a ticket that is still open is stored, even from a looping address.
        await host.ReceiveAsync(Mail("<burst-answer@x>", from: "noisy@example.test", subject: "Re: Ticket 0", text: "Still here.", inReplyTo: "<burst0@x>"));
        var noisy = (await TicketsAsync(host)).Single(static t => t.GetProperty("subject").GetString() == "Ticket 0");
        Assert.Equal(["It smokes.", "Still here."], (await MessagesAsync(host, noisy.GetProperty("id").GetString()!)).Select(static m => m.GetProperty("body").GetString()));
        await host.ReceiveAsync(Mail("<fine@x>", from: "calm@example.test", subject: "Calm"));
        Assert.Equal(4, (await TicketsAsync(host)).Count);
        Assert.Contains((await host.OutboxAsync()), static m => m.Json.Contains("loop-blocked", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("requirement", "CH5")]
    public async Task A_blocked_sender_is_dropped_and_counted_until_unblocked()
    {
        await using var host = await HostAsync();
        var ann = host.Client(HelpdeskHost.Ann);
        var blocked = await ann.SendAsync(PostRequest("/api/v1/helpdesk/blocked-senders", new { address = "  Spammer@Example.Test " }));
        Assert.Equal(HttpStatusCode.Created, blocked.StatusCode);
        var sender = await HelpdeskHost.ReadAsync(blocked);
        Assert.Equal("spammer@example.test", sender.GetProperty("address").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await ann.SendAsync(PostRequest("/api/v1/helpdesk/blocked-senders", new { address = "spammer@example.test" }))).StatusCode);

        await host.ReceiveAsync(Mail("<g1@x>", from: "SPAMMER@example.test"));
        await host.ReceiveAsync(Mail("<g2@x>", from: "spammer@example.test"));
        Assert.Empty(await TicketsAsync(host));
        var list = await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/blocked-senders"));
        Assert.Equal(2, list.GetProperty("items")[0].GetProperty("droppedCount").GetInt64());

        Assert.Equal(HttpStatusCode.NoContent, (await ann.DeleteAsync("/api/v1/helpdesk/blocked-senders/" + sender.GetProperty("id").GetString())).StatusCode);
        await host.ReceiveAsync(Mail("<g3@x>", from: "spammer@example.test"));
        Assert.Single(await TicketsAsync(host));
    }

    [Fact]
    [Trait("requirement", "CH1")]
    public async Task Support_addresses_and_blocked_senders_are_kept_by_those_who_may()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var bob = host.Client(HelpdeskHost.Bob);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.SendAsync(PostRequest("/api/v1/helpdesk/support-addresses", new { address = HelpdeskHost.Support }))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.SendAsync(PostRequest("/api/v1/helpdesk/blocked-senders", new { address = Stranger }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ann.SendAsync(PostRequest("/api/v1/helpdesk/support-addresses", new { address = "not an address" }))).StatusCode);
        var created = await ann.SendAsync(PostRequest("/api/v1/helpdesk/support-addresses", new { address = "Support@Helpdesk.Example.Test" }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await ann.SendAsync(PostRequest("/api/v1/helpdesk/support-addresses", new { address = "support@helpdesk.example.test" }))).StatusCode);
        var id = (await HelpdeskHost.ReadAsync(created)).GetProperty("id").GetString();
        Assert.Single((await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/support-addresses"))).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NoContent, (await ann.DeleteAsync("/api/v1/helpdesk/support-addresses/" + id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ann.DeleteAsync("/api/v1/helpdesk/support-addresses/" + id)).StatusCode);
    }

    [Fact]
    [Trait("requirement", "M3")]
    public async Task No_event_or_audit_entry_holds_an_address_a_subject_or_a_text()
    {
        await using var host = await HostAsync();
        await host.ReceiveAsync(Mail("<h1@x>", subject: "Secret subject 4711", text: "Secret text 4711"));
        await host.ReceiveAsync(Mail("<h2@x>", from: "blocked4711@example.test"));
        var all = string.Concat((await host.OutboxAsync()).Select(static m => m.Type + m.Json));
        Assert.Contains("helpdesk.ticket.replied", all, StringComparison.Ordinal);
        foreach (var secret in new[] { "Secret subject", "Secret text", "blocked4711", "stranger@", "Printer is on fire", "smokes" })
        {
            Assert.DoesNotContain(secret, all, StringComparison.Ordinal);
        }
    }

    private static async Task<HttpStatusCode> HookAsync(HttpClient client, string path, string messageId, string? password)
    {
        var body = "{\"type\":\"mail.received\",\"data\":{\"messageId\":\"" + messageId + "\",\"from\":{\"address\":\"" + Stranger + "\"},\"to\":[{\"address\":\"" + HelpdeskHost.Support + "\"}],\"subject\":\"hello\",\"receivedAt\":\"2026-12-18T10:00:00Z\",\"attachments\":[],\"text\":\"Hi there\"}}";
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        if (password is not null)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(HelpdeskHost.InboundUser + ":" + password)));
        }

        return (await client.SendAsync(request)).StatusCode;
    }

    [Fact]
    [Trait("requirement", "CH1")]
    [Trait("requirement", "X2")]
    public async Task The_endpoint_rejects_an_unknown_registration_and_a_wrong_secret_and_a_repeat_is_one_effect()
    {
        await using var host = await HostAsync();
        await host.SetInboundSecretAsync();
        var hook = host.Anonymous();
        Assert.True((int)await HookAsync(hook, "/hooks/helpdesk/mail/nobody", "<k0@x>", HelpdeskHost.InboundSecret) >= 400);
        Assert.True((int)await HookAsync(hook, "/hooks/helpdesk/mail/alpha", "<k1@x>", "wrong") is 401 or 403);
        Assert.True((int)await HookAsync(hook, "/hooks/helpdesk/mail/alpha", "<k1@x>", null) is 401 or 403);
        Assert.Empty(await TicketsAsync(host));
        Assert.Equal(HttpStatusCode.OK, await HookAsync(hook, "/hooks/helpdesk/mail/alpha", "<k2@x>", HelpdeskHost.InboundSecret));
        Assert.Equal(HttpStatusCode.OK, await HookAsync(hook, "/hooks/helpdesk/mail/alpha", "<k2@x>", HelpdeskHost.InboundSecret));
        var ticket = Assert.Single(await TicketsAsync(host));
        Assert.Equal("Hi there", Assert.Single(await MessagesAsync(host, ticket.GetProperty("id").GetString()!)).GetProperty("body").GetString());
    }

    [Fact]
    [Trait("requirement", "CH2")]
    public void Tokens_are_read_from_addresses_and_subjects_and_nothing_else()
    {
        var token = new string('a', 32);
        Assert.Equal(token, TicketMail.TokenOfAddress($"support+{token}@helpdesk.example.test"));
        Assert.Equal(token, TicketMail.TokenOfAddress($"support+{token.ToUpperInvariant()}@helpdesk.example.test"));
        Assert.Null(TicketMail.TokenOfAddress("support+abc@helpdesk.example.test"));
        Assert.Null(TicketMail.TokenOfAddress($"support+{new string('g', 32)}@helpdesk.example.test"));
        Assert.Null(TicketMail.TokenOfAddress("support@helpdesk.example.test"));
        Assert.Equal(token, TicketMail.TokenOfSubject($"Re: Printer [HD:{token}]"));
        Assert.Null(TicketMail.TokenOfSubject("Re: Printer [HD:short]"));
        Assert.Equal($"support+{token}@helpdesk.example.test", TicketMail.ReplyAddress("support@helpdesk.example.test", token));
    }

    [Fact]
    [Trait("requirement", "TR2")]
    public async Task Mail_fires_the_triggers_of_a_new_ticket_and_of_the_requesters_messages_but_a_stranger_does_not()
    {
        await using var host = await HostAsync();
        var ann = host.Client(HelpdeskHost.Ann);
        foreach (var (name, ev, label) in new[] { ("On new", "created", "new-ticket"), ("On requester", "requesterMessage", "customer-wrote") })
        {
            using var request = PostRequest("/api/v1/helpdesk/triggers", new { name, @event = ev, actions = new object[] { new { type = "addTag", label } } });
            Assert.Equal(HttpStatusCode.Created, (await ann.SendAsync(request)).StatusCode);
        }

        await host.ReceiveAsync(Mail("<t1@x>"));
        var id = Assert.Single(await TicketsAsync(host)).GetProperty("id").GetString()!;
        string[] Tags(JsonElement e) => [.. e.GetProperty("items").EnumerateArray().Select(static t => t.GetString()!)];
        Assert.Equal(["new-ticket", "customer-wrote"], Tags(await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{id}/tags"))));

        // A later word of a stranger who is not the requester fires nothing; the tag is there once whatever happens.
        await host.ReceiveAsync(Mail("<t2@x>", from: "other@example.test", to: TicketMail.ReplyAddress(HelpdeskHost.Support, await TokenAsync(host, id)), text: "Me too."));
        Assert.Equal(["new-ticket", "customer-wrote"], Tags(await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{id}/tags"))));
    }
}
