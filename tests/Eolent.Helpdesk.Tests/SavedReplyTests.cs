using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Helpdesk.Tests;

/// <summary>Saved replies: the name, the team and the CRM template id the module keeps (PRD SR1).</summary>
public sealed class SavedReplyTests
{
    private static readonly Guid Template = Guid.Parse("22222222-0000-4000-8000-000000000001");

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = HelpdeskHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PatchAsync(HttpClient client, string url, object body)
    {
        var etag = (await client.GetAsync(url)).Headers.ETag!.ToString();
        using var request = new HttpRequestMessage(HttpMethod.Patch, url) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await client.SendAsync(request);
    }

    private static async Task<string[]> NamesAsync(HttpClient client, string query = "")
        => [.. (await HelpdeskHost.ReadAsync(await client.GetAsync("/api/v1/helpdesk/saved-replies" + query))).GetProperty("items").EnumerateArray().Select(static r => r.GetProperty("name").GetString()!)];

    [Fact]
    [Trait("requirement", "SR1")]
    public async Task A_manager_keeps_saved_replies_for_everyone_or_a_team_and_agents_read_them()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var bob = host.Client(HelpdeskHost.Bob);
        var carol = host.Client(HelpdeskHost.Carol);
        var team = (await HelpdeskHost.ReadAsync(await PostAsync(ann, "/api/v1/helpdesk/teams", new { name = "Billing" }))).GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(bob, "/api/v1/helpdesk/saved-replies", new { name = "No", crmTemplateId = Template })).StatusCode);
        var all = await PostAsync(ann, "/api/v1/helpdesk/saved-replies", new { name = "  Thanks  ", crmTemplateId = Template });
        Assert.Equal(HttpStatusCode.Created, all.StatusCode);
        var created = await HelpdeskHost.ReadAsync(all);
        Assert.Equal("Thanks", created.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("teamId").ValueKind);
        Assert.True(created.GetProperty("active").GetBoolean());
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, "/api/v1/helpdesk/saved-replies", new { name = "Invoice sent", crmTemplateId = Template, teamId = team })).StatusCode);

        // A name is unique within its scope, without regard to case; the same name may exist for a team.
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(ann, "/api/v1/helpdesk/saved-replies", new { name = "THANKS", crmTemplateId = Template })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, "/api/v1/helpdesk/saved-replies", new { name = "thanks", crmTemplateId = Template, teamId = team })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(ann, "/api/v1/helpdesk/saved-replies", new { name = "Thanks", crmTemplateId = Template, teamId = team })).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/saved-replies", new { name = "", crmTemplateId = Template })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/saved-replies", new { name = "No template" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/saved-replies", new { name = "Ghost team", crmTemplateId = Template, teamId = Guid.NewGuid() })).StatusCode);

        Assert.Equal(["Thanks", "Invoice sent", "thanks"], await NamesAsync(bob));
        Assert.Equal(["Thanks"], await NamesAsync(bob, "?team=" + Guid.NewGuid()));
        Assert.Equal(["Thanks", "Invoice sent", "thanks"], await NamesAsync(bob, "?team=" + team));
        Assert.Equal(HttpStatusCode.Forbidden, (await carol.GetAsync("/api/v1/helpdesk/saved-replies")).StatusCode);

        var url = "/api/v1/helpdesk/saved-replies/" + created.GetProperty("id").GetString();
        var renamed = await PatchAsync(ann, url, new { name = "Thank you", active = false });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal(["Invoice sent", "thanks"], await NamesAsync(bob, "?active=true"));
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, "/api/v1/helpdesk/saved-replies", new { name = "Welcome", crmTemplateId = Template })).StatusCode);
        var welcome = (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/saved-replies"))).GetProperty("items").EnumerateArray().Single(static r => r.GetProperty("name").GetString() == "Welcome").GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.Conflict, (await PatchAsync(ann, "/api/v1/helpdesk/saved-replies/" + welcome, new { name = "THANK YOU" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(ann, "/api/v1/helpdesk/saved-replies/" + welcome, new { name = "Invoice sent" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync("/api/v1/helpdesk/saved-replies/" + Guid.NewGuid())).StatusCode);
    }
}
