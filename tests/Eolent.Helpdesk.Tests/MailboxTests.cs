using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Helpdesk.Infrastructure;
using Eolent.Kernel.Mail;
using MimeKit;

namespace Eolent.Helpdesk.Tests;

/// <summary>Support mail read from an IMAP mailbox: registering a mailbox, the job's position and failures, and the same ticket rules as the webhook (PRD CH1, X2).</summary>
public sealed class MailboxTests
{
    private const string Password = "s3cret-Pa55-word";
    private const string Stranger = "stranger@example.test";

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = HelpdeskHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        return (response, await HelpdeskHost.ReadAsync(response));
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PatchAsync(HttpClient client, string url, object body, string? version)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, url) { Content = HelpdeskHost.Json(body) };
        if (version is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", "\"" + version + "\"");
        }

        var response = await client.SendAsync(request);
        return (response, await HelpdeskHost.ReadAsync(response));
    }

    private static async Task<HelpdeskHost> HostAsync()
    {
        var host = new HelpdeskHost();
        var (response, _) = await PostAsync(host.Client(HelpdeskHost.Ann), "/api/v1/helpdesk/support-addresses", new { address = HelpdeskHost.Support });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return host;
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string name = "Support", string[]? folders = null)
    {
        var (response, body) = await PostAsync(client, "/api/v1/helpdesk/mailboxes", new { name, host = "imap.example.test", port = 993, userName = HelpdeskHost.Support, password = Password, folders });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return body.GetProperty("id").GetGuid();
    }

    private static InboundMailMessage Mail(string id, string from = Stranger, string subject = "Printer is on fire")
        => new(id, new InboundMailAddress(from, "Sender"), [new InboundMailAddress(HelpdeskHost.Support)], subject, DateTimeOffset.UtcNow, [], Text: "It smokes.");

    private static async Task<int> TicketCountAsync(HelpdeskHost host)
    {
        var count = 0;
        foreach (var status in new[] { "new", "open", "waitingForRequester", "closed" })
        {
            count += (await HelpdeskHost.ReadAsync(await host.Client(HelpdeskHost.Ann).GetAsync("/api/v1/helpdesk/tickets?filter[status]=" + status))).GetProperty("items").GetArrayLength();
        }

        return count;
    }

    [Fact]
    [Trait("requirement", "CH1")]
    public async Task An_administrator_registers_a_mailbox_and_its_password_is_never_returned_stored_in_clear_or_published()
    {
        await using var host = await HostAsync();
        var ann = host.Client(HelpdeskHost.Ann);
        var id = await RegisterAsync(ann);
        var shown = await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/mailboxes/" + id));
        Assert.Equal("active", shown.GetProperty("status").GetString());
        Assert.Equal("INBOX", Assert.Single(shown.GetProperty("folders").EnumerateArray()).GetString());
        var list = await (await ann.GetAsync("/api/v1/helpdesk/mailboxes")).Content.ReadAsStringAsync();
        Assert.Contains(id.ToString(), list, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, shown.GetRawText() + list, StringComparison.Ordinal);

        // An empty list of folders means INBOX, like none.
        var empty = await RegisterAsync(ann, "Empty", []);
        Assert.Equal("INBOX", Assert.Single((await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/mailboxes/" + empty))).GetProperty("folders").EnumerateArray()).GetString());

        var stored = await host.StoredPasswordAsync(id);
        Assert.NotEmpty(stored);
        Assert.DoesNotContain(Password, stored, StringComparison.Ordinal);
        foreach (var (_, json) in await host.OutboxAsync())
        {
            Assert.DoesNotContain(Password, json, StringComparison.Ordinal);
            Assert.DoesNotContain(stored, json, StringComparison.Ordinal);
        }

        // Only an administrator may register or read a mailbox; a bad port, host or password is refused.
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client(HelpdeskHost.Bob).GetAsync("/api/v1/helpdesk/mailboxes")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/mailboxes", new { name = "X", host = "imap.example.test", port = 0, userName = "u", password = Password })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/mailboxes", new { name = "X", host = "imap.example.test", port = 993, userName = "u", password = "" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/helpdesk/mailboxes", new { name = "X", host = "not a host", port = 993, userName = "u", password = Password })).Response.StatusCode);
    }

    [Fact]
    [Trait("requirement", "CH1")]
    [Trait("requirement", "X2")]
    public async Task The_job_starts_at_the_end_of_a_folder_opens_a_ticket_for_new_mail_once_and_keeps_its_position()
    {
        await using var host = await HostAsync();
        var ann = host.Client(HelpdeskHost.Ann);
        host.Imap.AddFolder("INBOX");
        host.Imap.Add("INBOX", Mail("<old@x>"));
        var id = await RegisterAsync(ann);

        // The first run only takes the position: mail that was there before is not read.
        await host.RunMailboxPollAsync();
        Assert.Equal(0, await TicketCountAsync(host));
        Assert.Equal(Password, host.Imap.LastPassword);
        Assert.Equal(1L, (await host.MailboxStateAsync(id, "INBOX")).LastUid);

        host.Imap.Add("INBOX", Mail("<n1@x>"));
        host.Imap.Add("INBOX", null);
        host.Imap.Add("INBOX", Mail("<n3@x>") with { To = [] });
        await host.RunMailboxPollAsync();
        Assert.Equal(1, await TicketCountAsync(host));

        // A skipped message moved the position too; a second run and a repeated Message-Id open no second ticket, also when the same mail came by the webhook first.
        Assert.Equal(4L, (await host.MailboxStateAsync(id, "INBOX")).LastUid);
        host.Imap.Add("INBOX", Mail("<n1@x>"));
        await host.RunMailboxPollAsync();
        await host.RunMailboxPollAsync();
        Assert.Equal(1, await TicketCountAsync(host));
        await host.ReceiveAsync(Mail("<n1@x>"));
        Assert.Equal(1, await TicketCountAsync(host));
        Assert.All(host.Imap.Reads, static r => Assert.Equal(("imap.example.test", 993, HelpdeskHost.Support), (r.Host, r.Port, r.User)));
    }

    [Fact]
    [Trait("requirement", "CH1")]
    public async Task A_folder_whose_uid_validity_changed_starts_again_from_its_end_and_every_chosen_folder_is_read()
    {
        await using var host = await HostAsync();
        var ann = host.Client(HelpdeskHost.Ann);
        host.Imap.AddFolder("INBOX");
        host.Imap.AddFolder("Billing");
        var id = await RegisterAsync(ann, folders: ["INBOX", "Billing", "INBOX"]);
        Assert.Equal(2, await host.FolderCountAsync(id));
        await host.RunMailboxPollAsync();
        host.Imap.Add("Billing", Mail("<b1@x>", subject: "Invoice"));
        host.Imap.ChangeValidity("INBOX", 2);
        host.Imap.Add("INBOX", Mail("<after-reset@x>"));
        await host.RunMailboxPollAsync();

        Assert.Equal(1, await TicketCountAsync(host));
        Assert.Equal(2L, (await host.MailboxStateAsync(id, "INBOX")).Validity);
    }

    [Fact]
    [Trait("requirement", "CH1")]
    public async Task A_mailbox_that_fails_five_runs_is_marked_failed_is_left_alone_and_after_it_is_switched_on_the_mail_of_the_outage_is_read_once()
    {
        await using var host = await HostAsync();
        var ann = host.Client(HelpdeskHost.Ann);
        host.Imap.AddFolder("INBOX");
        var id = await RegisterAsync(ann);
        await host.RunMailboxPollAsync();
        host.Imap.Fail = true;
        for (var i = 1; i <= 4; i++)
        {
            await host.RunMailboxPollAsync();
            Assert.Equal(("active", i), ((await host.MailboxStateAsync(id, "INBOX")).Status, (await host.MailboxStateAsync(id, "INBOX")).Failures));
        }

        host.Imap.Add("INBOX", Mail("<during-outage@x>"));
        await host.RunMailboxPollAsync();
        Assert.Equal("failed", (await host.MailboxStateAsync(id, "INBOX")).Status);
        var outbox = await host.OutboxAsync();
        var failed = Assert.Single(outbox, static m => m.Type == "helpdesk.mailbox.failed");
        Assert.Contains(id.ToString(), failed.Json, StringComparison.Ordinal);
        foreach (var (type, json) in outbox)
        {
            Assert.DoesNotContain(Password, json, StringComparison.Ordinal);
            if (type == "helpdesk.mailbox.failed")
            {
                Assert.DoesNotContain("imap.example.test", json, StringComparison.Ordinal);
                Assert.DoesNotContain(HelpdeskHost.Support, json, StringComparison.Ordinal);
            }
        }

        // A failed mailbox is not read until an administrator turns it on; the position was kept, so the mail that came meanwhile is read once.
        var reads = host.Imap.Reads.Count;
        await host.RunMailboxPollAsync();
        Assert.Equal(reads, host.Imap.Reads.Count);
        Assert.Equal(0, await TicketCountAsync(host));
        host.Imap.Fail = false;
        var shown = await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/mailboxes/" + id));
        var (response, body) = await PatchAsync(ann, "/api/v1/helpdesk/mailboxes/" + id, new { active = true }, shown.GetProperty("version").GetString());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("active", body.GetProperty("status").GetString());
        await host.RunMailboxPollAsync();
        await host.RunMailboxPollAsync();
        Assert.Equal(1, await TicketCountAsync(host));
        Assert.Equal(("active", 0), ((await host.MailboxStateAsync(id, "INBOX")).Status, (await host.MailboxStateAsync(id, "INBOX")).Failures));
    }

    [Fact]
    [Trait("requirement", "CH1")]
    public async Task One_broken_folder_does_not_stop_the_others_and_the_mailbox_fails_only_when_no_folder_can_be_read()
    {
        await using var host = await HostAsync();
        var ann = host.Client(HelpdeskHost.Ann);
        host.Imap.AddFolder("INBOX");
        host.Imap.AddFolder("Gone");
        var id = await RegisterAsync(ann, folders: ["Gone", "inbox"]);
        Assert.Equal(["INBOX", "Gone"], (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/mailboxes/" + id))).GetProperty("folders").EnumerateArray().Select(static f => f.GetString()!).Order(StringComparer.Ordinal).Reverse());
        await host.RunMailboxPollAsync();
        host.Imap.BrokenFolder = "Gone";
        host.Imap.Add("INBOX", Mail("<ok@x>"));
        for (var i = 0; i < 6; i++)
        {
            await host.RunMailboxPollAsync();
        }

        // The INBOX was read in every run, so the mailbox never failed, and the mail of the working folder became a ticket.
        Assert.Equal(("active", 0), ((await host.MailboxStateAsync(id, "INBOX")).Status, (await host.MailboxStateAsync(id, "INBOX")).Failures));
        Assert.Equal(1, await TicketCountAsync(host));

        // When every folder fails, the runs count.
        host.Imap.Fail = true;
        await host.RunMailboxPollAsync();
        Assert.Equal(1, (await host.MailboxStateAsync(id, "INBOX")).Failures);
    }

    [Fact]
    [Trait("requirement", "CH1")]
    [Trait("requirement", "CH4")]
    public async Task An_automatic_reply_that_arrives_by_imap_opens_no_ticket_and_a_long_password_fits_its_column()
    {
        await using var host = await HostAsync();
        var ann = host.Client(HelpdeskHost.Ann);
        host.Imap.AddFolder("INBOX");
        var (response, body) = await PostAsync(ann, "/api/v1/helpdesk/mailboxes", new { name = "Long", host = "imap.example.test", port = 993, userName = HelpdeskHost.Support, password = new string('p', 500) });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True((await host.StoredPasswordAsync(body.GetProperty("id").GetGuid())).Length <= 2000);
        await host.RunMailboxPollAsync();
        host.Imap.Add("INBOX", Mail("<auto@x>", subject: "Out of office: back on Monday"));
        host.Imap.Add("INBOX", Mail("<real@x>"));
        await host.RunMailboxPollAsync();
        Assert.Equal(1, await TicketCountAsync(host));
    }

    [Fact]
    [Trait("requirement", "CH1")]
    public async Task A_change_needs_the_current_version_and_new_credentials_take_the_positions_away()
    {
        await using var host = await HostAsync();
        var ann = host.Client(HelpdeskHost.Ann);
        host.Imap.AddFolder("INBOX");
        var id = await RegisterAsync(ann);
        await host.RunMailboxPollAsync();
        var shown = await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/mailboxes/" + id));
        var url = "/api/v1/helpdesk/mailboxes/" + id;
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await PatchAsync(ann, url, new { name = "Renamed" }, null)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await PatchAsync(ann, url, new { name = "Renamed" }, "stale")).Response.StatusCode);
        var (renamed, _) = await PatchAsync(ann, url, new { name = "Renamed" }, shown.GetProperty("version").GetString());
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.NotNull((await host.MailboxStateAsync(id, "INBOX")).LastUid);

        var current = await HelpdeskHost.ReadAsync(await ann.GetAsync(url));
        var (changed, body) = await PatchAsync(ann, url, new { password = "another-Pa55-word" }, current.GetProperty("version").GetString());
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.DoesNotContain("another-Pa55-word", body.GetRawText(), StringComparison.Ordinal);
        Assert.Null((await host.MailboxStateAsync(id, "INBOX")).LastUid);
    }

    [Fact]
    [Trait("requirement", "CH1")]
    public async Task Removing_a_mailbox_removes_its_folders_and_positions_and_keeps_the_tickets_that_came_from_it()
    {
        await using var host = await HostAsync();
        var ann = host.Client(HelpdeskHost.Ann);
        host.Imap.AddFolder("INBOX");
        var id = await RegisterAsync(ann);
        await host.RunMailboxPollAsync();
        host.Imap.Add("INBOX", Mail("<k1@x>"));
        await host.RunMailboxPollAsync();
        Assert.Equal(1, await TicketCountAsync(host));

        Assert.Equal(HttpStatusCode.NoContent, (await ann.DeleteAsync("/api/v1/helpdesk/mailboxes/" + id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ann.GetAsync("/api/v1/helpdesk/mailboxes/" + id)).StatusCode);
        Assert.Equal(0, await host.FolderCountAsync(id));
        Assert.Equal(1, await TicketCountAsync(host));
        Assert.Contains(await host.OutboxAsync(), static m => m.Type == "audit.entry.recorded" && m.Json.Contains("\"remove\"", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("requirement", "CH1")]
    public void A_message_of_the_server_becomes_the_neutral_message_with_a_stable_id_when_it_has_none()
    {
        var mime = new MimeMessage { Subject = "Offer" };
        mime.From.Add(new MailboxAddress("Lena", "lena@example.test"));
        mime.Headers.Remove(HeaderId.MessageId);
        mime.Body = new BodyBuilder { TextBody = "Hello" }.ToMessageBody();
        var connection = new Eolent.Helpdesk.Application.MailboxConnection("imap.example.test", 993, HelpdeskHost.Support, Password);
        var message = ImapMailboxReader.Convert(mime, connection, "INBOX", 7, 42, DateTimeOffset.UtcNow)!;

        Assert.Equal("imap:imap.example.test:INBOX:7:42", message.MessageId);
        Assert.Equal(HelpdeskHost.Support, Assert.Single(message.To).Address);
        Assert.Equal("Hello", message.Text);
        message.Validate();
        mime.From.Clear();
        Assert.Null(ImapMailboxReader.Convert(mime, connection, "INBOX", 7, 43, DateTimeOffset.UtcNow));
        Assert.DoesNotContain(Password, connection.ToString(), StringComparison.Ordinal);
    }
}
