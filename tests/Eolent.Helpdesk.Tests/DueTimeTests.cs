using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Helpdesk.Application;

namespace Eolent.Helpdesk.Tests;

/// <summary>Due times, overdue tickets and the measured response and resolution times (PRD DU1, DU3, DU4, R4).</summary>
public sealed class DueTimeTests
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

    private static async Task<HttpResponseMessage> PatchAsync(HttpClient client, string id, string json)
    {
        var etag = (await client.GetAsync("/api/v1/helpdesk/tickets/" + id)).Headers.ETag!.ToString();
        var request = new HttpRequestMessage(HttpMethod.Patch, "/api/v1/helpdesk/tickets/" + id) { Content = new StringContent(json, Encoding.UTF8, "application/merge-patch+json") };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> TicketAsync(HttpClient client, string id) => await HelpdeskHost.ReadAsync(await client.GetAsync("/api/v1/helpdesk/tickets/" + id));

    private static async Task<List<string>> OverdueAsync(HttpClient client)
        => (await HelpdeskHost.ReadAsync(await client.GetAsync("/api/v1/helpdesk/tickets?filter[overdue]=true"))).GetProperty("items").EnumerateArray().Select(static t => t.GetProperty("id").GetString()!).ToList();

    private static string Ago(int hours) => DateTimeOffset.UtcNow.AddHours(-hours).ToString("O");

    [Fact]
    [Trait("requirement", "DU1")]
    public async Task Due_times_are_set_cleared_and_kept_in_the_history_like_other_changes()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var id = await OpenAsync(ann);
        var due = DateTimeOffset.UtcNow.AddHours(4).ToString("O");

        var patched = await PatchAsync(ann, id, $$"""{"firstResponseDueAt":"{{due}}","resolutionDueAt":"{{due}}"}""");
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        var ticket = await HelpdeskHost.ReadAsync(patched);
        Assert.Equal(DateTimeOffset.Parse(due, System.Globalization.CultureInfo.InvariantCulture), ticket.GetProperty("firstResponseDueAt").GetDateTimeOffset());
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(ann, id, """{"resolutionDueAt":null}""")).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await TicketAsync(ann, id)).GetProperty("resolutionDueAt").ValueKind);

        Assert.Equal(HttpStatusCode.BadRequest, (await PatchAsync(ann, id, """{"firstResponseDueAt":"tomorrow"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PatchAsync(ann, id, """{"firstResponseDueAt":"2030-01-01T10:00:00+02:00"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PatchAsync(ann, id, """{"firstResponseDueAt":"2030-01-01T10:00:00"}""")).StatusCode);

        var history = (await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{id}/history"))).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["firstResponseDue", "resolutionDue", "resolutionDue"], history.Select(static h => h.GetProperty("field").GetString()).Order().ToList());
        Assert.All(history, static h => Assert.Equal("user", h.GetProperty("source").GetString()));
    }

    [Fact]
    [Trait("requirement", "DU3")]
    public async Task A_ticket_past_a_due_time_that_is_not_met_is_overdue_until_answered_or_solved()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var late = await OpenAsync(ann);
        var fine = await OpenAsync(ann);
        var firstOnly = await OpenAsync(ann);
        var solved = await OpenAsync(ann);
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(ann, late, $$"""{"resolutionDueAt":"{{Ago(1)}}"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(ann, fine, $$"""{"resolutionDueAt":"{{DateTimeOffset.UtcNow.AddHours(3):O}}"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(ann, firstOnly, $$"""{"firstResponseDueAt":"{{Ago(1)}}"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(ann, solved, $$"""{"resolutionDueAt":"{{Ago(2)}}"}""")).StatusCode);

        Assert.Equal(new List<string> { firstOnly, late, solved }.Order().ToList(), (await OverdueAsync(ann)).Order().ToList());

        // An answer meets the first-response due time; solving a ticket takes it out.
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{firstOnly}/messages", new { body = "On it." })).StatusCode);
        var etag = (await ann.GetAsync("/api/v1/helpdesk/tickets/" + solved)).Headers.ETag!.ToString();
        var status = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/helpdesk/tickets/{solved}/actions/set-status") { Content = HelpdeskHost.Json(new { status = "solved" }) };
        status.Headers.TryAddWithoutValidation("If-Match", etag);
        Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(status)).StatusCode);

        Assert.Equal(new List<string> { late }, await OverdueAsync(ann));
        Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync("/api/v1/helpdesk/tickets?filter[overdue]=maybe")).StatusCode);
    }

    [Fact]
    [Trait("requirement", "DU4")]
    public async Task The_first_response_is_measured_once_and_the_resolution_at_the_last_move_to_solved()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var id = await OpenAsync(ann);
        var fresh = await TicketAsync(ann, id);
        Assert.Equal(JsonValueKind.Null, fresh.GetProperty("firstRespondedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, fresh.GetProperty("resolutionSeconds").ValueKind);

        // A note is not a response; the first public answer is.
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/notes", new { body = "Internal." })).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await TicketAsync(ann, id)).GetProperty("firstRespondedAt").ValueKind);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "One." })).StatusCode);
        var first = (await TicketAsync(ann, id)).GetProperty("firstRespondedAt").GetDateTimeOffset();
        Assert.True((await TicketAsync(ann, id)).GetProperty("firstResponseSeconds").GetInt64() >= 0);
        await Task.Delay(20);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "Two." })).StatusCode);
        Assert.Equal(first, (await TicketAsync(ann, id)).GetProperty("firstRespondedAt").GetDateTimeOffset());

        async Task SetAsync(string to)
        {
            var etag = (await ann.GetAsync("/api/v1/helpdesk/tickets/" + id)).Headers.ETag!.ToString();
            var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/helpdesk/tickets/{id}/actions/set-status") { Content = HelpdeskHost.Json(new { status = to }) };
            request.Headers.TryAddWithoutValidation("If-Match", etag);
            Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(request)).StatusCode);
        }

        await SetAsync("solved");
        var solvedAt = (await TicketAsync(ann, id)).GetProperty("solvedAt").GetDateTimeOffset();
        Assert.True((await TicketAsync(ann, id)).GetProperty("resolutionSeconds").GetInt64() >= 0);
        await SetAsync("open");
        Assert.Equal(JsonValueKind.Null, (await TicketAsync(ann, id)).GetProperty("resolutionSeconds").ValueKind);
        await SetAsync("solved");
        Assert.NotEqual(JsonValueKind.Null, (await TicketAsync(ann, id)).GetProperty("resolutionSeconds").ValueKind);
        Assert.True((await TicketAsync(ann, id)).GetProperty("solvedAt").GetDateTimeOffset() >= solvedAt);
    }

    [Fact]
    [Trait("requirement", "R4")]
    [Trait("requirement", "DU1")]
    public async Task A_service_level_provider_is_asked_after_each_change_and_its_due_times_are_stored_as_its_own_changes()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        host.ServiceLevel.Answer = (t, change) => change switch
        {
            ServiceLevelChanges.Created => new DueTimes(t.CreatedAt.AddHours(1), t.CreatedAt.AddHours(8)),
            ServiceLevelChanges.Priority => new DueTimes(null, t.CreatedAt.AddHours(2)),
            _ => null,
        };

        var id = await OpenAsync(ann);
        var ticket = await TicketAsync(ann, id);
        Assert.Equal(ticket.GetProperty("createdAt").GetDateTimeOffset().AddHours(1), ticket.GetProperty("firstResponseDueAt").GetDateTimeOffset());
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(ann, id, """{"priority":"urgent"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "Hello." })).StatusCode);

        Assert.Equal([ServiceLevelChanges.Created, ServiceLevelChanges.Priority, ServiceLevelChanges.Message], host.ServiceLevel.Asked);
        var after = await TicketAsync(ann, id);
        Assert.Equal(after.GetProperty("createdAt").GetDateTimeOffset().AddHours(2), after.GetProperty("resolutionDueAt").GetDateTimeOffset());
        var history = (await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{id}/history"))).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(3, history.Count(static h => h.GetProperty("source").GetString() == "serviceLevel"));
    }

    [Fact]
    [Trait("requirement", "DU1")]
    public async Task The_provider_has_the_last_word_in_the_same_patch_and_a_closed_ticket_is_never_overdue()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var providerTime = DateTimeOffset.UtcNow.AddDays(2);
        host.ServiceLevel.Answer = (_, change) => change == ServiceLevelChanges.Priority ? new DueTimes(null, providerTime) : null;
        var id = await OpenAsync(ann);

        var patched = await PatchAsync(ann, id, $$"""{"priority":"high","resolutionDueAt":"{{Ago(5)}}"}""");
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        Assert.Equal(providerTime, (await HelpdeskHost.ReadAsync(patched)).GetProperty("resolutionDueAt").GetDateTimeOffset());
        Assert.Empty(await OverdueAsync(ann));

        // A ticket that is closed (here by spam) with a due time in the past is out of the overdue list.
        host.ServiceLevel.Answer = null;
        var other = await OpenAsync(ann);
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(ann, other, $$"""{"resolutionDueAt":"{{Ago(5)}}"}""")).StatusCode);
        Assert.Equal(new List<string> { other }, await OverdueAsync(ann));
        var spam = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/helpdesk/tickets/{other}/actions/mark-spam");
        spam.Headers.TryAddWithoutValidation("If-Match", (await ann.GetAsync("/api/v1/helpdesk/tickets/" + other)).Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(spam)).StatusCode);
        Assert.Empty(await OverdueAsync(ann));
    }
}
