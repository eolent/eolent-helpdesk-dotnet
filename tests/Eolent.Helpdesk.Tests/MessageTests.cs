using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Files.Contracts;
using Eolent.Helpdesk.Application;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Helpdesk.Tests;

/// <summary>The conversation of a ticket over HTTP: answers, internal notes, the status they cause, and where the text goes.</summary>
public sealed class MessageTests
{
    private static readonly Guid Person = Guid.Parse("11111111-0000-4000-8000-0000000000aa");

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = HelpdeskHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        return (response, await HelpdeskHost.ReadAsync(response));
    }

    private static async Task<string> OpenAsync(HttpClient client)
    {
        var (response, json) = await PostAsync(client, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject = "Printer is on fire" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return json.GetProperty("id").GetGuid().ToString();
    }

    private static async Task<JsonElement> TicketAsync(HttpClient client, string id)
        => await HelpdeskHost.ReadAsync(await client.GetAsync("/api/v1/helpdesk/tickets/" + id));

    [Fact]
    [Trait("requirement", "AS5")]
    public async Task An_answer_written_before_another_message_arrived_is_refused_until_the_agent_has_seen_it()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var id = await OpenAsync(ann);
        var opened = (await TicketAsync(ann, id)).GetProperty("lastMessageAt").GetDateTimeOffset();
        var url = $"/api/v1/helpdesk/tickets/{id}/messages";
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/notes", new { body = "A colleague's note" })).Response.StatusCode);

        var (late, problem) = await PostAsync(ann, url, new { body = "My answer", seenUntil = opened.AddMilliseconds(-1) });
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Equal("Helpdesk.Messages.Collision", problem.GetProperty("code").GetString());

        var seen = (await TicketAsync(ann, id)).GetProperty("lastMessageAt").GetDateTimeOffset();
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, url, new { body = "My answer", seenUntil = seen })).Response.StatusCode);
        var cut = (await TicketAsync(ann, id)).GetProperty("lastMessageAt").GetDateTimeOffset();
        var millisecond = DateTimeOffset.FromUnixTimeMilliseconds(cut.ToUnixTimeMilliseconds());
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, url, new { body = "A browser's time", seenUntil = millisecond })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, url, new { body = "Without the check" })).Response.StatusCode);
    }

    [Fact]
    [Trait("requirement", "M1")]
    [Trait("requirement", "M2")]
    [Trait("requirement", "T2")]
    public async Task An_answer_is_a_public_message_that_moves_a_new_ticket_to_waiting_for_the_requester_and_is_read_back_in_order()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var id = await OpenAsync(ann);
        var before = (await TicketAsync(ann, id)).GetProperty("lastMessageAt").GetDateTimeOffset();

        var (reply, body) = await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "  Have you tried turning it off?  " });
        Assert.Equal(HttpStatusCode.Created, reply.StatusCode);
        Assert.Equal("public", body.GetProperty("visibility").GetString());
        Assert.Equal("out", body.GetProperty("direction").GetString());
        Assert.Equal("user", body.GetProperty("authorKind").GetString());
        Assert.Equal(HelpdeskHost.Ann, body.GetProperty("authorId").GetGuid());
        var (note, _) = await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/notes", new { body = "Requester is the CEO" });
        Assert.Equal(HttpStatusCode.Created, note.StatusCode);

        var ticket = await TicketAsync(ann, id);
        Assert.Equal("waitingForRequester", ticket.GetProperty("status").GetString());
        Assert.True(ticket.GetProperty("lastMessageAt").GetDateTimeOffset() >= before);
        var list = await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{id}/messages"));
        var items = list.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal("Have you tried turning it off?", items[0].GetProperty("body").GetString());
        Assert.Equal("internal", items[1].GetProperty("visibility").GetString());
        Assert.Equal("Requester is the CEO", items[1].GetProperty("body").GetString());
        var history = await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{id}/history"));
        Assert.Contains(history.GetProperty("items").EnumerateArray(), static c => c.GetProperty("field").GetString() == "status" && c.GetProperty("to").GetString() == "waitingForRequester");
    }

    [Fact]
    [Trait("requirement", "T2")]
    public async Task An_answer_may_name_the_status_and_an_answer_on_a_solved_ticket_leaves_it_solved()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var id = await OpenAsync(ann);

        var (solved, _) = await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "Fixed", status = "solved" });
        Assert.Equal(HttpStatusCode.Created, solved.StatusCode);
        var ticket = await TicketAsync(ann, id);
        Assert.Equal("solved", ticket.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.String, ticket.GetProperty("solvedAt").ValueKind);

        var (again, _) = await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "One more thing" });
        Assert.Equal(HttpStatusCode.Created, again.StatusCode);
        Assert.Equal("solved", (await TicketAsync(ann, id)).GetProperty("status").GetString());

        var (invalid, _) = await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "x", status = "closed" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
    }

    [Fact]
    [Trait("requirement", "M1")]
    public async Task A_note_never_changes_the_status_and_an_empty_or_huge_body_is_refused()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var id = await OpenAsync(ann);

        var (note, _) = await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/notes", new { body = "Internal", status = "solved" });
        Assert.Equal(HttpStatusCode.Created, note.StatusCode);
        Assert.Equal("new", (await TicketAsync(ann, id)).GetProperty("status").GetString());
        foreach (var path in new[] { "messages", "notes" })
        {
            var (empty, _) = await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/{path}", new { body = "   " });
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
            var (huge, _) = await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/{path}", new { body = new string('x', 100_001) });
            Assert.Equal(HttpStatusCode.BadRequest, huge.StatusCode);
        }

        var (missing, _) = await PostAsync(ann, $"/api/v1/helpdesk/tickets/{Guid.NewGuid()}/messages", new { body = "x" });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    [Trait("requirement", "M1")]
    public async Task Answering_needs_the_reply_permission_and_a_note_needs_the_update_permission()
    {
        await using var host = new HelpdeskHost();
        var id = await OpenAsync(host.Client(HelpdeskHost.Ann));
        var bob = host.Client(HelpdeskHost.Bob);

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(bob, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "x" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(bob, $"/api/v1/helpdesk/tickets/{id}/notes", new { body = "x" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync($"/api/v1/helpdesk/tickets/{id}/messages")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client(HelpdeskHost.Carol).GetAsync($"/api/v1/helpdesk/tickets/{id}/messages")).StatusCode);
    }

    [Fact]
    [Trait("requirement", "T2")]
    [Trait("requirement", "T7")]
    public async Task A_closed_ticket_takes_no_message_and_no_note()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var id = await OpenAsync(ann);
        await host.InScopeAsync(async sp =>
        {
            var tickets = sp.GetRequiredService<TicketService>();
            var ticket = await tickets.GetRequiredAsync(Guid.Parse(id), default);
            ticket.Status = "closed";
            await sp.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(default);
            return 0;
        });

        foreach (var path in new[] { "messages", "notes" })
        {
            var (response, _) = await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/{path}", new { body = "late" });
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        }
    }

    [Fact]
    [Trait("requirement", "M2")]
    [Trait("requirement", "M3")]
    public async Task The_text_is_a_file_of_the_message_and_is_in_no_event_or_audit_entry()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var id = await OpenAsync(ann);
        const string Marker = "zebra-needle-7731";

        var (_, answer) = await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "Public " + Marker });
        var (_, note) = await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/notes", new { body = "Private " + Marker });

        foreach (var (type, json) in await host.OutboxAsync())
        {
            Assert.DoesNotContain(Marker, json, StringComparison.Ordinal);
            Assert.DoesNotContain("Printer is on fire", json, StringComparison.Ordinal);
            Assert.False(string.IsNullOrEmpty(type));
        }

        var events = await host.OutboxAsync();
        var replied = Assert.Single(events, static e => e.Type == "helpdesk.ticket.replied");
        Assert.Contains(answer.GetProperty("id").GetGuid().ToString(), replied.Json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"out\"", replied.Json, StringComparison.Ordinal);

        // The text is stored as one file of each message in the files module, and the row holds only its id.
        foreach (var message in new[] { answer, note })
        {
            var count = await host.InScopeAsync(sp => sp.GetRequiredService<IRecordFiles>().CountAsync(new FileOwner(MessageBodies.OwnerType, message.GetProperty("id").GetGuid())));
            Assert.Equal(1, count);
        }
    }

    [Fact]
    [Trait("requirement", "M1")]
    public async Task A_note_publishes_no_reply_event_and_is_not_offered_to_the_timeline()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var id = await OpenAsync(ann);

        await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/notes", new { body = "Internal only" });

        Assert.DoesNotContain(await host.OutboxAsync(), static e => e.Type == "helpdesk.ticket.replied");
        var shown = await host.InScopeAsync(async sp => (await sp.GetRequiredService<MessageService>().ReadAsync(Guid.Parse(id), includeNotes: false, 10, null, default)).Items.Count);
        Assert.Equal(0, shown);
    }

    [Fact]
    [Trait("requirement", "M2")]
    public async Task The_conversation_is_paged_oldest_first_and_loses_no_message()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var id = await OpenAsync(ann);
        for (var index = 0; index < 5; index++)
        {
            await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/notes", new { body = "Note " + index });
        }

        var first = await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{id}/messages?limit=2"));
        var next = first.GetProperty("nextCursor").GetString();
        Assert.NotNull(next);
        var seen = first.GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("body").GetString()).ToList();
        while (next is not null)
        {
            var page = await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{id}/messages?limit=2&cursor=" + Uri.EscapeDataString(next)));
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("body").GetString()));
            next = page.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null : page.GetProperty("nextCursor").GetString();
        }

        Assert.Equal(["Note 0", "Note 1", "Note 2", "Note 3", "Note 4"], seen);
    }
}
