using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Helpdesk.Tests;

/// <summary>The knowledge base: articles, categories, versions and who may read what (PRD KB1, KB2).</summary>
public sealed class ArticleTests
{
    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object? body = null, string? etag = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = body is null ? null : HelpdeskHost.Json(body) };
        if (etag is null)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        }
        else
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PatchAsync(HttpClient client, string url, object body)
    {
        var etag = (await client.GetAsync(url)).Headers.ETag!.ToString();
        using var request = new HttpRequestMessage(HttpMethod.Patch, url) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await client.SendAsync(request);
    }

    private static async Task<string> CategoryAsync(HttpClient client, string visibility = "public", string name = "Billing")
    {
        var response = await PostAsync(client, "/api/v1/helpdesk/article-categories", new { names = new { en = name, cs = "Fakturace" }, visibility });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await HelpdeskHost.ReadAsync(response)).GetProperty("id").GetString()!;
    }

    private static async Task<string> ArticleAsync(HttpClient client, string category, string title, string? body, string? visibility = null, string? language = null, bool publish = false)
    {
        var response = await PostAsync(client, "/api/v1/helpdesk/articles", new { categoryId = category, title, body, visibility, language });
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var id = (await HelpdeskHost.ReadAsync(response)).GetProperty("id").GetString()!;
        if (publish)
        {
            await PublishAsync(client, id);
        }

        return id;
    }

    private static async Task PublishAsync(HttpClient client, string id)
    {
        var etag = (await client.GetAsync("/api/v1/helpdesk/articles/" + id)).Headers.ETag!.ToString();
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, $"/api/v1/helpdesk/articles/{id}/actions/publish", etag: etag)).StatusCode);
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string url) => await HelpdeskHost.ReadAsync(await client.GetAsync(url));

    private static async Task<string[]> TitlesAsync(HttpClient client, string query = "")
        => [.. (await GetAsync(client, "/api/v1/helpdesk/articles" + query)).GetProperty("items").EnumerateArray().Select(static a => a.GetProperty("title").GetString()!)];

    [Fact]
    [Trait("requirement", "KB1")]
    public async Task A_manager_writes_a_draft_publishes_versions_and_readers_see_only_what_is_published()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var bob = host.Client(HelpdeskHost.Bob);
        var category = await CategoryAsync(ann);

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(bob, "/api/v1/helpdesk/articles", new { categoryId = category, title = "No" })).StatusCode);
        var id = await ArticleAsync(ann, category, "How to pay an invoice", "Open the invoice and press Pay.");
        var draft = await GetAsync(ann, "/api/v1/helpdesk/articles/" + id);
        Assert.Equal("how-to-pay-an-invoice", draft.GetProperty("slug").GetString());
        Assert.Equal("draft", draft.GetProperty("state").GetString());
        Assert.Equal("Open the invoice and press Pay.", draft.GetProperty("body").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync("/api/v1/helpdesk/articles/" + id)).StatusCode);
        Assert.Empty(await TitlesAsync(bob));

        var withoutText = await ArticleAsync(ann, category, "Empty", null);
        var etag = (await ann.GetAsync("/api/v1/helpdesk/articles/" + withoutText)).Headers.ETag!.ToString();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PostAsync(ann, $"/api/v1/helpdesk/articles/{withoutText}/actions/publish", etag: etag)).StatusCode);

        var blank = await ArticleAsync(ann, category, "Blank", "   ");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PostAsync(ann, $"/api/v1/helpdesk/articles/{blank}/actions/publish", etag: (await ann.GetAsync("/api/v1/helpdesk/articles/" + blank)).Headers.ETag!.ToString())).StatusCode);

        await PublishAsync(ann, id);
        var published = await GetAsync(bob, "/api/v1/helpdesk/articles/" + id);
        Assert.Equal("published", published.GetProperty("state").GetString());
        Assert.Equal("Open the invoice and press Pay.", published.GetProperty("body").GetString());
        Assert.False(published.GetProperty("hasDraftChanges").GetBoolean());
        Assert.Equal(published.GetProperty("id").GetString(), (await GetAsync(bob, "/api/v1/helpdesk/articles/by-slug/en/how-to-pay-an-invoice")).GetProperty("id").GetString());

        var edited = await PatchAsync(ann, "/api/v1/helpdesk/articles/" + id, new { title = "Paying an invoice", body = "Press Pay, then confirm." });
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        Assert.True((await HelpdeskHost.ReadAsync(edited)).GetProperty("hasDraftChanges").GetBoolean());
        var reader = await GetAsync(bob, "/api/v1/helpdesk/articles/" + id);
        Assert.Equal("How to pay an invoice", reader.GetProperty("title").GetString());
        Assert.Equal("Open the invoice and press Pay.", reader.GetProperty("body").GetString());
        Assert.Equal("Press Pay, then confirm.", (await GetAsync(ann, "/api/v1/helpdesk/articles/" + id)).GetProperty("body").GetString());
        Assert.Equal("Open the invoice and press Pay.", (await GetAsync(ann, $"/api/v1/helpdesk/articles/{id}?view=published")).GetProperty("body").GetString());

        await PublishAsync(ann, id);
        var versions = (await GetAsync(ann, $"/api/v1/helpdesk/articles/{id}/versions")).GetProperty("items");
        Assert.Equal(2, versions.GetArrayLength());
        Assert.Equal("Paying an invoice", versions[0].GetProperty("title").GetString());
        Assert.Equal(HelpdeskHost.Ann, versions[0].GetProperty("publishedBy").GetGuid());
        var first = await GetAsync(ann, $"/api/v1/helpdesk/articles/{id}/versions/{versions[1].GetProperty("id").GetString()}");
        Assert.Equal("Open the invoice and press Pay.", first.GetProperty("body").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.GetAsync($"/api/v1/helpdesk/articles/{id}/versions")).StatusCode);

        // Publishing again with nothing changed writes no new version.
        await PublishAsync(ann, id);
        Assert.Equal(2, (await GetAsync(ann, $"/api/v1/helpdesk/articles/{id}/versions")).GetProperty("items").GetArrayLength());

        var unpublished = await PostAsync(ann, $"/api/v1/helpdesk/articles/{id}/actions/unpublish", etag: (await ann.GetAsync("/api/v1/helpdesk/articles/" + id)).Headers.ETag!.ToString());
        Assert.Equal("draft", (await HelpdeskHost.ReadAsync(unpublished)).GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync("/api/v1/helpdesk/articles/" + id)).StatusCode);
        Assert.Equal(2, (await GetAsync(ann, $"/api/v1/helpdesk/articles/{id}/versions")).GetProperty("items").GetArrayLength());
        // An edit after unpublishing keeps the text of the versions.
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(ann, "/api/v1/helpdesk/articles/" + id, new { body = "Third text." })).StatusCode);
        Assert.Equal("Open the invoice and press Pay.", (await GetAsync(ann, $"/api/v1/helpdesk/articles/{id}/versions/{versions[1].GetProperty("id").GetString()}")).GetProperty("body").GetString());
    }

    [Fact]
    [Trait("requirement", "KB1")]
    public async Task Slugs_are_unique_per_language_and_an_article_is_never_more_open_than_its_category()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var category = await CategoryAsync(ann, "signedIn");

        var first = await ArticleAsync(ann, category, "Příliš žluťoučký kůň", "x");
        Assert.Equal("prilis-zlutoucky-kun", (await GetAsync(ann, "/api/v1/helpdesk/articles/" + first)).GetProperty("slug").GetString());
        var second = await ArticleAsync(ann, category, "Příliš žluťoučký kůň", "x");
        Assert.Equal("prilis-zlutoucky-kun-2", (await GetAsync(ann, "/api/v1/helpdesk/articles/" + second)).GetProperty("slug").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(ann, "/api/v1/helpdesk/articles", new { categoryId = category, title = "Other", slug = "prilis-zlutoucky-kun" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, "/api/v1/helpdesk/articles", new { categoryId = category, title = "Other", slug = "prilis-zlutoucky-kun", language = "cs" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/articles", new { categoryId = category, title = "Other", slug = "Not A Slug" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/articles", new { categoryId = category, title = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PatchAsync(ann, "/api/v1/helpdesk/articles/" + second, new { slug = "prilis-zlutoucky-kun" })).StatusCode);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PostAsync(ann, "/api/v1/helpdesk/articles", new { categoryId = category, title = "Open", visibility = "public" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PatchAsync(ann, "/api/v1/helpdesk/articles/" + first, new { visibility = "public" })).StatusCode);
        // The category cannot become less open while an article of it is more open than that.
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(ann, "/api/v1/helpdesk/articles/" + first, new { visibility = "internal" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(ann, "/api/v1/helpdesk/articles/" + second, new { visibility = "internal" })).StatusCode);
        // The Czech article made above is still signedIn, so the category stays as it is.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PatchAsync(ann, "/api/v1/helpdesk/article-categories/" + category, new { visibility = "internal" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(ann, "/api/v1/helpdesk/article-categories/" + category, new { visibility = "signedIn", sortOrder = 3 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/article-categories", new { names = new { en = "" } })).StatusCode);
        // Names that grow when written as JSON (a quote becomes two characters) and no longer fit the column are refused, not a server error.
        var quotes = Enumerable.Range(0, 10).ToDictionary(static i => "q" + (char)('a' + i), static _ => new string('"', 100));
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/article-categories", new { names = quotes })).StatusCode);
        // Ten long non-ASCII names still fit the column.
        var long10 = Enumerable.Range(0, 10).ToDictionary(static i => "l" + (char)('a' + i), static _ => new string('ž', 100));
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, "/api/v1/helpdesk/article-categories", new { names = long10 })).StatusCode);
    }

    [Fact]
    [Trait("requirement", "KB2")]
    public async Task Readers_see_the_articles_of_their_visibility_and_a_search_finds_published_text_in_their_language_first()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var publicCategory = await CategoryAsync(ann, "public", "Public");
        var internalCategory = await CategoryAsync(ann, "internal", "Staff");
        await ArticleAsync(ann, publicCategory, "Reset a password", "Use the link on the sign-in page.", "public", publish: true);
        await ArticleAsync(ann, publicCategory, "Obnova hesla", "Použijte odkaz na přihlašovací stránce. Password reset.", "public", "cs", publish: true);
        await ArticleAsync(ann, publicCategory, "Invoices for requesters", "Where to find an invoice.", "signedIn", publish: true);
        await ArticleAsync(ann, internalCategory, "Refund rules", "Refunds above 100 need a second person.", "internal", publish: true);
        await ArticleAsync(ann, publicCategory, "Unfinished", "A password draft.", "public");

        string[] Sorted(string[] titles) => [.. titles.Order(StringComparer.Ordinal)];
        Assert.Equal(["Obnova hesla", "Reset a password"], Sorted(await TitlesAsync(host.Client(HelpdeskHost.Carol))));
        Assert.Equal(["Invoices for requesters", "Obnova hesla", "Reset a password"], Sorted(await TitlesAsync(host.Client(HelpdeskHost.Eve))));
        Assert.Equal(["Invoices for requesters", "Obnova hesla", "Reset a password"], Sorted(await TitlesAsync(host.Client(HelpdeskHost.Robot))));
        Assert.Equal(["Invoices for requesters", "Obnova hesla", "Refund rules", "Reset a password"], Sorted(await TitlesAsync(host.Client(HelpdeskHost.Bob))));
        Assert.Equal(5, (await TitlesAsync(ann)).Length);
        Assert.Equal(["Unfinished"], await TitlesAsync(ann, "?state=draft"));
        Assert.Empty(await TitlesAsync(host.Client(HelpdeskHost.Bob), "?state=draft"));

        var staff = (await GetAsync(ann, "/api/v1/helpdesk/articles?q=refunds")).GetProperty("items")[0].GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client(HelpdeskHost.Carol).GetAsync("/api/v1/helpdesk/articles/" + staff)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client(HelpdeskHost.Eve).GetAsync("/api/v1/helpdesk/articles/" + staff)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client(HelpdeskHost.Bob).GetAsync("/api/v1/helpdesk/articles/" + staff)).StatusCode);

        var carol = host.Client(HelpdeskHost.Carol);
        Assert.Equal(["Reset a password", "Obnova hesla"], await TitlesAsync(carol, "?q=password&language=en"));
        Assert.Equal(["Obnova hesla", "Reset a password"], await TitlesAsync(carol, "?q=password&language=cs"));
        Assert.Equal(["Reset a password"], await TitlesAsync(carol, "?q=sign-in%20LINK&language=en"));
        Assert.Empty(await TitlesAsync(carol, "?q=refunds"));
        Assert.Empty(await TitlesAsync(carol, "?q=draft"));
        Assert.Equal(HttpStatusCode.BadRequest, (await carol.GetAsync("/api/v1/helpdesk/articles?language=Not%20A%20Tag")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await carol.GetAsync("/api/v1/helpdesk/articles?q=a+b+c+d+e+f+g+h+i")).StatusCode);

        var categories = (await GetAsync(carol, "/api/v1/helpdesk/article-categories")).GetProperty("items");
        Assert.Equal("Public", Assert.Single(categories.EnumerateArray()).GetProperty("names").GetProperty("en").GetString());
        Assert.Equal(2, (await GetAsync(ann, "/api/v1/helpdesk/article-categories")).GetProperty("items").GetArrayLength());
    }
}
