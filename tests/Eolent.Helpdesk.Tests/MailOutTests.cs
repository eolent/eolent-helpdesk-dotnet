using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Application;
using Eolent.Kernel.Mail;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Helpdesk.Tests;

/// <summary>Answers that leave by e-mail (PRD CH3, M5).</summary>
public sealed class MailOutTests
{
    private const string Requester = "requester@example.test";
    private const string Colleague = "colleague@example.test";

    private static InboundMailMessage Mail(string id, string from, string to = HelpdeskHost.Support, string subject = "Printer is on fire", string text = "It smokes.")
        => new(id, new InboundMailAddress(from), [new InboundMailAddress(to)], subject, DateTimeOffset.UtcNow, [], null, null, null, text, null);

    private static async Task<HelpdeskHost> HostAsync()
    {
        var host = new HelpdeskHost();
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/helpdesk/support-addresses") { Content = HelpdeskHost.Json(new { address = HelpdeskHost.Support }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, (await host.Client(HelpdeskHost.Ann).SendAsync(request)).StatusCode);
        return host;
    }

    private static async Task<HttpResponseMessage> PostAsync(HelpdeskHost host, string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = HelpdeskHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await host.Client(HelpdeskHost.Ann).SendAsync(request);
    }

    private static async Task<(string Id, string Token)> OpenAsync(HelpdeskHost host)
    {
        await host.ReceiveAsync(Mail("<o1@x>", Requester));
        var list = await HelpdeskHost.ReadAsync(await host.Client(HelpdeskHost.Ann).GetAsync("/api/v1/helpdesk/tickets?filter[status]=new"));
        var id = list.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetString()!;
        var token = await host.InScopeAsync(async sp => (await sp.GetRequiredService<TicketService>().GetRequiredAsync(Guid.Parse(id), CancellationToken.None)).Token);
        return (id, token);
    }

    [Fact]
    [Trait("requirement", "CH3")]
    [Trait("requirement", "M5")]
    public async Task A_public_answer_is_queued_to_the_requester_with_the_token_in_reply_to_and_subject_and_a_note_is_not()
    {
        await using var host = await HostAsync();
        var (id, token) = await OpenAsync(host);

        Assert.Equal(HttpStatusCode.Created, (await PostAsync(host, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "Turn it off.", cc = new[] { Colleague } })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(host, $"/api/v1/helpdesk/tickets/{id}/notes", new { body = "Called them." })).StatusCode);

        var sent = Assert.Single(host.Mailed.Sent);
        Assert.Equal([Requester], sent.To);
        Assert.Equal([Colleague], sent.Cc);
        Assert.Equal("Turn it off.", sent.Text);
        Assert.Equal(TicketMail.ReplyAddress(HelpdeskHost.Support, token), sent.ReplyTo);
        Assert.Equal("Re: Printer is on fire " + TicketMail.SubjectTagOf(token), sent.Subject);
        Assert.DoesNotContain(Requester, sent.Key, StringComparison.Ordinal);

        // The copied colleague answers from their own address: part of the conversation, not a stranger.
        await host.ReceiveAsync(Mail("<o2@x>", Colleague, TicketMail.ReplyAddress(HelpdeskHost.Support, token), "Re: x", "Same here."));
        var messages = (await HelpdeskHost.ReadAsync(await host.Client(HelpdeskHost.Ann).GetAsync($"/api/v1/helpdesk/tickets/{id}/messages"))).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal("Same here.", messages[^1].GetProperty("body").GetString());
        var stranger = await host.InScopeAsync(async sp => (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(sp.GetRequiredService<Eolent.Kernel.Data.EolentDbContext>().Set<Eolent.Helpdesk.Domain.TicketMessage>())).Single(static m => m.MessageId == "<o2@x>").FromStranger);
        Assert.False(stranger);
        Assert.Equal(JsonValueKind.Null, messages[^1].GetProperty("authorId").ValueKind);
    }

    [Fact]
    [Trait("requirement", "CH3")]
    public async Task Our_own_addresses_and_the_recipient_are_never_copied_and_a_bad_copy_is_refused()
    {
        await using var host = await HostAsync();
        var (id, _) = await OpenAsync(host);

        var bad = new List<string> { "not an address" };
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(host, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "x", cc = bad })).StatusCode);
        Assert.Empty(host.Mailed.Sent);

        var copies = new List<string> { HelpdeskHost.Support, Requester.ToUpperInvariant(), Colleague, Colleague };
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(host, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "x", cc = copies })).StatusCode);
        Assert.Equal([Colleague], Assert.Single(host.Mailed.Sent).Cc);
    }

    [Fact]
    [Trait("requirement", "M5")]
    public async Task An_answer_with_nobody_to_write_to_stays_in_the_ticket_and_the_text_is_in_no_event_or_audit_entry()
    {
        await using var host = await HostAsync();
        var created = await PostAsync(host, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Guid.NewGuid(), subject = "Portal only" });
        var id = (await HelpdeskHost.ReadAsync(created)).GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.Created, (await PostAsync(host, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "Secret answer text." })).StatusCode);

        Assert.Empty(host.Mailed.Sent);
        Assert.DoesNotContain(await host.OutboxAsync(), static m => m.Json.Contains("Secret answer text", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("requirement", "CH3")]
    public async Task Two_answers_are_two_mails_and_their_addresses_are_participants_only()
    {
        await using var host = await HostAsync();
        var (id, _) = await OpenAsync(host);
        await PostAsync(host, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "One." });
        await PostAsync(host, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "Two." });

        Assert.Equal(2, host.Mailed.Sent.Count);
        Assert.Equal(2, host.Mailed.Sent.Select(static m => m.Key).Distinct().Count());
        Assert.DoesNotContain(await host.OutboxAsync(), static m => m.Json.Contains(Requester, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("requirement", "M5")]
    public async Task Without_a_mail_module_the_answer_is_stored_and_no_participant_or_audit_word_for_a_mail_is_written()
    {
        await using var host = await HostAsync();
        host.Mailed.Available = false;
        var (id, _) = await OpenAsync(host);

        Assert.Equal(HttpStatusCode.Created, (await PostAsync(host, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "Answer." })).StatusCode);

        Assert.Empty(host.Mailed.Sent);
        var participants = await host.InScopeAsync(async sp => (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(sp.GetRequiredService<Eolent.Kernel.Data.EolentDbContext>().Set<Eolent.Helpdesk.Domain.MessageParticipant>())).Count);
        Assert.Equal(2, participants);
        Assert.DoesNotContain(await host.OutboxAsync(), static m => m.Json.Contains(MailActions.Send, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("requirement", "CH3")]
    public void A_long_subject_is_cut_without_splitting_a_surrogate_pair()
    {
        // Whatever the length of the plain start, one of these cuts lands between the two halves of an emoji.
        var tag = TicketMail.SubjectTagOf(new string('a', 32));
        for (var plain = 195; plain <= 215; plain++)
        {
            var ticket = new Eolent.Helpdesk.Domain.Ticket { Token = new string('a', 32), Subject = new string('x', plain) + string.Concat(Enumerable.Repeat("\U0001F600", 40)) };
            var subject = MailOut.SubjectOf(ticket);
            Assert.True(subject.Length <= 255);
            Assert.EndsWith(tag, subject, StringComparison.Ordinal);
            var head = subject[..subject.LastIndexOf(tag, StringComparison.Ordinal)].TrimEnd();
            Assert.False(char.IsHighSurrogate(head[^1]), $"split at {plain}");
        }
    }

    [Fact]
    [Trait("requirement", "SA1")]
    public async Task A_solved_ticket_mails_one_rating_request_with_a_portal_link_when_the_address_is_set_and_not_again()
    {
        await using var host = await HostAsync();
        var (id, _) = await OpenAsync(host);
        await host.InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<Eolent.Kernel.Settings.ISettings>().SetAsync(HelpdeskSettings.PortalBaseUrl, Eolent.Kernel.Settings.SettingLevel.Tenant, "https://support.example.test/", new Eolent.Kernel.Settings.SettingContext(Eolent.Kernel.Testing.ConformanceFixture.TenantA));
            return 0;
        });

        await SolveAsync(host, id);
        var asked = Assert.Single(host.Mailed.Sent);
        Assert.Equal([Requester], asked.To);
        Assert.Contains("https://support.example.test/helpdesk/portal", asked.Text, StringComparison.Ordinal);

        // Reopened and solved again: not asked again.
        await SolveAsync(host, id, "open");
        await SolveAsync(host, id);
        Assert.Single(host.Mailed.Sent);
    }

    [Theory]
    [Trait("requirement", "SA1")]
    [InlineData("de", "Anfrage Nr.")]
    [InlineData("zh-TW", "Your request #")]
    [InlineData("ru", "Your request #")]
    [InlineData(null, "Your request #")]
    public async Task The_rating_mail_is_written_in_the_language_of_the_tenant_setting_and_in_English_when_it_is_none_of_the_twelve(string? language, string expected)
    {
        await using var host = await HostAsync();
        var (id, _) = await OpenAsync(host);
        await host.InScopeAsync(async sp =>
        {
            var settings = sp.GetRequiredService<Eolent.Kernel.Settings.ISettings>();
            var context = new Eolent.Kernel.Settings.SettingContext(Eolent.Kernel.Testing.ConformanceFixture.TenantA);
            await settings.SetAsync(HelpdeskSettings.PortalBaseUrl, Eolent.Kernel.Settings.SettingLevel.Tenant, "https://support.example.test/", context);
            if (language is not null)
            {
                await settings.SetAsync(HelpdeskSettings.MailLanguage, Eolent.Kernel.Settings.SettingLevel.Tenant, language, context);
            }

            return 0;
        });

        await SolveAsync(host, id);
        var asked = Assert.Single(host.Mailed.Sent);
        Assert.Contains(expected, asked.Text, StringComparison.Ordinal);
        Assert.Contains("https://support.example.test/helpdesk/portal", asked.Text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("requirement", "SA1")]
    public void Every_language_of_the_platform_has_a_rating_text_with_the_number_and_the_link_and_nothing_else_in_braces()
    {
        string[] languages = ["en", "cs", "de", "es", "fr", "it", "pt-BR", "pl", "nl", "sk", "ja", "zh-Hans"];
        Assert.Equal(languages.Order(), HelpdeskMailText.Rating.Keys.Order());
        foreach (var (language, text) in HelpdeskMailText.Rating)
        {
            Assert.Equal(1, text.Split("{number}").Length - 1);
            Assert.Equal(1, text.Split("{link}").Length - 1);
            Assert.DoesNotContain("{", text.Replace("{number}", string.Empty, StringComparison.Ordinal).Replace("{link}", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
            var written = HelpdeskMailText.RatingRequest(language, 42, "https://x.test/p");
            Assert.Contains("42", written, StringComparison.Ordinal);
            Assert.EndsWith("https://x.test/p", written, StringComparison.Ordinal);
        }
    }

    [Theory]
    [Trait("requirement", "SA1")]
    [InlineData("cs-CZ", "cs")]
    [InlineData("DE_at", "de")]
    [InlineData("pt", "pt-BR")]
    [InlineData("pt-PT", "pt-BR")]
    [InlineData("zh-CN", "zh-Hans")]
    [InlineData("zh-Hans-CN", "zh-Hans")]
    [InlineData("zh-Hans-HK", "zh-Hans")]
    [InlineData("zh-TW", null)]
    [InlineData("zh-Hant", null)]
    [InlineData("ru", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_language_tag_is_matched_like_a_browser_language(string? tag, string? expected) => Assert.Equal(expected, HelpdeskMailText.Supported(tag));

    [Fact]
    [Trait("requirement", "SA1")]
    public async Task Without_a_portal_address_no_rating_mail_is_sent()
    {
        await using var host = await HostAsync();
        var (id, _) = await OpenAsync(host);
        await SolveAsync(host, id);
        Assert.Empty(host.Mailed.Sent);
    }

    private static async Task SolveAsync(HelpdeskHost host, string id, string status = "solved")
    {
        var ann = host.Client(HelpdeskHost.Ann);
        var etag = (await ann.GetAsync("/api/v1/helpdesk/tickets/" + id)).Headers.ETag!.ToString();
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/helpdesk/tickets/{id}/actions/set-status") { Content = HelpdeskHost.Json(new { status }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(request)).StatusCode);
    }
}
