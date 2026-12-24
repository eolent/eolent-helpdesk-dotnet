using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace Eolent.Helpdesk.Tests;

/// <summary>Trigger definitions: what a tenant administrator may write down (PRD TR1).</summary>
public sealed class TriggerTests
{
    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = HelpdeskHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PatchAsync(HttpClient client, string url, string json)
    {
        var etag = (await client.GetAsync(url)).Headers.ETag!.ToString();
        using var request = new HttpRequestMessage(HttpMethod.Patch, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await client.SendAsync(request);
    }

    private static readonly string[] UrgentPriorities = ["urgent", "high"];

    private static readonly string[] QuestionCategory = ["question"];

    private static readonly string[] BillingTag = ["Billing"];

    private static readonly object[] Tag = [new { type = "addTag", label = "vip" }];

    [Fact]
    [Trait("requirement", "TR1")]
    public async Task An_administrator_writes_triggers_that_are_checked_when_written_and_read_back_in_order()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var bob = host.Client(HelpdeskHost.Bob);
        var team = (await HelpdeskHost.ReadAsync(await PostAsync(ann, "/api/v1/helpdesk/teams", new { name = "Billing" }))).GetProperty("id").GetString();
        var reply = (await HelpdeskHost.ReadAsync(await PostAsync(ann, "/api/v1/helpdesk/saved-replies", new { name = "Thanks", crmTemplateId = Guid.NewGuid() }))).GetProperty("id").GetString();

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(bob, "/api/v1/helpdesk/triggers", new { name = "x", @event = "created", actions = Tag })).StatusCode);
        var made = await PostAsync(ann, "/api/v1/helpdesk/triggers", new
        {
            name = "  Urgent billing  ",
            @event = "created",
            condition = new { priority = UrgentPriorities, teamId = new[] { team }, tag = BillingTag, category = QuestionCategory, assigned = false, subjectContains = " invoice " },
            actions = new object[]
            {
                new { type = "setStatus", value = "open" },
                new { type = "setAssignee", userId = HelpdeskHost.Dora },
                new { type = "setDue", due = "firstResponse", businessHours = 4 },
                new { type = "addTag", label = "  Escalated " },
                new { type = "addNote", text = "Check the contract." },
                new { type = "sendSavedReply", savedReplyId = reply },
                new { type = "notify", userIds = new[] { HelpdeskHost.Bob }, text = "Urgent invoice" },
                new { type = "setCategory", value = "problem" },
            },
        });
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        var trigger = await HelpdeskHost.ReadAsync(made);
        Assert.Equal("Urgent billing", trigger.GetProperty("name").GetString());
        Assert.True(trigger.GetProperty("enabled").GetBoolean());
        Assert.Equal(10, trigger.GetProperty("sortOrder").GetInt32());
        Assert.Equal(8, trigger.GetProperty("actions").GetArrayLength());
        Assert.Equal("Escalated", trigger.GetProperty("actions")[3].GetProperty("label").GetString());
        Assert.Equal("invoice", trigger.GetProperty("condition").GetProperty("subjectContains").GetString());
        Assert.False(trigger.GetProperty("condition").GetProperty("assigned").GetBoolean());

        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, "/api/v1/helpdesk/triggers", new { name = "Second", @event = "requesterMessage", actions = Tag })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, "/api/v1/helpdesk/triggers", new { name = "First", @event = "supportMessage", sortOrder = 1, actions = Tag })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(ann, "/api/v1/helpdesk/triggers", new { name = "SECOND", @event = "created", actions = Tag })).StatusCode);
        var names = (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/triggers"))).GetProperty("items").EnumerateArray().Select(static t => t.GetProperty("name").GetString()!).ToArray();
        Assert.Equal(["First", "Urgent billing", "Second"], names);
    }

    [Theory]
    [Trait("requirement", "TR1")]
    [InlineData("{\"name\":\"\",\"event\":\"created\",\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"time\",\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\"}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"actions\":[]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"actions\":[{\"type\":\"explode\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"actions\":[{\"type\":\"setStatus\",\"value\":\"closed\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"actions\":[{\"type\":\"setStatus\",\"value\":\"new\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"actions\":[{\"type\":\"setPriority\",\"value\":\"huge\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"actions\":[{\"type\":\"setDue\",\"due\":\"resolution\",\"businessHours\":0}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"actions\":[{\"type\":\"setAssignee\",\"userId\":\"9d000000-0000-4000-8000-00000000000d\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"actions\":[{\"type\":\"setTeam\",\"teamId\":\"99999999-0000-4000-8000-000000000001\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"actions\":[{\"type\":\"sendSavedReply\",\"savedReplyId\":\"99999999-0000-4000-8000-000000000001\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"actions\":[{\"type\":\"addTag\",\"label\":\"a/b\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"actions\":[{\"type\":\"addTag\",\"label\":\"a\",\"colour\":\"red\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"actions\":[{\"type\":\"notify\",\"text\":\"hi\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"actions\":[{\"type\":\"setCategory\",\"value\":\"nonesuch\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"condition\":{\"category\":[\"nonesuch\"]},\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"condition\":{\"priority\":[\"huge\"]},\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"condition\":{\"status\":[]},\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"condition\":{\"colour\":[\"red\"]},\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    [InlineData("{\"name\":\"x\",\"event\":\"created\",\"condition\":{\"teamId\":[\"99999999-0000-4000-8000-000000000001\"]},\"actions\":[{\"type\":\"addTag\",\"label\":\"a\"}]}")]
    public async Task A_trigger_that_could_not_run_is_refused_when_it_is_written(string json)
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/helpdesk/triggers") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await ann.SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, response.StatusCode + " " + await response.Content.ReadAsStringAsync());
        Assert.Empty((await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/triggers"))).GetProperty("items").EnumerateArray());
    }

    [Fact]
    [Trait("requirement", "TR1")]
    public async Task A_trigger_is_changed_and_switched_on_and_off_and_each_change_is_audited()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var created = await HelpdeskHost.ReadAsync(await PostAsync(ann, "/api/v1/helpdesk/triggers", new { name = "Tag vip", @event = "created", actions = Tag }));
        var url = "/api/v1/helpdesk/triggers/" + created.GetProperty("id").GetString();

        var off = await PatchAsync(ann, url, "{\"enabled\":false}");
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        Assert.False((await HelpdeskHost.ReadAsync(off)).GetProperty("enabled").GetBoolean());
        var changed = await PatchAsync(ann, url, "{\"event\":\"changed\",\"condition\":{\"status\":[\"open\"]},\"actions\":[{\"type\":\"setPriority\",\"value\":\"high\"}],\"enabled\":true,\"name\":\"Raise\"}");
        var body = await HelpdeskHost.ReadAsync(changed);
        Assert.Equal(("Raise", "changed", true), (body.GetProperty("name").GetString(), body.GetProperty("event").GetString(), body.GetProperty("enabled").GetBoolean()));
        Assert.Equal("high", body.GetProperty("actions")[0].GetProperty("value").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await PatchAsync(ann, url, "{\"event\":\"time\"}")).StatusCode);

        // A deactivated team is no place to send tickets or notify, but a condition may still name it.
        var old = (await HelpdeskHost.ReadAsync(await PostAsync(ann, "/api/v1/helpdesk/teams", new { name = "Old" }))).GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(ann, "/api/v1/helpdesk/teams/" + old, "{\"active\":false}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PatchAsync(ann, url, "{\"actions\":[{\"type\":\"setTeam\",\"teamId\":\"" + old + "\"}]}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PatchAsync(ann, url, "{\"actions\":[{\"type\":\"notify\",\"teamId\":\"" + old + "\",\"text\":\"x\"}]}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(ann, url, "{\"condition\":{\"teamId\":[\"" + old + "\"]}}")).StatusCode);

        var audit = string.Concat((await host.OutboxAsync()).Select(static m => m.Json));
        Assert.Contains("\"disable\"", audit, StringComparison.Ordinal);
        Assert.Contains("\"enable\"", audit, StringComparison.Ordinal);
    }
}
