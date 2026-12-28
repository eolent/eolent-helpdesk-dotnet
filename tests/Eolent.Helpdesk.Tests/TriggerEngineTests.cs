using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Helpdesk.Tests;

/// <summary>Triggers running after a change: order, conditions, chains and failures (PRD TR2).</summary>
public sealed class TriggerEngineTests
{
    private static readonly Guid Person = Guid.Parse("11111111-0000-4000-8000-0000000000bb");

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = body is null ? null : HelpdeskHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PatchAsync(HttpClient client, string url, string json)
    {
        var etag = (await client.GetAsync(url)).Headers.ETag!.ToString();
        using var request = new HttpRequestMessage(HttpMethod.Patch, url) { Content = new StringContent(json, Encoding.UTF8, "application/merge-patch+json") };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await client.SendAsync(request);
    }

    private static async Task TriggerAsync(HttpClient client, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/helpdesk/triggers") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }

    private static async Task<string> TicketAsync(HttpClient client, string subject)
    {
        var created = await PostAsync(client, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await HelpdeskHost.ReadAsync(created)).GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string url) => await HelpdeskHost.ReadAsync(await client.GetAsync(url));

    private static async Task<string[]> TagsAsync(HttpClient client, string ticket)
        => [.. (await GetAsync(client, $"/api/v1/helpdesk/tickets/{ticket}/tags")).GetProperty("items").EnumerateArray().Select(static t => t.GetString()!)];

    [Fact]
    [Trait("requirement", "TR2")]
    public async Task A_trigger_runs_after_a_ticket_is_created_in_order_and_its_changes_say_trigger()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        await TriggerAsync(ann, "{\"name\":\"Invoices\",\"event\":\"created\",\"sortOrder\":2,\"condition\":{\"subjectContains\":\"invoice\"},\"actions\":[{\"type\":\"setPriority\",\"value\":\"high\"},{\"type\":\"addTag\",\"label\":\"Billing\"},{\"type\":\"addNote\",\"text\":\"Check the contract.\"},{\"type\":\"setStatus\",\"value\":\"open\"}]}");
        await TriggerAsync(ann, "{\"name\":\"After\",\"event\":\"created\",\"sortOrder\":3,\"condition\":{\"tag\":[\"billing\"],\"priority\":[\"high\"]},\"actions\":[{\"type\":\"addTag\",\"label\":\"seen-by-after\"}]}");
        await TriggerAsync(ann, "{\"name\":\"Other\",\"event\":\"created\",\"sortOrder\":1,\"condition\":{\"subjectContains\":\"printer\"},\"actions\":[{\"type\":\"addTag\",\"label\":\"printers\"}]}");
        await TriggerAsync(ann, "{\"name\":\"Off\",\"event\":\"created\",\"enabled\":false,\"actions\":[{\"type\":\"addTag\",\"label\":\"never\"}]}");

        var ticket = await TicketAsync(ann, "Invoice 42 is wrong");
        var shown = await GetAsync(ann, "/api/v1/helpdesk/tickets/" + ticket);
        Assert.Equal("high", shown.GetProperty("priority").GetString());
        Assert.Equal("open", shown.GetProperty("status").GetString());
        Assert.Equal(["Billing", "seen-by-after"], await TagsAsync(ann, ticket));

        var history = (await GetAsync(ann, $"/api/v1/helpdesk/tickets/{ticket}/history")).GetProperty("items").EnumerateArray().Where(static c => c.GetProperty("source").GetString() == "trigger").ToList();
        Assert.Equal(["priority", "status"], history.Select(static c => c.GetProperty("field").GetString()).OrderBy(static f => f, StringComparer.Ordinal));
        Assert.All(history, static c => Assert.Equal(JsonValueKind.Null, c.GetProperty("by").ValueKind));
        Assert.All(history, static c => Assert.NotEqual(JsonValueKind.Null, c.GetProperty("triggerId").ValueKind));

        var messages = (await GetAsync(ann, $"/api/v1/helpdesk/tickets/{ticket}/messages")).GetProperty("items");
        var note = Assert.Single(messages.EnumerateArray());
        Assert.Equal("internal", note.GetProperty("visibility").GetString());
        Assert.Equal("system", note.GetProperty("authorKind").GetString());

        var plain = await TicketAsync(ann, "Printer jam");
        Assert.Equal(["printers"], await TagsAsync(ann, plain));
        Assert.Equal("normal", (await GetAsync(ann, "/api/v1/helpdesk/tickets/" + plain)).GetProperty("priority").GetString());
    }

    [Fact]
    [Trait("requirement", "TR2")]
    public async Task Triggers_fire_on_a_change_a_support_message_and_a_tag_and_what_they_change_fires_more_to_a_depth_of_three()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        await TriggerAsync(ann, "{\"name\":\"Raise\",\"event\":\"changed\",\"sortOrder\":1,\"condition\":{\"priority\":[\"normal\"]},\"actions\":[{\"type\":\"setPriority\",\"value\":\"high\"}]}");
        await TriggerAsync(ann, "{\"name\":\"Lower\",\"event\":\"changed\",\"sortOrder\":2,\"condition\":{\"priority\":[\"high\"]},\"actions\":[{\"type\":\"setPriority\",\"value\":\"normal\"}]}");
        await TriggerAsync(ann, "{\"name\":\"Answered\",\"event\":\"supportMessage\",\"actions\":[{\"type\":\"addTag\",\"label\":\"answered\"}]}");
        var ticket = await TicketAsync(ann, "Loop");
        var url = "/api/v1/helpdesk/tickets/" + ticket;

        // A change by a person fires Raise and then Lower (each changes the priority back), and their changes fire the two again: the runs go to a depth of three, the fifth is not made and the audit says so.
        var patched = await PatchAsync(ann, url, "{\"category\":\"question\"}");
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        Assert.Equal("question", (await HelpdeskHost.ReadAsync(patched)).GetProperty("category").GetString());
        var audit = string.Concat((await host.OutboxAsync()).Select(static m => m.Json));
        Assert.Contains("trigger-chain-stopped", audit, StringComparison.Ordinal);
        var changes = (await GetAsync(ann, $"/api/v1/helpdesk/tickets/{ticket}/history")).GetProperty("items").EnumerateArray().Count(static c => c.GetProperty("source").GetString() == "trigger" && c.GetProperty("field").GetString() == "priority");
        Assert.Equal(8, changes);

        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{ticket}/messages", new { body = "On it." })).StatusCode);
        Assert.Equal(["answered"], await TagsAsync(ann, ticket));
    }

    [Fact]
    [Trait("requirement", "TR2")]
    public async Task A_trigger_that_cannot_run_is_switched_off_and_audited_and_the_change_goes_on()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var team = (await HelpdeskHost.ReadAsync(await PostAsync(ann, "/api/v1/helpdesk/teams", new { name = "Billing" }))).GetProperty("id").GetString();
        // Dora is not a member of the team, so a ticket of the team cannot be given to her.
        await TriggerAsync(ann, "{\"name\":\"Broken\",\"event\":\"created\",\"sortOrder\":1,\"actions\":[{\"type\":\"setTeam\",\"teamId\":\"" + team + "\"},{\"type\":\"setAssignee\",\"userId\":\"" + HelpdeskHost.Dora + "\"}]}");
        await TriggerAsync(ann, "{\"name\":\"Fine\",\"event\":\"created\",\"sortOrder\":2,\"actions\":[{\"type\":\"addTag\",\"label\":\"ok\"}]}");

        var ticket = await TicketAsync(ann, "Anything");
        Assert.Equal(["ok"], await TagsAsync(ann, ticket));
        var triggers = (await GetAsync(ann, "/api/v1/helpdesk/triggers")).GetProperty("items").EnumerateArray().ToList();
        var broken = triggers.Single(static t => t.GetProperty("name").GetString() == "Broken");
        Assert.False(broken.GetProperty("enabled").GetBoolean());
        Assert.Equal("failed", broken.GetProperty("disabledReason").GetString());
        Assert.True(triggers.Single(static t => t.GetProperty("name").GetString() == "Fine").GetProperty("enabled").GetBoolean());
        var audit = string.Concat((await host.OutboxAsync()).Select(static m => m.Json));
        Assert.Contains("auto-disable", audit, StringComparison.Ordinal);

        // The first action ran before the second failed, and the audit says so.
        Assert.Equal(team, (await GetAsync(ann, "/api/v1/helpdesk/tickets/" + ticket)).GetProperty("teamId").GetString());
        Assert.Contains("applied-1-of-2", audit, StringComparison.Ordinal);

        // Switching it on again clears the reason.
        var on = await PatchAsync(ann, "/api/v1/helpdesk/triggers/" + broken.GetProperty("id").GetString(), "{\"enabled\":true}");
        Assert.Equal(JsonValueKind.Null, (await HelpdeskHost.ReadAsync(on)).GetProperty("disabledReason").ValueKind);
    }

    [Fact]
    [Trait("requirement", "AS2")]
    [Trait("requirement", "AS3")]
    public async Task A_rule_gives_an_unassigned_ticket_to_the_next_available_member_by_turns()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var team = (await HelpdeskHost.ReadAsync(await PostAsync(ann, "/api/v1/helpdesk/teams", new { name = "Billing" }))).GetProperty("id").GetString();
        foreach (var member in new[] { HelpdeskHost.Bob, HelpdeskHost.Carol, HelpdeskHost.Dora })
        {
            Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/teams/{team}/members", new { userId = member })).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(ann, $"/api/v1/helpdesk/teams/{team}/members/{HelpdeskHost.Dora}/actions/set-away", new { away = true })).StatusCode);
        await TriggerAsync(ann, "{\"name\":\"Turns\",\"event\":\"created\",\"sortOrder\":1,\"actions\":[{\"type\":\"assignNext\",\"teamId\":\"" + team + "\"}]}");

        var assignees = new List<string?>();
        for (var i = 0; i < 4; i++)
        {
            var ticket = await TicketAsync(ann, "Question " + i);
            assignees.Add((await GetAsync(ann, "/api/v1/helpdesk/tickets/" + ticket)).GetProperty("assigneeId").GetString());
        }

        // Dora is away: Bob and Carol take turns, and a person is never skipped or repeated before the other has had one.
        Assert.Equal(2, assignees.Distinct().Count());
        Assert.NotEqual(assignees[0], assignees[1]);
        Assert.Equal(assignees[0], assignees[2]);
        Assert.Equal(assignees[1], assignees[3]);
        Assert.DoesNotContain(HelpdeskHost.Dora.ToString(), assignees);
    }

    [Fact]
    [Trait("requirement", "SR1")]
    [Trait("requirement", "TR1")]
    public async Task A_rule_sends_a_saved_reply_as_a_public_answer_from_the_system_and_leaves_the_status_alone()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var reply = (await HelpdeskHost.ReadAsync(await PostAsync(ann, "/api/v1/helpdesk/saved-replies", new { name = "Thanks", crmTemplateId = Guid.NewGuid() }))).GetProperty("id").GetString();
        await TriggerAsync(ann, "{\"name\":\"Thank\",\"event\":\"created\",\"actions\":[{\"type\":\"sendSavedReply\",\"savedReplyId\":\"" + reply + "\"}]}");

        var ticket = await TicketAsync(ann, "Printer jam");
        var messages = (await GetAsync(ann, $"/api/v1/helpdesk/tickets/{ticket}/messages")).GetProperty("items");
        var sent = Assert.Single(messages.EnumerateArray());
        Assert.Equal("public", sent.GetProperty("visibility").GetString());
        Assert.Equal("system", sent.GetProperty("authorKind").GetString());
        Assert.StartsWith("Thanks, we got ticket", sent.GetProperty("body").GetString(), StringComparison.Ordinal);
        Assert.Equal("new", (await GetAsync(ann, "/api/v1/helpdesk/tickets/" + ticket)).GetProperty("status").GetString());
    }

    [Fact]
    [Trait("requirement", "TR1")]
    public async Task A_notify_rule_mails_each_user_or_team_member_alone_with_the_text_and_the_number_only()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var team = (await HelpdeskHost.ReadAsync(await PostAsync(ann, "/api/v1/helpdesk/teams", new { name = "Billing" }))).GetProperty("id").GetString();
        foreach (var member in new[] { HelpdeskHost.Bob, HelpdeskHost.Carol })
        {
            Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/teams/{team}/members", new { userId = member })).StatusCode);
        }

        await TriggerAsync(ann, "{\"name\":\"Tell\",\"event\":\"created\",\"actions\":[{\"type\":\"notify\",\"teamId\":\"" + team + "\",\"text\":\"New ticket in billing\"},{\"type\":\"notify\",\"userIds\":[\"" + HelpdeskHost.Dora + "\"],\"text\":\"For Dora\"}]}");
        var before = host.Mailed.Sent.Count;
        await TicketAsync(ann, "Secret invoice subject");

        var sent = host.Mailed.Sent.Skip(before).ToList();
        Assert.Equal(3, sent.Count);
        Assert.All(sent, static m => Assert.Single(m.To));
        Assert.Equal(3, sent.Select(static m => m.To[0]).Distinct().Count());
        Assert.All(sent, static m => Assert.DoesNotContain("Secret", m.Subject + m.Text, StringComparison.Ordinal));
        Assert.All(sent, static m => Assert.Contains("ticket #", m.Subject, StringComparison.Ordinal));
        Assert.Equal(2, sent.Count(static m => m.Text.StartsWith("New ticket in billing", StringComparison.Ordinal)));
    }

    [Fact]
    [Trait("requirement", "CH4")]
    public async Task A_notify_rule_never_mails_an_address_of_the_support_desk_and_mails_a_shared_address_once()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var deskAddress = HelpdeskHost.Dora.ToString("N")[..8] + "@example.test";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/helpdesk/support-addresses") { Content = HelpdeskHost.Json(new { address = deskAddress }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, (await ann.SendAsync(request)).StatusCode);
        await TriggerAsync(ann, "{\"name\":\"Tell\",\"event\":\"created\",\"actions\":[{\"type\":\"notify\",\"userIds\":[\"" + HelpdeskHost.Dora + "\",\"" + HelpdeskHost.Bob + "\",\"" + HelpdeskHost.Bob + "\"],\"text\":\"Hi\"}]}");
        var before = host.Mailed.Sent.Count;
        await TicketAsync(ann, "Printer jam");

        var sent = host.Mailed.Sent.Skip(before).ToList();
        Assert.Equal(HelpdeskHost.Bob.ToString("N")[..8] + "@example.test", Assert.Single(sent).To[0]);
    }

    [Fact]
    [Trait("requirement", "SR1")]
    public async Task A_template_that_comes_out_empty_skips_that_send_and_does_not_switch_the_rule_off()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var reply = (await HelpdeskHost.ReadAsync(await PostAsync(ann, "/api/v1/helpdesk/saved-replies", new { name = "Thanks", crmTemplateId = Guid.NewGuid() }))).GetProperty("id").GetString();
        host.Renderer.Text = "   ";
        await TriggerAsync(ann, "{\"name\":\"Thank\",\"event\":\"created\",\"actions\":[{\"type\":\"sendSavedReply\",\"savedReplyId\":\"" + reply + "\"}]}");

        var ticket = await TicketAsync(ann, "Spam");
        Assert.Empty((await GetAsync(ann, $"/api/v1/helpdesk/tickets/{ticket}/messages")).GetProperty("items").EnumerateArray());
        Assert.Empty(host.Mailed.Sent);
        Assert.True((await GetAsync(ann, "/api/v1/helpdesk/triggers")).GetProperty("items")[0].GetProperty("enabled").GetBoolean());
    }
}
