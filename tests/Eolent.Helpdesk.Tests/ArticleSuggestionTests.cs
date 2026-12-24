using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace Eolent.Helpdesk.Tests;

/// <summary>Article suggestions for a ticket and the counters of an article (PRD KB3, KB4).</summary>
public sealed class ArticleSuggestionTests
{
    private static readonly Guid Person = Guid.Parse("11111111-0000-4000-8000-0000000000bb");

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

    private static async Task<string> CategoryAsync(HttpClient client, string visibility = "public")
    {
        var response = await PostAsync(client, "/api/v1/helpdesk/article-categories", new { names = new { en = "Printing" }, visibility });
        return (await HelpdeskHost.ReadAsync(response)).GetProperty("id").GetString()!;
    }

    private static async Task<string> ArticleAsync(HttpClient client, string category, string title, string body, string? language = null, string? visibility = null, bool publish = true)
    {
        var response = await PostAsync(client, "/api/v1/helpdesk/articles", new { categoryId = category, title, body, language, visibility });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await HelpdeskHost.ReadAsync(response)).GetProperty("id").GetString()!;
        if (publish)
        {
            var etag = (await client.GetAsync("/api/v1/helpdesk/articles/" + id)).Headers.ETag!.ToString();
            Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, $"/api/v1/helpdesk/articles/{id}/actions/publish", etag: etag)).StatusCode);
        }

        return id;
    }

    private static async Task<string[]> TitlesAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return [.. (await HelpdeskHost.ReadAsync(response)).GetProperty("items").EnumerateArray().Select(static a => a.GetProperty("title").GetString()!)];
    }

    [Fact]
    [Trait("requirement", "KB3")]
    public async Task A_ticket_gets_up_to_five_suggestions_from_its_subject_and_first_message_that_the_caller_may_read()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var bob = host.Client(HelpdeskHost.Bob);
        var category = await CategoryAsync(ann, "internal");
        await ArticleAsync(ann, category, "Printer jams on tray two", "Open the rear cover and remove the jammed paper.", visibility: "internal");
        await ArticleAsync(ann, category, "Printer driver for Windows", "Install the driver from the support page.", visibility: "internal");
        await ArticleAsync(ann, category, "Reset a forgotten password", "Use the reset link.", visibility: "internal");
        await ArticleAsync(ann, category, "Printer toner jams the printer draft", "A draft is never suggested.", visibility: "internal", publish: false);
        for (var i = 0; i < 6; i++)
        {
            await ArticleAsync(ann, category, $"Printer paper jam guide {i}", "The paper jam in the printer clears by opening the cover.", visibility: "internal");
        }

        var created = await PostAsync(ann, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Person, subject = "Printer paper jam" });
        var ticket = (await HelpdeskHost.ReadAsync(created)).GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, $"/api/v1/helpdesk/tickets/{ticket}/messages", new { body = "The printer keeps stopping, the paper jam light is on." })).StatusCode);

        var titles = await TitlesAsync(ann, $"/api/v1/helpdesk/tickets/{ticket}/article-suggestions");
        Assert.Equal(5, titles.Length);
        Assert.All(titles, static t => Assert.Contains("Printer", t, StringComparison.Ordinal));
        Assert.DoesNotContain("Reset a forgotten password", titles);
        Assert.DoesNotContain("Printer toner jams the printer draft", titles);

        // The text before a ticket exists; common words alone find nothing.
        Assert.Contains("Printer jams on tray two", await TitlesAsync(ann, "/api/v1/helpdesk/articles/suggestions?subject=Printer%20jams%20again&text=tray%20two"));
        Assert.Empty(await TitlesAsync(ann, "/api/v1/helpdesk/articles/suggestions?subject=Hello%20please"));
        Assert.Empty(await TitlesAsync(ann, "/api/v1/helpdesk/articles/suggestions?subject=Bananas%20and%20ostriches"));

        // Bob reads tickets and so internal articles; Carol holds no ticket permission.
        Assert.NotEmpty(await TitlesAsync(bob, $"/api/v1/helpdesk/tickets/{ticket}/article-suggestions"));
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client(HelpdeskHost.Carol).GetAsync($"/api/v1/helpdesk/tickets/{ticket}/article-suggestions")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync("/api/v1/helpdesk/articles/suggestions?subject=printer&language=EN_x")).StatusCode);
    }

    [Fact]
    [Trait("requirement", "KB3")]
    public async Task Suggestions_put_the_readers_language_first_and_leave_out_what_the_reader_may_not_see()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var eve = host.Client(HelpdeskHost.Eve);
        var category = await CategoryAsync(ann);
        await ArticleAsync(ann, category, "Missing invoice", "Where to find a missing invoice in the portal.", language: "en");
        await ArticleAsync(ann, category, "Chybí faktura", "Kde najít missing invoice v portálu.", language: "cs");
        var internalCategory = await CategoryAsync(ann, "internal");
        await ArticleAsync(ann, internalCategory, "Missing invoice escalation", "Escalate a missing invoice to finance.", visibility: "internal");

        var czech = await TitlesAsync(eve, "/api/v1/helpdesk/articles/suggestions?subject=Missing%20invoice&language=cs");
        Assert.Equal("Chybí faktura", czech[0]);
        Assert.DoesNotContain("Missing invoice escalation", czech);
        var english = await TitlesAsync(eve, "/api/v1/helpdesk/articles/suggestions?subject=Missing%20invoice&language=en");
        Assert.Equal("Missing invoice", english[0]);
        Assert.Contains("Missing invoice escalation", await TitlesAsync(ann, "/api/v1/helpdesk/articles/suggestions?subject=Missing%20invoice"));
    }

    [Fact]
    [Trait("requirement", "KB4")]
    public async Task Opening_and_rating_an_article_are_counted_for_published_articles_the_caller_may_read()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var eve = host.Client(HelpdeskHost.Eve);
        var category = await CategoryAsync(ann);
        var id = await ArticleAsync(ann, category, "Reset a password", "Use the reset link on the sign-in page.");
        var draft = await ArticleAsync(ann, category, "Unfinished", "Still a draft.", publish: false);

        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(eve, $"/api/v1/helpdesk/articles/{id}/actions/opened")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(eve, $"/api/v1/helpdesk/articles/{id}/actions/opened")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(eve, $"/api/v1/helpdesk/articles/{id}/actions/rate", new { helpful = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(ann, $"/api/v1/helpdesk/articles/{id}/actions/rate", new { helpful = false })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(eve, $"/api/v1/helpdesk/articles/{id}/actions/rate", new { })).StatusCode);

        var shown = await HelpdeskHost.ReadAsync(await eve.GetAsync("/api/v1/helpdesk/articles/" + id));
        Assert.Equal(2, shown.GetProperty("views").GetInt32());
        Assert.Equal(1, shown.GetProperty("helpfulYes").GetInt32());
        Assert.Equal(1, shown.GetProperty("helpfulNo").GetInt32());

        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(ann, $"/api/v1/helpdesk/articles/{draft}/actions/opened")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(ann, $"/api/v1/helpdesk/articles/{draft}/actions/rate", new { helpful = true })).StatusCode);
        var internalCategory = await CategoryAsync(ann, "internal");
        var hidden = await ArticleAsync(ann, internalCategory, "Staff only", "Not for requesters.", visibility: "internal");
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(eve, $"/api/v1/helpdesk/articles/{hidden}/actions/opened")).StatusCode);
    }
}
