using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Contracts;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;

namespace Eolent.Helpdesk.Application;

/// <summary>The data of the event <c>helpdesk.ticket.erased</c>: the id only.</summary>
/// <param name="TicketId">The ticket whose personal data was erased.</param>
public sealed record TicketErasedEventData(Guid TicketId);

/// <summary>The persistence an erasure needs: the tracked rows that hold personal data.</summary>
public interface IErasureStore
{
    /// <summary>The tracked messages of a ticket.</summary>
    Task<IReadOnlyList<TicketMessage>> GetMessagesAsync(Guid ticketId, CancellationToken cancellationToken);

    /// <summary>The tracked participants (addresses) of these messages.</summary>
    Task<IReadOnlyList<MessageParticipant>> GetParticipantsAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken);

    /// <summary>The tracked time entries of a ticket.</summary>
    Task<IReadOnlyList<TimeEntry>> GetTimeEntriesAsync(Guid ticketId, CancellationToken cancellationToken);

    /// <summary>Removes a participant row.</summary>
    void Remove(MessageParticipant participant);

    /// <summary>Up to <paramref name="limit"/> tracked tickets of a requester that are not erased yet, every status and spam included. An erased ticket is not returned again, so asking again gives the next ones.</summary>
    Task<IReadOnlyList<Ticket>> FindOfRequesterAsync(string requesterKind, Guid requesterId, int limit, CancellationToken cancellationToken);
}

/// <summary>
/// Erases the personal data of a ticket on a data-protection request (PRD D1): the subject becomes a placeholder, the files of every message (text and attachments) are removed, the addresses of
/// the participants and the <c>In-Reply-To</c> header of each message are deleted, satisfaction comments and the notes of time entries are cleared. The number, status, times, team, priority and history stay, so reports hold. A ticket that is not
/// closed is closed first (history source <c>system</c>), so that nothing is added to it later; mail to it opens a follow-up ticket. It cannot be undone. Kept on purpose: the <c>Message-ID</c> of a message (a mail-system id that makes a redelivery count once, PRD X2) and <c>CrmActivityId</c> (a reference; the CRM erases its own content).
/// </summary>
public sealed class ErasureService(IErasureStore store, ISatisfactionStore ratings, TicketService tickets, ChangeOrigin origin, IRecordFiles files, IUnitOfWork unit, IOutbox outbox, IAuditTrail audit, TimeProvider time)
{
    private const string Module = "helpdesk";

    /// <summary>What the subject of an erased ticket says.</summary>
    public const string Placeholder = "[erased]";

    /// <summary>Erases <paramref name="ticket"/> and commits. Erasing an erased ticket changes nothing.</summary>
    public async Task EraseAsync(Ticket ticket, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (ticket.ErasedAt is not null)
        {
            return;
        }

        var messages = await store.GetMessagesAsync(ticket.Id, cancellationToken).ConfigureAwait(false);
        foreach (var message in messages)
        {
            await files.RemoveAllAsync(new FileOwner(MessageBodies.OwnerType, message.Id), cancellationToken).ConfigureAwait(false);
            message.BodyFileId = null;
            message.InReplyTo = null;
        }

        foreach (var participant in await store.GetParticipantsAsync([.. messages.Select(static m => m.Id)], cancellationToken).ConfigureAwait(false))
        {
            store.Remove(participant);
        }

        if (await ratings.GetForTicketAsync(ticket.Id, cancellationToken).ConfigureAwait(false) is { } rating)
        {
            rating.Comment = null;
        }

        foreach (var entry in await store.GetTimeEntriesAsync(ticket.Id, cancellationToken).ConfigureAwait(false))
        {
            entry.Note = null;
        }

        if (!TicketStatuses.IsClosed(ticket.Status))
        {
            using (origin.BySystem())
            {
                tickets.ApplyStatus(ticket, TicketStatuses.Closed);
            }
        }

        var now = time.GetUtcNow();
        ticket.Subject = Placeholder;
        ticket.ErasedAt = now;
        ticket.UpdatedAt = now;
        audit.RecordAction(Module, "Ticket", ticket.Id.ToString(), "erase");
        outbox.Publish(HelpdeskEvents.TicketErased, new TicketErasedEventData(ticket.Id), ticket.Id.ToString());
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ConcurrencyConflictException)
        {
            // Someone changed the ticket or one of its rows at the same moment: the caller repeats the call (PRD X3). Nothing was removed, the files module takes part in this unit of work.
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }
    }
}

/// <summary>
/// Reacts to the erasure of a requester (PRD D2): <c>crm.lead.erased</c> (a lead) and <c>parties.person.erased</c> (a person) erase every ticket of that requester as in D1, one ticket per unit of work and commit. Delivery
/// is at least once and an erased ticket is not found again, so a repeat changes nothing. <c>parties.company.erased</c> needs no action: a ticket has a person, a lead or a user as its requester, never a company, so
/// a company's tickets are erased with their requesters.
/// </summary>
public sealed class RequesterErasedSubscriber(IErasureStore store, ErasureService erasure) : IEventSubscriber
{
    /// <summary>The event of the CRM that says a lead was erased.</summary>
    public const string LeadErased = "crm.lead.erased";

    /// <summary>The event of Parties that says a person was erased.</summary>
    public const string PersonErased = "parties.person.erased";

    private const int Batch = 50;

    /// <inheritdoc />
    public IReadOnlyCollection<string> EventTypes { get; } = [LeadErased, PersonErased];

    /// <inheritdoc />
    public async Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var data = envelope.Data.Deserialize<RequesterErasedEventData>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException("The erased event has no data.");
        var kind = envelope.Type == LeadErased ? RequesterKinds.Lead : RequesterKinds.Person;
        while (true)
        {
            // Each ticket is committed as erased and so leaves the query: asking again for the first batch gives the next ones, and no cursor can skip one.
            var batch = await store.FindOfRequesterAsync(kind, data.Id, Batch, cancellationToken).ConfigureAwait(false);
            foreach (var ticket in batch)
            {
                await erasure.EraseAsync(ticket, cancellationToken).ConfigureAwait(false);
            }

            if (batch.Count < Batch)
            {
                return;
            }
        }
    }
}

/// <summary>The data of the erased events of the CRM and Parties: the identifier only.</summary>
/// <param name="Id">The erased lead or person.</param>
public sealed record RequesterErasedEventData(Guid Id);
