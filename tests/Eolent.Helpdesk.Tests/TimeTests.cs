using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Helpdesk.Tests;

/// <summary>Time entries on tickets (PRD TE1, T6).</summary>
public sealed class TimeTests
{
    private static readonly Guid Person = Guid.Parse("11111111-0000-4000-8000-0000000000bb");

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = HelpdeskHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> WithEtagAsync(HttpClient client, HttpMethod method, string url, object? body)
    {
        var etag = await EtagAsync(client, url);
        using var request = new HttpRequestMessage(method, url) { Content = body is null ? null : new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await client.SendAsync(request);
    }

    private static async Task<string> EtagAsync(HttpClient client, string entryUrl)
    {
        // The entry has no GET of its own: its version comes from the list that holds it.
        var list = await HelpdeskHost.ReadAsync(await client.GetAsync("/api/v1/helpdesk/time-entries"));
        var id = entryUrl.Split('/').Last();
        return "\"" + list.GetProperty("items").EnumerateArray().Single(e => e.GetProperty("id").GetString() == id).GetProperty("version").GetString() + "\"";
    }

    private static async Task<string> TicketAsync(HttpClient client, string subject = "Printer")
    {
        var created = await PostAsync(client, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject });
        return (await HelpdeskHost.ReadAsync(created)).GetProperty("id").GetString()!;
    }

    [Fact]
    [Trait("requirement", "TE1")]
    public async Task A_user_logs_time_on_a_ticket_and_the_lists_filter_by_ticket_person_and_period()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var dora = host.Client(HelpdeskHost.Dora);
        var ticket = await TicketAsync(ann);
        var other = await TicketAsync(ann, "Mail");

        var logged = await PostAsync(ann, $"/api/v1/helpdesk/tickets/{ticket}/time-entries", new { minutes = 45, workDate = "2026-12-01", note = "  Replaced the toner ", billable = true });
        Assert.Equal(HttpStatusCode.Created, logged.StatusCode);
        var entry = await HelpdeskHost.ReadAsync(logged);
        Assert.Equal(HelpdeskHost.Ann, entry.GetProperty("userId").GetGuid());
        Assert.Equal("Replaced the toner", entry.GetProperty("note").GetString());
        Assert.True(entry.GetProperty("billable").GetBoolean());
        Assert.Equal("2026-12-01", entry.GetProperty("workDate").GetString());
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(dora, $"/api/v1/helpdesk/tickets/{ticket}/time-entries", new { minutes = 10, workDate = "2026-12-05" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{other}/time-entries", new { minutes = 5, workDate = "2026-12-09" })).StatusCode);

        async Task<int> CountAsync(string url) => (await HelpdeskHost.ReadAsync(await ann.GetAsync(url))).GetProperty("items").GetArrayLength();
        Assert.Equal(2, await CountAsync($"/api/v1/helpdesk/tickets/{ticket}/time-entries"));
        Assert.Equal(1, await CountAsync($"/api/v1/helpdesk/tickets/{ticket}/time-entries?user={HelpdeskHost.Dora}"));
        Assert.Equal(1, await CountAsync($"/api/v1/helpdesk/tickets/{ticket}/time-entries?from=2026-12-02"));
        Assert.Equal(1, await CountAsync($"/api/v1/helpdesk/tickets/{ticket}/time-entries?to=2026-12-02"));
        Assert.Equal(3, await CountAsync("/api/v1/helpdesk/time-entries"));
        Assert.Equal(2, await CountAsync($"/api/v1/helpdesk/time-entries?user={HelpdeskHost.Ann}"));
        Assert.Equal(1, await CountAsync($"/api/v1/helpdesk/time-entries?ticket={other}"));
        Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync("/api/v1/helpdesk/time-entries?from=yesterday")).StatusCode);

        // The newest day comes first.
        var days = (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/time-entries"))).GetProperty("items").EnumerateArray().Select(static e => e.GetProperty("workDate").GetString()).ToList();
        Assert.Equal(["2026-12-09", "2026-12-05", "2026-12-01"], days);
    }

    [Fact]
    [Trait("requirement", "TE1")]
    public async Task An_entry_is_checked_and_only_users_log_time_on_an_open_ticket()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var ticket = await TicketAsync(ann);
        var url = $"/api/v1/helpdesk/tickets/{ticket}/time-entries";

        foreach (var bad in new object[]
        {
            new { minutes = 0, workDate = "2026-12-01" },
            new { minutes = 1441, workDate = "2026-12-01" },
            new { workDate = "2026-12-01" },
            new { minutes = 5, workDate = "1.12.2026" },
            new { minutes = 5 },
            new { minutes = 5, workDate = "2026-12-01", note = new string('x', 501) },
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, url, bad)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, url, new { minutes = 1440, workDate = "2026-12-01", note = new string('x', 500) })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(host.Client(HelpdeskHost.Bob), url, new { minutes = 5, workDate = "2026-12-01" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PostAsync(host.Client(HelpdeskHost.Robot, HelpdeskHost.Ann), url, new { minutes = 5, workDate = "2026-12-01" })).StatusCode);

        // A closed ticket takes no time.
        var etag = (await ann.GetAsync("/api/v1/helpdesk/tickets/" + ticket)).Headers.ETag!.ToString();
        using var spam = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/helpdesk/tickets/{ticket}/actions/mark-spam");
        spam.Headers.TryAddWithoutValidation("If-Match", etag);
        Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(spam)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(ann, url, new { minutes = 5, workDate = "2026-12-01" })).StatusCode);
    }

    [Fact]
    [Trait("requirement", "TE1")]
    public async Task A_person_changes_only_their_own_entries_unless_they_manage_time()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var dora = host.Client(HelpdeskHost.Dora);
        var ticket = await TicketAsync(ann);
        var made = await HelpdeskHost.ReadAsync(await PostAsync(dora, $"/api/v1/helpdesk/tickets/{ticket}/time-entries", new { minutes = 30, workDate = "2026-12-01", note = "first" }));
        var url = "/api/v1/helpdesk/time-entries/" + made.GetProperty("id").GetString();

        // Dora's own entry: she changes it, an empty note clears the note.
        var changed = await WithEtagAsync(dora, HttpMethod.Patch, url, new { minutes = 40, note = "", billable = true });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var body = await HelpdeskHost.ReadAsync(changed);
        Assert.Equal(40, body.GetProperty("minutes").GetInt32());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("note").ValueKind);
        Assert.Equal(HttpStatusCode.BadRequest, (await WithEtagAsync(dora, HttpMethod.Patch, url, new { minutes = 0 })).StatusCode);

        // Ann holds Helpdesk.Time.Manage: she may change it. Bob lacks the permission to change tickets at all.
        Assert.Equal(HttpStatusCode.OK, (await WithEtagAsync(ann, HttpMethod.Patch, url, new { minutes = 50 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await WithEtagAsync(host.Client(HelpdeskHost.Bob), HttpMethod.Delete, url, null)).StatusCode);

        // Ann's own entry is not Dora's to change or delete.
        var annEntry = await HelpdeskHost.ReadAsync(await PostAsync(ann, $"/api/v1/helpdesk/tickets/{ticket}/time-entries", new { minutes = 5, workDate = "2026-12-02" }));
        var annUrl = "/api/v1/helpdesk/time-entries/" + annEntry.GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.Forbidden, (await WithEtagAsync(dora, HttpMethod.Patch, annUrl, new { minutes = 6 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await WithEtagAsync(dora, HttpMethod.Delete, annUrl, null)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await WithEtagAsync(dora, HttpMethod.Delete, url, null)).StatusCode);
        Assert.Equal(1, (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/time-entries"))).GetProperty("items").GetArrayLength());
    }

    [Fact]
    [Trait("requirement", "T6")]
    [Trait("requirement", "TE1")]
    public async Task A_merge_moves_the_time_entries_to_the_surviving_ticket()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var source = await TicketAsync(ann, "One");
        var target = await TicketAsync(ann, "Two");
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{source}/time-entries", new { minutes = 20, workDate = "2026-12-01" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{target}/time-entries", new { minutes = 10, workDate = "2026-12-02" })).StatusCode);

        var etag = (await ann.GetAsync("/api/v1/helpdesk/tickets/" + source)).Headers.ETag!.ToString();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/helpdesk/tickets/{source}/actions/merge") { Content = HelpdeskHost.Json(new { targetId = target }) };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(request)).StatusCode);

        Assert.Equal(0, (await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{source}/time-entries"))).GetProperty("items").GetArrayLength());
        Assert.Equal(2, (await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{target}/time-entries"))).GetProperty("items").GetArrayLength());
    }
}
