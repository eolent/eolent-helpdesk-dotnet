using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Contracts;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;

namespace Eolent.Helpdesk.Application;

/// <summary>What a client sends to answer a ticket (PRD M1).</summary>
/// <param name="Body">The text, 1 to 100 000 characters.</param>
/// <param name="Status">The status the ticket takes with the answer; without it a <c>new</c> or <c>open</c> ticket moves to <c>waitingForRequester</c> (PRD T2).</param>
/// <param name="Cc">Up to 10 addresses to copy on the e-mail of the answer (PRD CH3, ADR 0032); a colleague who answers from a copied address is part of the conversation.</param>
/// <param name="SeenUntil">The ticket's <c>lastMessageAt</c> as the composer saw it when it opened (PRD AS5); when a message arrived since (a public answer, a note, a message of the requester or one that came by mail; compared to the millisecond), the answer is refused with 409 and the agent reads the new message first. Without it nothing is checked.</param>
public sealed record AddMessage(string? Body, string? Status = null, IReadOnlyList<string>? Cc = null, DateTimeOffset? SeenUntil = null);

/// <summary>What a client sends to add an internal note (PRD M1): the text only; a note never changes the status.</summary>
/// <param name="Body">The text, 1 to 100 000 characters.</param>
public sealed record AddNote(string? Body);

/// <summary>A message with its text, for the one who reads the conversation.</summary>
/// <param name="Message">The row.</param>
/// <param name="Body">The text, or null when it was erased.</param>
public sealed record MessageView(TicketMessage Message, string? Body);

/// <summary>The position after which the next page of messages starts.</summary>
public sealed record MessagePosition(DateTimeOffset SentAt, Guid Id);

/// <summary>A page of messages, oldest first.</summary>
/// <param name="Items">The rows.</param>
/// <param name="HasMore">Whether more follow.</param>
public sealed record MessageRows(IReadOnlyList<TicketMessage> Items, bool HasMore);

/// <summary>A page of messages with their text, oldest first.</summary>
/// <param name="Items">The messages.</param>
/// <param name="HasMore">Whether more follow.</param>
public sealed record MessagePage(IReadOnlyList<MessageView> Items, bool HasMore);

/// <summary>The persistence the message use cases need.</summary>
public interface IMessageStore
{
    /// <summary>A page of the messages of a ticket, oldest first; <paramref name="publicOnly"/> leaves the internal notes out and <paramref name="withStrangers"/> false leaves out the messages of strangers.</summary>
    Task<MessageRows> GetAsync(Guid ticketId, bool publicOnly, bool withStrangers, int limit, MessagePosition? after, CancellationToken cancellationToken);

    /// <summary>Starts tracking a message.</summary>
    void Add(TicketMessage message);
}

/// <summary>
/// Puts a public message on the CRM timeline of the requester and the company (PRD M4). The CRM adapter that does it arrives with the CRM's release; the default does nothing and returns no activity.
/// A note is never passed to it.
/// </summary>
public interface IMessageTimeline
{
    /// <summary>Logs a public message of <paramref name="ticket"/> and returns the id of the activity, or null when nothing was logged. It joins the caller's unit of work.</summary>
    Task<Guid?> LogAsync(Ticket ticket, TicketMessage message, CancellationToken cancellationToken);
}

/// <summary>The timeline used until a CRM adapter is registered: it logs nothing.</summary>
public sealed class NoMessageTimeline : IMessageTimeline
{
    /// <inheritdoc />
    public Task<Guid?> LogAsync(Ticket ticket, TicketMessage message, CancellationToken cancellationToken) => Task.FromResult<Guid?>(null);
}

/// <summary>
/// The text of a message is a file of the message in the files module (PRD M2, ADR 0029), not a column of its row. The text is never logged, never put in an event, an audit entry or an exception message.
/// Storing joins the caller's unit of work.
/// </summary>
public sealed class MessageBodies(IRecordFiles files)
{
    /// <summary>The audit resource type the files of a message belong to.</summary>
    public const string OwnerType = "Helpdesk.TicketMessage";

    /// <summary>The name of the file of a body.</summary>
    public const string FileName = "body.txt";

    /// <summary>The most characters of a body.</summary>
    public const int MaxChars = 100_000;

    /// <summary>Stores <paramref name="text"/> as the body of <paramref name="messageId"/> and returns the file.</summary>
    public async Task<Guid> StoreAsync(Guid messageId, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        await using (stream.ConfigureAwait(false))
        {
            var file = await files.AddAsync(new FileOwner(OwnerType, messageId), new FileUpload(FileName, stream), cancellationToken).ConfigureAwait(false);
            return file.Id;
        }
    }

    /// <summary>The body of <paramref name="message"/>, or null when it has none (or was erased). Opening it is an audit entry of the files module.</summary>
    public async Task<string?> ReadAsync(TicketMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.BodyFileId is not { } fileId)
        {
            return null;
        }

        var opened = await files.OpenAsync(new FileOwner(OwnerType, message.Id), fileId, cancellationToken).ConfigureAwait(false);
        if (opened is null)
        {
            return null;
        }

        await using (opened.ConfigureAwait(false))
        {
            using var reader = new StreamReader(opened.Content, Encoding.UTF8);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>The message use cases (PRD M1, M2, M3, T2).</summary>
public sealed class MessageService(
    IMessageStore store,
    TicketService ticketService,
    MessageBodies bodies,
    IMessageTimeline timeline,
    MailOut mailOut,
    ServiceLevels serviceLevels,
    ICallerAccessor callers,
    IUnitOfWork unit,
    IOutbox outbox,
    IAuditTrail audit,
    IIdGenerator ids,
    Lazy<ITriggerRunner> triggers,
    SatisfactionService satisfaction,
    TimeProvider time)
{
    private const string Module = "helpdesk";
    private const string Entity = "TicketMessage";

    /// <summary>
    /// Adds a public answer from the support side (PRD M1) and commits: the text becomes a file of the message, the ticket's last-message time moves, and a <c>new</c> or <c>open</c> ticket goes to
    /// <c>waitingForRequester</c> unless the answer names another status (PRD T2). A closed ticket takes no answer.
    /// </summary>
    public async Task<TicketMessage> ReplyAsync(Ticket ticket, AddMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(request);
        var text = CheckBody(request.Body);
        RefuseClosed(ticket);
        if (request.SeenUntil is { } seen && ToMilliseconds(ticket.LastMessageAt) > ToMilliseconds(seen))
        {
            throw EolentException.Of(HelpdeskErrors.MessageCollision, 409);
        }

        var status = HelpdeskText.Clean(request.Status);
        if (status is not null && !TicketStatuses.AgentSettable.Contains(status))
        {
            throw EolentException.Of(HelpdeskErrors.TicketStatusInvalid, 422, ("from", ticket.Status), ("to", status));
        }

        // Without a named status the answer moves a new or open ticket to waiting for the requester; any other status stays.
        status ??= ticket.Status is TicketStatuses.New or TicketStatuses.Open ? TicketStatuses.WaitingForRequester : null;
        var copies = MailOut.CheckCopies(request.Cc);
        var message = await NewMessageAsync(ticket, MessageVisibilities.Public, text, cancellationToken).ConfigureAwait(false);
        // The answer is stored whether or not it can be e-mailed (no address, own support desk, no mail module): it is always shown in the ticket (PRD M5).
        _ = await mailOut.SendAsync(ticket, message, text, copies, cancellationToken).ConfigureAwait(false);
        var statusChanged = status is not null && status != ticket.Status;
        if (status is not null && statusChanged)
        {
            ticketService.ApplyStatus(ticket, status);
            if (status == TicketStatuses.Solved)
            {
                await satisfaction.RequestAsync(ticket, cancellationToken).ConfigureAwait(false);
            }
        }

        var first = ticketService.NoteFirstResponse(ticket);
        await ticketService.MeasureBusinessAsync(ticket, first, statusChanged && (ticket.Status == TicketStatuses.Solved || ticket.ResolutionSeconds is null), cancellationToken).ConfigureAwait(false);
        await serviceLevels.ApplyAsync(ticket, ServiceLevelChanges.Message, cancellationToken).ConfigureAwait(false);
        message.CrmActivityId = await timeline.LogAsync(ticket, message, cancellationToken).ConfigureAwait(false);
        outbox.Publish(HelpdeskEvents.TicketReplied, new TicketRepliedEventData(ticket.Id, message.Id, message.Direction, message.AuthorKind), ticket.Id.ToString());
        await triggers.Value.RunAsync(ticket, TriggerEvents.SupportMessage, message.Id.ToString("N"), null, cancellationToken).ConfigureAwait(false);
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return message;
    }

    /// <summary>A browser keeps a time to the millisecond, so the collision check (PRD AS5) compares both sides at that precision.</summary>
    private static long ToMilliseconds(DateTimeOffset value) => value.ToUnixTimeMilliseconds();

    /// <summary>
    /// Adds the requester's own answer from the portal (PRD PO1): a public message that comes in, authored by the requester. It moves a ticket that waits or is solved back to <c>open</c>, runs the
    /// requester-message triggers, and commits unless <paramref name="commit"/> is false (a new ticket's first message commits with the ticket). A closed ticket takes none.
    /// </summary>
    public async Task<TicketMessage> AddRequesterMessageAsync(Ticket ticket, string? body, bool commit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        var text = CheckBody(body);
        RefuseClosed(ticket);
        var now = time.GetUtcNow();
        var message = new TicketMessage
        {
            Id = ids.NewId(),
            TicketId = ticket.Id,
            Direction = MessageDirections.In,
            Visibility = MessageVisibilities.Public,
            AuthorKind = AuthorKinds.Requester,
            AuthorId = callers.Current?.Id,
            SentAt = now,
        };
        message.BodyFileId = await bodies.StoreAsync(message.Id, text, cancellationToken).ConfigureAwait(false);
        store.Add(message);
        if (ticket.Status is TicketStatuses.WaitingForRequester or TicketStatuses.WaitingForThirdParty or TicketStatuses.Solved)
        {
            ticketService.ApplyStatus(ticket, TicketStatuses.Open);
            await ticketService.MeasureBusinessAsync(ticket, false, true, cancellationToken).ConfigureAwait(false);
        }

        ticket.LastMessageAt = now;
        ticket.UpdatedAt = now;
        await serviceLevels.ApplyAsync(ticket, ServiceLevelChanges.Message, cancellationToken).ConfigureAwait(false);
        message.CrmActivityId = await timeline.LogAsync(ticket, message, cancellationToken).ConfigureAwait(false);
        audit.RecordAction(Module, Entity, message.Id.ToString(), "portal-reply");
        outbox.Publish(HelpdeskEvents.TicketReplied, new TicketRepliedEventData(ticket.Id, message.Id, message.Direction, message.AuthorKind), ticket.Id.ToString());
        await triggers.Value.RunAsync(ticket, TriggerEvents.RequesterMessage, message.Id.ToString("N"), null, cancellationToken).ConfigureAwait(false);
        if (commit)
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return message;
    }

    /// <summary>Adds an internal note written by a trigger in the caller's unit of work, without committing (PRD TR1): the author is the system, never the caller.</summary>
    public async Task<TicketMessage> AddAutomaticNoteAsync(Ticket ticket, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        var message = await NewMessageAsync(ticket, MessageVisibilities.Internal, CheckBody(text), cancellationToken, automatic: true).ConfigureAwait(false);
        return message;
    }

    /// <summary>
    /// Adds a public answer written by a trigger (PRD TR1, SR1) in the caller's unit of work, without committing, or null when nothing is sent (the ticket is closed, or the text is empty or too long): the author is the system, the answer is mailed like an agent's (never for a note, never to the
    /// tenant's own desk) and put on the CRM timeline. The status is left alone and the answer does not count as the first response by a person.
    /// </summary>
    public async Task<TicketMessage?> AddAutomaticReplyAsync(Ticket ticket, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        // An earlier action of the same rule may have closed the ticket, and a template may come out empty or too long: that skips this one send and never throws, so the rule is not switched off for it.
        var body = text?.Trim();
        if (TicketStatuses.IsClosed(ticket.Status) || string.IsNullOrEmpty(body) || body.Length > MessageBodies.MaxChars)
        {
            return null;
        }

        var message = await NewMessageAsync(ticket, MessageVisibilities.Public, body, cancellationToken, automatic: true).ConfigureAwait(false);
        _ = await mailOut.SendAsync(ticket, message, body, [], cancellationToken).ConfigureAwait(false);
        message.CrmActivityId = await timeline.LogAsync(ticket, message, cancellationToken).ConfigureAwait(false);
        outbox.Publish(HelpdeskEvents.TicketReplied, new TicketRepliedEventData(ticket.Id, message.Id, message.Direction, message.AuthorKind), ticket.Id.ToString());
        return message;
    }

    /// <summary>Adds an internal note (PRD M1) and commits. A note is not sent, not shown to the requester, not logged on the CRM timeline and does not change the status.</summary>
    public async Task<TicketMessage> NoteAsync(Ticket ticket, AddNote request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(request);
        var text = CheckBody(request.Body);
        RefuseClosed(ticket);
        var message = await NewMessageAsync(ticket, MessageVisibilities.Internal, text, cancellationToken).ConfigureAwait(false);
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return message;
    }

    /// <summary>
    /// A page of the messages of a ticket with their text, oldest first; the notes only when <paramref name="includeNotes"/> (the support side). Opening a text is an audit entry of the files module, so a
    /// page is small on purpose.
    /// </summary>
    public async Task<MessagePage> ReadAsync(Guid ticketId, bool includeNotes, int limit, MessagePosition? after, CancellationToken cancellationToken, bool withStrangers = true)
    {
        var rows = await store.GetAsync(ticketId, !includeNotes, withStrangers, limit, after, cancellationToken).ConfigureAwait(false);
        var views = new List<MessageView>(rows.Items.Count);
        foreach (var row in rows.Items)
        {
            views.Add(new MessageView(row, await bodies.ReadAsync(row, cancellationToken).ConfigureAwait(false)));
        }

        return new MessagePage(views, rows.HasMore);
    }

    private async Task<TicketMessage> NewMessageAsync(Ticket ticket, string visibility, string text, CancellationToken cancellationToken, bool automatic = false)
    {
        var now = time.GetUtcNow();
        var message = new TicketMessage
        {
            Id = ids.NewId(),
            TicketId = ticket.Id,
            Direction = MessageDirections.Out,
            Visibility = visibility,
            AuthorKind = automatic ? AuthorKinds.System : callers.Current?.Kind == PrincipalKind.User ? AuthorKinds.User : AuthorKinds.Agent,
            AuthorId = automatic ? null : callers.Current?.Id,
            SentAt = now,
        };
        message.BodyFileId = await bodies.StoreAsync(message.Id, text, cancellationToken).ConfigureAwait(false);
        store.Add(message);
        ticket.LastMessageAt = now;
        ticket.UpdatedAt = now;
        audit.RecordAction(Module, Entity, message.Id.ToString(), visibility == MessageVisibilities.Public ? "reply" : "note");
        return message;
    }

    private static string CheckBody(string? body)
    {
        var text = body?.Trim();
        return string.IsNullOrEmpty(text) || text.Length > MessageBodies.MaxChars ? throw new EolentValidationException([ValidationItem.Invalid("body")]) : text;
    }

    private static void RefuseClosed(Ticket ticket)
    {
        if (TicketStatuses.IsClosed(ticket.Status))
        {
            throw EolentException.Of(HelpdeskErrors.TicketClosed, 409);
        }
    }
}
