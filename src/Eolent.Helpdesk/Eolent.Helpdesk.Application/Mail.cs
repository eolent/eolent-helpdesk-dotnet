using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Application;

/// <summary>The names of the settings of the mail part of the module.</summary>
public static class HelpdeskMailSettings
{
    /// <summary>The secret that verifies the calls of the mail provider to the inbound endpoint (ADR 0035).</summary>
    public const string InboundSecret = "Helpdesk.Mail.InboundSecret";

    /// <summary>How many messages one address may send in an hour before it opens no tickets for an hour (PRD CH4); default 20.</summary>
    public const string LoopLimit = "Helpdesk.Mail.LoopLimit";
}

/// <summary>The names of the settings of the ticket part of the module.</summary>
public static class HelpdeskSettings
{
    /// <summary>Days a ticket stays solved before the job closes it (PRD T2); default 7.</summary>
    public const string CloseDays = "Helpdesk.Close.Days";

    /// <summary>Whether a solved ticket asks its requester for a rating (PRD SA1); default on.</summary>
    public const string SatisfactionEnabled = "Helpdesk.Satisfaction.Enabled";

    /// <summary>The address the portal is served from, for the link in the rating e-mail (PRD SA1), for example <c>https://support.example.com</c>; without it no rating e-mail is sent and the portal still asks.</summary>
    public const string PortalBaseUrl = "Helpdesk.Portal.BaseUrl";

    /// <summary>The path of the portal page in the React implementation (<c>helpdesk.portal</c> of <c>@eolent/helpdesk</c>), added to <see cref="PortalBaseUrl"/> in the rating e-mail; the API is under <c>/api/v1/helpdesk/portal</c>.</summary>
    public const string PortalPagePath = "/helpdesk/portal";

    /// <summary>The link to the portal page made from the setting <see cref="PortalBaseUrl"/>, or null when it is not set or is not a plain http or https address (no query, no fragment).</summary>
    public static string? PortalLink(string? baseUrl)
        => Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var root) && root.Scheme is "https" or "http" && string.IsNullOrEmpty(root.Query) && string.IsNullOrEmpty(root.Fragment)
            ? root.GetLeftPart(UriPartial.Path).TrimEnd('/') + PortalPagePath
            : null;

    /// <summary>The language of the e-mails the module writes itself (today the request to rate a solved ticket), a language tag such as <c>de</c> or <c>pt-BR</c>; default <c>en</c>; a language that is not one of the twelve of the platform gets English.</summary>
    public const string MailLanguage = "Helpdesk.Mail.Language";

    /// <summary>The default of <see cref="CloseDays"/>.</summary>
    public const int DefaultCloseDays = 7;
}

/// <summary>A requester as the ticket names it.</summary>
/// <param name="Kind">One of <see cref="RequesterKinds"/>.</param>
/// <param name="Id">The person, lead or user.</param>
public sealed record RequesterRef(string Kind, Guid Id);

/// <summary>
/// Finds, for the address of a sender, the Parties person or open CRM lead whose address it is, or creates a lead with the source <c>support</c> (PRD CH2), and gives back the address of a requester
/// (PRD CH3). The CRM adapter arrives with the CRM's release (the CRM's Contracts are not a package yet); until it is registered the default knows nobody, so mail that opens a new ticket is dropped
/// and mail that answers an existing ticket works as usual.
/// </summary>
public interface IRequesterDirectory
{
    /// <summary>The requester whose address is <paramref name="address"/>, created as a lead when nobody has it; null when this directory cannot say.</summary>
    Task<RequesterRef?> FindOrCreateAsync(string address, string? name, CancellationToken cancellationToken);

    /// <summary>The address to write to for a requester, or null when it has none or this directory cannot say.</summary>
    Task<string?> AddressOfAsync(string kind, Guid id, CancellationToken cancellationToken);
}

/// <summary>The directory used until a CRM adapter is registered: it knows nobody.</summary>
public sealed class NoRequesterDirectory : IRequesterDirectory
{
    /// <inheritdoc />
    public Task<RequesterRef?> FindOrCreateAsync(string address, string? name, CancellationToken cancellationToken) => Task.FromResult<RequesterRef?>(null);

    /// <inheritdoc />
    public Task<string?> AddressOfAsync(string kind, Guid id, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
}

/// <summary>The persistence the mail use cases need.</summary>
public interface IMailStore
{
    /// <summary>Whether a message with this <c>Message-ID</c> is stored (PRD X2).</summary>
    Task<bool> MessageExistsAsync(string messageId, CancellationToken cancellationToken);

    /// <summary>The ticket of the first of these <c>Message-ID</c>s that belongs to a stored message, or null.</summary>
    Task<Guid?> FindTicketByMessageIdsAsync(IReadOnlyList<string> messageIds, CancellationToken cancellationToken);

    /// <summary>The tracked ticket with this reply token, or null.</summary>
    Task<Ticket?> FindTicketByTokenAsync(string token, CancellationToken cancellationToken);

    /// <summary>Which of these comparison keys are support addresses of the tenant.</summary>
    Task<IReadOnlySet<string>> FindSupportKeysAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken);

    /// <summary>The team of the oldest of these support addresses that has one, or null (PRD CH1). The caller ignores a team that is inactive: mail then opens a ticket without a team, even when a younger address of an active team was also addressed.</summary>
    Task<Guid?> GetSupportTeamAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken);

    /// <summary>The tracked blocked sender with this key, or null.</summary>
    Task<BlockedSender?> GetBlockedAsync(string key, CancellationToken cancellationToken);

    /// <summary>The tracked loop guard row with this key, or null.</summary>
    Task<LoopGuard?> GetLoopGuardAsync(string key, CancellationToken cancellationToken);

    /// <summary>The support addresses, oldest first.</summary>
    Task<IReadOnlyList<SupportAddress>> ListSupportAddressesAsync(CancellationToken cancellationToken);

    /// <summary>One tracked support address, or null.</summary>
    Task<SupportAddress?> GetSupportAddressAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The blocked senders, oldest first.</summary>
    Task<IReadOnlyList<BlockedSender>> ListBlockedAsync(CancellationToken cancellationToken);

    /// <summary>One tracked blocked sender, or null.</summary>
    Task<BlockedSender?> GetBlockedAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The address of the sender of the first accepted inbound message of the ticket (the one who opened it by mail), or null.</summary>
    Task<string?> GetOpenerAddressAsync(Guid ticketId, CancellationToken cancellationToken);

    /// <summary>The comparison key of the sender of the first accepted inbound message of the ticket (the one who opened it by mail), or null.</summary>
    Task<string?> GetOpenerKeyAsync(Guid ticketId, CancellationToken cancellationToken);

    /// <summary>Whether this comparison key is the address of a participant of an accepted message of the ticket (one that is not <see cref="TicketMessage.FromStranger"/>).</summary>
    Task<bool> IsParticipantAsync(Guid ticketId, string key, CancellationToken cancellationToken);

    /// <summary>Starts tracking a participant.</summary>
    void Add(MessageParticipant participant);

    /// <summary>Starts tracking a support address.</summary>
    void Add(SupportAddress address);

    /// <summary>Starts tracking a blocked sender.</summary>
    void Add(BlockedSender sender);

    /// <summary>Starts tracking a loop guard row.</summary>
    void Add(LoopGuard guard);

    /// <summary>Stops tracking and deletes a support address.</summary>
    void Remove(SupportAddress address);

    /// <summary>Stops tracking and deletes a blocked sender.</summary>
    void Remove(BlockedSender sender);
}

/// <summary>The rules for addresses, tokens and subjects of mail (PRD CH2).</summary>
public static partial class TicketMail
{
    /// <summary>The longest <c>Message-ID</c> stored.</summary>
    public const int MaxMessageId = 255;

    /// <summary>The most addresses of one message that are kept.</summary>
    public const int MaxParticipants = 20;

    private const int TokenLength = 32;

    /// <summary>The comparison key of an address: trimmed and lower-cased.</summary>
    public static string Key(string address) => address.Trim().ToLowerInvariant();

    /// <summary>The reply token in the local part of an address written as <c>name+token@domain</c>, or null.</summary>
    public static string? TokenOfAddress(string address)
    {
        var at = address.LastIndexOf('@');
        var plus = at < 0 ? -1 : address.LastIndexOf('+', at);
        if (plus < 0 || at - plus - 1 != TokenLength)
        {
            return null;
        }

        var token = address.Substring(plus + 1, TokenLength).ToLowerInvariant();
        return IsToken(token) ? token : null;
    }

    /// <summary>The comparison key of the support address behind a reply address: <c>name+token@domain</c> is <c>name@domain</c>; any other address is its own key.</summary>
    public static string BaseKey(string address)
    {
        var key = Key(address);
        return TokenOfAddress(key) is { } token ? key.Replace("+" + token, string.Empty, StringComparison.Ordinal) : key;
    }

    /// <summary>The reply token in a subject written as <c>[HD:token]</c>, or null.</summary>
    public static string? TokenOfSubject(string? subject)
    {
        if (string.IsNullOrEmpty(subject))
        {
            return null;
        }

        var match = SubjectTag().Match(subject);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    /// <summary>The tag a subject carries so that an answer finds the ticket again.</summary>
    public static string SubjectTagOf(string token) => "[HD:" + token + "]";

    /// <summary>The reply-to address of a ticket for a support address: <c>name+token@domain</c>.</summary>
    public static string ReplyAddress(string supportAddress, string token)
    {
        var at = supportAddress.LastIndexOf('@');
        return supportAddress[..at] + "+" + token + supportAddress[at..];
    }

    /// <summary>
    /// Whether a subject says the mail was written by a machine (an out-of-office or delivery notice). The neutral inbound message carries no <c>Auto-Submitted</c> or <c>Precedence</c> header
    /// (ADR 0035), so this is the one sign of PRD CH4 the module can see.
    /// </summary>
    public static bool LooksAutomatic(string? subject)
        => !string.IsNullOrWhiteSpace(subject) && Automatic().IsMatch(subject);

    /// <summary>The plain text of an HTML body, for a message that has no text part. The result is stored and shown as text, never as HTML.</summary>
    public static string TextOfHtml(string html)
    {
        var withoutBlocks = Blocks().Replace(html, " ");
        var lines = Breaks().Replace(withoutBlocks, "\n");
        var plain = Tags().Replace(lines, string.Empty);
        return WebUtility.HtmlDecode(plain).Trim();
    }

    private static bool IsToken(string value) => value.All(static c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    [GeneratedRegex(@"\[HD:([0-9A-Fa-f]{32})\]", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex SubjectTag();

    [GeneratedRegex(@"^\s*(auto(matic)?(\s|-)?(reply|response)?:|out of office|undeliverable|delivery (status )?notification|mail delivery (failed|subsystem))", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex Automatic();

    [GeneratedRegex(@"<(script|style)\b[^>]*>.*?</\1\s*>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 250)]
    private static partial Regex Blocks();

    [GeneratedRegex(@"<\s*(br|/p|/div|/tr|/li)\b[^>]*>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex Breaks();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex Tags();
}

/// <summary>The data of the audit entries of the mail part: ids only; the actions below are the whole vocabulary.</summary>
public static class MailActions
{
    /// <summary>A message was stored on a ticket.</summary>
    public const string Receive = "receive";

    /// <summary>An address sent more than the loop limit in an hour and opens no tickets for an hour (PRD CH4).</summary>
    public const string LoopBlocked = "loop-blocked";

    /// <summary>A message that would open a ticket was dropped because nobody could be named its requester.</summary>
    public const string Unresolved = "unresolved";

    /// <summary>A message to a ticket marked as spam was dropped (PRD T8).</summary>
    public const string SpamDropped = "spam-dropped";

    /// <summary>A public answer was queued as an e-mail to the requester (PRD CH3).</summary>
    public const string Send = "send";
}

/// <summary>
/// The handler of the tenant's inbound mail (PRD CH1, CH2, CH4, CH5, X2): the handler of the kernel's inbound seam (ADR 0035). It runs inside the incoming-webhook helper's unit of work, which commits.
/// A message is stored once by its <c>Message-ID</c>; it answers the ticket whose token it carries (in the reply-to address or the subject), then the ticket of a message its headers name, and otherwise
/// opens a ticket if it was sent to a support address. Nothing of a message is written to a log, an event or an audit entry: only ids.
/// </summary>
public sealed class InboundMailHandler(
    IMailStore mail,
    ITeamStore teamStore,
    IMessageStore messages,
    TicketService tickets,
    ServiceLevels serviceLevels,
    MessageBodies bodies,
    IMessageTimeline timeline,
    IRequesterDirectory directory,
    ISettings settings,
    ITenantContext tenantContext,
    IOutbox outbox,
    IAuditTrail audit,
    IIdGenerator ids,
    Lazy<ITriggerRunner> triggers,
    TimeProvider time) : IInboundMailHandler
{
    private const string Module = "helpdesk";
    private const int DefaultLoopLimit = 20;
    private static readonly TimeSpan LoopWindow = TimeSpan.FromHours(1);

    /// <inheritdoc />
    public async Task HandleAsync(InboundMailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var messageId = Cut(message.MessageId);
        if (await mail.MessageExistsAsync(messageId, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var fromKey = TicketMail.Key(message.From.Address);
        var recipients = message.To.Concat(message.Cc ?? []).ToList();
        // A reply address (name+token@domain) is the support address name@domain with the ticket's token in it, so both keys are looked up.
        var recipientKeys = recipients.SelectMany(static r => new[] { TicketMail.Key(r.Address), TicketMail.BaseKey(r.Address) }).Distinct(StringComparer.Ordinal).ToList();

        // PRD CH5: a blocked sender is dropped and counted, never stored.
        if (await mail.GetBlockedAsync(fromKey, cancellationToken).ConfigureAwait(false) is { } blocked)
        {
            blocked.DroppedCount++;
            return;
        }

        // PRD CH4: the tenant's own addresses and machines are not answered; a burst from one address stops opening tickets.
        var supportKeys = await mail.FindSupportKeysAsync([.. recipientKeys, fromKey], cancellationToken).ConfigureAwait(false);
        if (supportKeys.Contains(fromKey) || TicketMail.LooksAutomatic(message.Subject))
        {
            return;
        }

        var now = time.GetUtcNow();
        var looping = await IsLoopingAsync(fromKey, now, cancellationToken).ConfigureAwait(false);

        var ticket = await FindTicketAsync(message, recipients, cancellationToken).ConfigureAwait(false);

        // A message to a merged ticket belongs to the ticket it was merged into (PRD T6); a chain of merges is followed to its end (each ticket once, so a cycle that no merge makes cannot loop).
        var seen = new HashSet<Guid>();
        while (ticket is { MergedIntoId: { } into } && seen.Add(ticket.Id))
        {
            ticket = await tickets.FindAsync(into, cancellationToken).ConfigureAwait(false);
        }

        if (ticket is { Spam: true })
        {
            // A reply to a ticket marked as spam is more of the same: it opens nothing and is not stored (PRD T8).
            audit.RecordAction(Module, "Ticket", ticket.Id.ToString(), MailActions.SpamDropped);
            return;
        }

        // The token is a bearer secret and a header can be forged, so who wrote the message is checked: the sender must be the requester or someone who already took part in the ticket (a copied colleague).
        var known = ticket is null || await IsKnownSenderAsync(ticket, fromKey, cancellationToken).ConfigureAwait(false);
        if (ticket is not null && !known && TicketStatuses.IsClosed(ticket.Status))
        {
            // A stranger's mail to a closed ticket is not a follow-up of the requester's: it is a new question, handled as mail to the support address below.
            ticket = null;
            known = true;
        }

        // PRD CH4: a looping address opens no ticket (a follow-up of a closed ticket is one); an answer to a ticket that is still open arrives.
        if (looping && (ticket is null || TicketStatuses.IsClosed(ticket.Status)))
        {
            return;
        }

        // Decided on the ticket the mail was found on, before a follow-up replaces it: a new ticket has no stored message to compare with. A mail that opens a ticket is its requester's own.
        var isRequester = ticket is null || (known && await IsRequesterAsync(ticket, fromKey, cancellationToken).ConfigureAwait(false));

        if (ticket is null)
        {
            if (!recipientKeys.Any(supportKeys.Contains))
            {
                // Not for this module: the helper has claimed the id, so the message is not looked at again.
                return;
            }

            var requester = await directory.FindOrCreateAsync(message.From.Address.Trim(), message.From.Name, cancellationToken).ConfigureAwait(false);
            if (requester is null)
            {
                audit.RecordAction(Module, "TicketMessage", ids.NewId().ToString(), MailActions.Unresolved);
                return;
            }

            // The team of the support address the mail came to owns the ticket and gives it its priority (PRD CH1, TM1).
            var teamId = await mail.GetSupportTeamAsync([.. recipientKeys.Where(supportKeys.Contains)], cancellationToken).ConfigureAwait(false);
            var found = teamId is { } teamKey ? await teamStore.GetAsync(teamKey, cancellationToken).ConfigureAwait(false) : null;
            var team = found is { Active: true } ? found : null;
            ticket = await tickets.AddTicketAsync(requester.Kind, requester.Id, Subject(message.Subject), TicketChannels.Email, null, cancellationToken, team?.DefaultPriority, null, null, null, team?.Id).ConfigureAwait(false);
        }
        else if (known && TicketStatuses.IsClosed(ticket.Status))
        {
            // PRD T2: a message to a closed ticket opens a new ticket that links back.
            ticket = await tickets.AddTicketAsync(ticket.RequesterKind, ticket.RequesterId, Subject(message.Subject), TicketChannels.Email, ticket.Id, cancellationToken).ConfigureAwait(false);
        }
        else if (known && ticket.Status is TicketStatuses.WaitingForRequester or TicketStatuses.WaitingForThirdParty or TicketStatuses.Solved)
        {
            tickets.ApplyStatus(ticket, TicketStatuses.Open);
            await tickets.MeasureBusinessAsync(ticket, false, true, cancellationToken).ConfigureAwait(false);
        }

        await StoreAsync(ticket, message, messageId, known, isRequester, now, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether the address is the requester's own: the address the directory gives, or the one the ticket was opened from.</summary>
    private async Task<bool> IsRequesterAsync(Ticket ticket, string key, CancellationToken cancellationToken)
    {
        var address = await directory.AddressOfAsync(ticket.RequesterKind, ticket.RequesterId, cancellationToken).ConfigureAwait(false);
        if (address is not null)
        {
            return TicketMail.Key(address) == key;
        }

        // A ticket just opened has no stored message yet and its first sender is the requester; otherwise the opener's address is the requester's.
        return await mail.GetOpenerKeyAsync(ticket.Id, cancellationToken).ConfigureAwait(false) is not { } opener || opener == key;
    }

    private async Task<bool> IsKnownSenderAsync(Ticket ticket, string key, CancellationToken cancellationToken)
    {
        if (await mail.IsParticipantAsync(ticket.Id, key, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        var address = await directory.AddressOfAsync(ticket.RequesterKind, ticket.RequesterId, cancellationToken).ConfigureAwait(false);
        return address is not null && TicketMail.Key(address) == key;
    }

    private async Task StoreAsync(Ticket ticket, InboundMailMessage message, string messageId, bool known, bool isRequester, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var text = message.Text is { Length: > 0 } plain ? plain : message.Html is { Length: > 0 } html ? TicketMail.TextOfHtml(html) : string.Empty;
        text = text.Trim();
        if (text.Length > MessageBodies.MaxChars)
        {
            text = text[..MessageBodies.MaxChars];
        }

        var row = new TicketMessage
        {
            Id = ids.NewId(),
            TicketId = ticket.Id,
            Direction = MessageDirections.In,
            Visibility = MessageVisibilities.Public,
            AuthorKind = AuthorKinds.Requester,
            // Only the requester's own address is the requester's word: a copied colleague is known but not the requester, and a stranger is kept apart.
            AuthorId = isRequester ? ticket.RequesterId : null,
            FromStranger = !known,
            SentAt = now,
            MessageId = messageId,
            InReplyTo = message.InReplyTo is null ? null : Cut(message.InReplyTo),
        };
        if (text.Length > 0)
        {
            row.BodyFileId = await bodies.StoreAsync(row.Id, text, cancellationToken).ConfigureAwait(false);
        }

        messages.Add(row);
        AddParticipant(row.Id, ParticipantRoles.From, message.From.Address);
        foreach (var to in message.To.Take(TicketMail.MaxParticipants - 1))
        {
            AddParticipant(row.Id, ParticipantRoles.To, to.Address);
        }

        foreach (var cc in (message.Cc ?? []).Take(Math.Max(0, TicketMail.MaxParticipants - 1 - message.To.Count)))
        {
            AddParticipant(row.Id, ParticipantRoles.Cc, cc.Address);
        }

        ticket.LastMessageAt = now;
        ticket.UpdatedAt = now;
        row.CrmActivityId = await timeline.LogAsync(ticket, row, cancellationToken).ConfigureAwait(false);
        await serviceLevels.ApplyAsync(ticket, ServiceLevelChanges.Message, cancellationToken).ConfigureAwait(false);
        audit.RecordAction(Module, "TicketMessage", row.Id.ToString(), MailActions.Receive);
        outbox.Publish(HelpdeskEvents.TicketReplied, new TicketRepliedEventData(ticket.Id, row.Id, row.Direction, row.AuthorKind), ticket.Id.ToString());
        if (isRequester)
        {
            // Only the requester's own word fires the triggers of the requester's messages; a copied colleague or a stranger does not.
            await triggers.Value.RunAsync(ticket, TriggerEvents.RequesterMessage, row.Id.ToString("N"), null, cancellationToken).ConfigureAwait(false);
        }
    }

    private void AddParticipant(Guid messageId, string role, string address)
    {
        var clean = address.Trim();
        if (clean.Length is 0 or > 320)
        {
            return;
        }

        mail.Add(new MessageParticipant { Id = ids.NewId(), MessageId = messageId, Role = role, Address = clean, AddressKey = TicketMail.Key(clean) });
    }

    private async Task<Ticket?> FindTicketAsync(InboundMailMessage message, List<InboundMailAddress> recipients, CancellationToken cancellationToken)
    {
        var tokens = recipients.Select(static r => TicketMail.TokenOfAddress(r.Address)).Append(TicketMail.TokenOfSubject(message.Subject)).Where(static t => t is not null).Distinct();
        foreach (var token in tokens)
        {
            if (await mail.FindTicketByTokenAsync(token!, cancellationToken).ConfigureAwait(false) is { } byToken)
            {
                return byToken;
            }
        }

        var references = new List<string>();
        if (message.InReplyTo is not null)
        {
            references.Add(Cut(message.InReplyTo));
        }

        references.AddRange((message.References ?? []).Select(static r => Cut(r)));
        if (references.Count == 0 || await mail.FindTicketByMessageIdsAsync(references, cancellationToken).ConfigureAwait(false) is not { } ticketId)
        {
            return null;
        }

        return await tickets.FindAsync(ticketId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Counts the message against the sender's hour; true when the sender is, or has just become, blocked for an hour (PRD CH4).</summary>
    private async Task<bool> IsLoopingAsync(string key, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var limit = await settings.GetAsync<int>(HelpdeskMailSettings.LoopLimit, new SettingContext(tenantContext.CurrentTenantId), cancellationToken).ConfigureAwait(false);
        limit = limit <= 0 ? DefaultLoopLimit : limit;
        var guard = await mail.GetLoopGuardAsync(key, cancellationToken).ConfigureAwait(false);
        if (guard is null)
        {
            guard = new LoopGuard { Id = ids.NewId(), AddressKey = key, WindowStart = now };
            mail.Add(guard);
        }

        if (guard.BlockedUntil > now)
        {
            return true;
        }

        if (now - guard.WindowStart >= LoopWindow)
        {
            guard.WindowStart = now;
            guard.Count = 0;
            guard.BlockedUntil = null;
        }

        guard.Count++;
        if (guard.Count <= limit)
        {
            return false;
        }

        guard.BlockedUntil = now + LoopWindow;
        audit.RecordAction(Module, "LoopGuard", guard.Id.ToString(), MailActions.LoopBlocked);
        return true;
    }

    private static string Subject(string? subject)
    {
        var clean = HelpdeskText.Clean(subject);
        if (clean is null)
        {
            return "(no subject)";
        }

        return clean.Length > 255 ? clean[..255] : clean;
    }

    private static string Cut(string id) => id.Trim() is { Length: > TicketMail.MaxMessageId } t ? t[..TicketMail.MaxMessageId] : id.Trim();
}

/// <summary>What a client sends to add a support address.</summary>
/// <param name="Address">A plain <c>local@domain</c> address.</param>
/// <param name="TeamId"></param>
public sealed record AddSupportAddress(string? Address, Guid? TeamId = null);

/// <summary>What a client sends to block a sender.</summary>
/// <param name="Address">A plain <c>local@domain</c> address.</param>
public sealed record AddBlockedSender(string? Address);

/// <summary>The channel settings use cases: the support addresses (PRD CH1) and the blocked senders (PRD T8, CH5).</summary>
public sealed class ChannelService(IMailStore store, TeamService teams, ICallerAccessor callers, IUnitOfWork unit, IAuditTrail audit, IIdGenerator ids, TimeProvider time)
{
    private const string Module = "helpdesk";

    /// <summary>The support addresses.</summary>
    public Task<IReadOnlyList<SupportAddress>> ListSupportAddressesAsync(CancellationToken cancellationToken) => store.ListSupportAddressesAsync(cancellationToken);

    /// <summary>Adds a support address and commits; an address already there is a conflict.</summary>
    public async Task<SupportAddress> AddSupportAddressAsync(AddSupportAddress request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var address = CheckAddress(request.Address, "address");
        var key = TicketMail.Key(address);
        if ((await store.FindSupportKeysAsync([key], cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }

        if (request.TeamId is { } teamId)
        {
            await teams.RequireActiveAsync(teamId, "teamId", cancellationToken).ConfigureAwait(false);
        }

        var row = new SupportAddress { Id = ids.NewId(), Address = address, AddressKey = key, TeamId = request.TeamId, CreatedAt = time.GetUtcNow() };
        store.Add(row);
        audit.RecordAction(Module, nameof(SupportAddress), row.Id.ToString(), "create");
        await Commit(cancellationToken).ConfigureAwait(false);
        return row;
    }

    /// <summary>Removes a support address and commits.</summary>
    public async Task RemoveSupportAddressAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await store.GetSupportAddressAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        store.Remove(row);
        audit.RecordAction(Module, nameof(SupportAddress), row.Id.ToString(), "delete");
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The blocked senders.</summary>
    public Task<IReadOnlyList<BlockedSender>> ListBlockedAsync(CancellationToken cancellationToken) => store.ListBlockedAsync(cancellationToken);

    /// <summary>Blocks a sender and commits; an address already blocked is a conflict.</summary>
    public async Task<BlockedSender> BlockAsync(AddBlockedSender request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var key = TicketMail.Key(CheckAddress(request.Address, "address"));
        if (await store.GetBlockedAsync(key, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }

        var row = new BlockedSender { Id = ids.NewId(), AddressKey = key, AddedAt = time.GetUtcNow(), AddedBy = callers.Current?.Id };
        store.Add(row);
        audit.RecordAction(Module, nameof(BlockedSender), row.Id.ToString(), "create");
        await Commit(cancellationToken).ConfigureAwait(false);
        return row;
    }

    /// <summary>Lifts a block and commits.</summary>
    public async Task UnblockAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await store.GetBlockedAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        store.Remove(row);
        audit.RecordAction(Module, nameof(BlockedSender), row.Id.ToString(), "delete");
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task Commit(CancellationToken cancellationToken)
    {
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // Two requests added the same address at once: the second one is a conflict the caller repeats (PRD X3).
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }
    }

    private static string CheckAddress(string? value, string path)
    {
        var clean = HelpdeskText.Clean(value);
        return clean is not null && MailLimits.IsAddress(clean) ? clean : throw new EolentValidationException([ValidationItem.Invalid(path)]);
    }
}
