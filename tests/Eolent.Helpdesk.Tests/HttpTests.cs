using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Helpdesk.Tests;

/// <summary>The ticket and option operations over HTTP.</summary>
public sealed class HttpTests
{
    private static readonly Guid Person = Guid.Parse("11111111-0000-4000-8000-0000000000aa");

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object body, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = HelpdeskHost.Json(body) };
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        return (response, await HelpdeskHost.ReadAsync(response));
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, string? etag, string json, string type = "application/json")
    {
        using var request = new HttpRequestMessage(method, url) { Content = new StringContent(json, Encoding.UTF8, type) };
        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        return await client.SendAsync(request);
    }

    private static async Task<(string Id, string Etag, JsonElement Body)> OpenAsync(HttpClient client, object? body = null)
    {
        var (response, json) = await PostAsync(client, "/api/v1/helpdesk/tickets", body ?? new { requesterKind = "person", requesterId = Person, subject = "Printer is on fire" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (json.GetProperty("id").GetGuid().ToString(), response.Headers.ETag!.ToString(), json);
    }

    [Fact]
    [Trait("requirement", "T1")]
    public async Task A_ticket_needs_a_requester_and_a_subject_and_starts_new_with_normal_priority_and_the_next_number()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var (noSubject, _) = await PostAsync(ann, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person });
        Assert.Equal(HttpStatusCode.BadRequest, noSubject.StatusCode);
        var (badKind, _) = await PostAsync(ann, "/api/v1/helpdesk/tickets", new { requesterKind = "robot", requesterId = Person, subject = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, badKind.StatusCode);
        var (tooLong, _) = await PostAsync(ann, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject = new string('x', 256) });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);

        var first = await OpenAsync(ann);
        var second = await OpenAsync(ann, new { requesterKind = "user", requesterId = HelpdeskHost.Bob, subject = "Second", priority = "urgent", category = "problem" });

        Assert.Equal(1, first.Body.GetProperty("number").GetInt64());
        Assert.Equal(2, second.Body.GetProperty("number").GetInt64());
        Assert.Equal("new", first.Body.GetProperty("status").GetString());
        Assert.Equal("normal", first.Body.GetProperty("priority").GetString());
        Assert.Equal("agent", first.Body.GetProperty("channel").GetString());
        Assert.Equal("urgent", second.Body.GetProperty("priority").GetString());
        Assert.Equal("problem", second.Body.GetProperty("category").GetString());
        var read = await ann.GetAsync("/api/v1/helpdesk/tickets/" + first.Id);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
    }

    [Fact]
    [Trait("requirement", "T1")]
    [Trait("requirement", "X2")]
    public async Task The_same_idempotency_key_opens_one_ticket()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var key = Guid.NewGuid().ToString();
        var body = new { requesterKind = "person", requesterId = Person, subject = "Once" };

        var (one, first) = await PostAsync(ann, "/api/v1/helpdesk/tickets", body, key);
        var (two, second) = await PostAsync(ann, "/api/v1/helpdesk/tickets", body, key);

        Assert.Equal(HttpStatusCode.Created, one.StatusCode);
        Assert.Equal(first.GetProperty("id").GetGuid(), second.GetProperty("id").GetGuid());
        Assert.True(two.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK);
        var list = await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets"));
        Assert.Single(list.GetProperty("items").EnumerateArray());
    }

    [Fact]
    [Trait("requirement", "T1")]
    public async Task A_category_must_be_an_active_value_of_the_list_and_an_assignee_an_active_user()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var (unknown, _) = await PostAsync(ann, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject = "x", category = "weather" });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        var (ghost, _) = await PostAsync(ann, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject = "x", assigneeId = HelpdeskHost.Ghost });
        Assert.Equal(HttpStatusCode.BadRequest, ghost.StatusCode);
        var (ghostRequester, _) = await PostAsync(ann, "/api/v1/helpdesk/tickets", new { requesterKind = "user", requesterId = HelpdeskHost.Ghost, subject = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, ghostRequester.StatusCode);
    }

    [Fact]
    [Trait("requirement", "T2")]
    public async Task An_agent_moves_a_ticket_between_open_waiting_and_solved_but_never_to_new_or_closed()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var (id, etag, _) = await OpenAsync(ann);
        var url = $"/api/v1/helpdesk/tickets/{id}/actions/set-status";

        var open = await SendAsync(ann, HttpMethod.Post, url, etag, """{"status":"open"}""");
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);
        etag = open.Headers.ETag!.ToString();
        var waiting = await SendAsync(ann, HttpMethod.Post, url, etag, """{"status":"waitingForThirdParty"}""");
        Assert.Equal(HttpStatusCode.OK, waiting.StatusCode);
        etag = waiting.Headers.ETag!.ToString();
        foreach (var refused in new[] { "new", "closed", "sleeping" })
        {
            var response = await SendAsync(ann, HttpMethod.Post, url, etag, $$"""{"status":"{{refused}}"}""");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        }

        var solved = await SendAsync(ann, HttpMethod.Post, url, etag, """{"status":"solved"}""");
        Assert.Equal(HttpStatusCode.OK, solved.StatusCode);
        var body = await HelpdeskHost.ReadAsync(solved);
        Assert.Equal("solved", body.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, body.GetProperty("solvedAt").ValueKind);
        var reopened = await SendAsync(ann, HttpMethod.Post, url, solved.Headers.ETag!.ToString(), """{"status":"open"}""");
        Assert.Equal(HttpStatusCode.OK, reopened.StatusCode);
    }

    [Fact]
    [Trait("requirement", "T4")]
    [Trait("requirement", "X1")]
    public async Task Priority_category_assignee_and_company_change_by_patch_and_every_change_is_kept()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var (id, etag, _) = await OpenAsync(ann);
        var url = "/api/v1/helpdesk/tickets/" + id;

        var missing = await SendAsync(ann, HttpMethod.Patch, url, null, """{"priority":"high"}""", "application/merge-patch+json");
        Assert.Equal((HttpStatusCode)428, missing.StatusCode);
        var company = Guid.NewGuid();
        var patched = await SendAsync(ann, HttpMethod.Patch, url, etag, $$"""{"priority":"high","category":"request","assigneeId":"{{HelpdeskHost.Bob}}","companyId":"{{company}}"}""", "application/merge-patch+json");
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        var body = await HelpdeskHost.ReadAsync(patched);
        Assert.Equal("high", body.GetProperty("priority").GetString());
        Assert.Equal(HelpdeskHost.Bob, body.GetProperty("assigneeId").GetGuid());
        foreach (var immutable in new[] { """{"requesterId":"11111111-0000-4000-8000-0000000000bb"}""", """{"channel":"api"}""", """{"status":"closed"}""", """{"number":99}""" })
        {
            var refused = await SendAsync(ann, HttpMethod.Patch, url, patched.Headers.ETag!.ToString(), immutable, "application/merge-patch+json");
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        var stale = await SendAsync(ann, HttpMethod.Patch, url, etag, """{"priority":"low"}""", "application/merge-patch+json");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);

        var cleared = await SendAsync(ann, HttpMethod.Patch, url, patched.Headers.ETag!.ToString(), """{"assigneeId":null,"category":null}""", "application/merge-patch+json");
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        var history = await HelpdeskHost.ReadAsync(await ann.GetAsync(url + "/history"));
        var fields = history.GetProperty("items").EnumerateArray().Select(static c => c.GetProperty("field").GetString() + ":" + c.GetProperty("to").GetString()).ToList();
        Assert.Contains("priority:high", fields);
        Assert.Contains("assignee:" + HelpdeskHost.Bob, fields);
        Assert.Contains("category:request", fields);
        Assert.Contains("company:" + company, fields);
        Assert.Contains("assignee:", fields);
    }

    [Fact]
    [Trait("requirement", "T1")]
    public async Task The_list_filters_by_status_assignee_priority_and_requester_and_leaves_closed_tickets_out()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        await OpenAsync(ann, new { requesterKind = "person", requesterId = Person, subject = "A", priority = "high", assigneeId = HelpdeskHost.Bob });
        var other = Guid.NewGuid();
        await OpenAsync(ann, new { requesterKind = "person", requesterId = other, subject = "B" });
        var (id, etag, _) = await OpenAsync(ann, new { requesterKind = "person", requesterId = Person, subject = "C" });
        await SendAsync(ann, HttpMethod.Post, $"/api/v1/helpdesk/tickets/{id}/actions/set-status", etag, """{"status":"solved"}""");

        async Task<int> CountAsync(string query)
        {
            var list = await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets" + query));
            return list.GetProperty("items").GetArrayLength();
        }

        Assert.Equal(3, await CountAsync(string.Empty));
        Assert.Equal(1, await CountAsync("?filter[status]=solved"));
        Assert.Equal(1, await CountAsync("?filter[priority]=high"));
        Assert.Equal(1, await CountAsync("?filter[assignee]=" + HelpdeskHost.Bob));
        Assert.Equal(2, await CountAsync("?filter[assignee]=none"));
        Assert.Equal(2, await CountAsync("?filter[requester]=" + Person));
        Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync("/api/v1/helpdesk/tickets?filter[status]=sleeping")).StatusCode);
        var paged = await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets?limit=2"));
        Assert.Equal(2, paged.GetProperty("items").GetArrayLength());
        var next = paged.GetProperty("nextCursor").GetString();
        var rest = await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets?limit=2&cursor=" + Uri.EscapeDataString(next!)));
        Assert.Equal(1, rest.GetProperty("items").GetArrayLength());
    }

    [Fact]
    [Trait("requirement", "AU1")]
    public async Task Whoever_may_only_read_cannot_open_or_change_and_whoever_may_only_create_cannot_read()
    {
        await using var host = new HelpdeskHost();
        var (id, etag, _) = await OpenAsync(host.Client(HelpdeskHost.Ann));
        var bob = host.Client(HelpdeskHost.Bob);
        var robot = host.Client(HelpdeskHost.Robot);

        Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync("/api/v1/helpdesk/tickets/" + id)).StatusCode);
        var (denied, _) = await PostAsync(bob, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject = "x" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(bob, HttpMethod.Patch, "/api/v1/helpdesk/tickets/" + id, etag, """{"priority":"low"}""", "application/merge-patch+json")).StatusCode);
        var (created, _) = await PostAsync(robot, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject = "from a service", channel = "api" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await robot.GetAsync("/api/v1/helpdesk/tickets/" + id)).StatusCode);
    }

    [Fact]
    [Trait("requirement", "OL1")]
    public async Task The_tenant_starts_with_categories_and_close_reasons_and_may_add_and_switch_off_values()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var list = await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/options/category"));
        Assert.Equal(["question", "problem", "request", "other"], list.GetProperty("items").EnumerateArray().Select(static o => o.GetProperty("code").GetString()!).ToArray());
        var reasons = await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/options/closeReason"));
        Assert.Contains("resolved", reasons.GetProperty("items").EnumerateArray().Select(static o => o.GetProperty("code").GetString()));

        var (created, body) = await PostAsync(ann, "/api/v1/helpdesk/options/category", new { code = "Billing", names = new { en = "Billing", cs = "Fakturace" } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("billing", body.GetProperty("code").GetString());
        var (taken, _) = await PostAsync(ann, "/api/v1/helpdesk/options/category", new { code = "billing" });
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        var off = await SendAsync(ann, HttpMethod.Patch, "/api/v1/helpdesk/option-values/" + body.GetProperty("id").GetGuid(), created.Headers.ETag!.ToString(), """{"active":false}""");
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        var (inactive, _) = await PostAsync(ann, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject = "x", category = "billing" });
        Assert.Equal(HttpStatusCode.BadRequest, inactive.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ann.GetAsync("/api/v1/helpdesk/options/colours")).StatusCode);
    }

    [Fact]
    [Trait("requirement", "T3")]
    public async Task A_tenant_renames_the_six_statuses_but_cannot_add_or_switch_off_one()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var list = await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/options/statusName"));
        var items = list.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["new", "open", "waitingForRequester", "waitingForThirdParty", "solved", "closed"], items.Select(static o => o.GetProperty("code").GetString()!).ToArray());
        Assert.Equal("Waiting for requester", items[2].GetProperty("names").GetProperty("en").GetString());

        var waiting = items[2];
        var url = "/api/v1/helpdesk/option-values/" + waiting.GetProperty("id").GetGuid();
        var renamed = await SendAsync(ann, HttpMethod.Patch, url, "\"" + waiting.GetProperty("version").GetString() + "\"", """{"names":{"cs":"Čeká na zadavatele"}}""");
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var offAgain = await SendAsync(ann, HttpMethod.Patch, url, renamed.Headers.ETag!.ToString(), """{"active":false}""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, offAgain.StatusCode);
        var (added, _) = await PostAsync(ann, "/api/v1/helpdesk/options/statusName", new { code = "paused" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, added.StatusCode);
    }

    [Fact]
    [Trait("requirement", "T7")]
    public async Task A_ticket_is_never_deleted()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var (id, _, _) = await OpenAsync(ann);

        var response = await ann.DeleteAsync("/api/v1/helpdesk/tickets/" + id);

        Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
        Assert.Equal(HttpStatusCode.OK, (await ann.GetAsync("/api/v1/helpdesk/tickets/" + id)).StatusCode);
    }
}
