using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;

namespace Eolent.Helpdesk.Application;

/// <summary>What a client sends to merge a ticket into another (PRD T6).</summary>
/// <param name="TargetId">The ticket that survives.</param>
public sealed record MergeTicket(Guid? TargetId);

/// <summary>The data of the event <c>helpdesk.ticket.merged</c>: ids only.</summary>
/// <param name="TicketId">The ticket that was merged and is closed now.</param>
/// <param name="IntoId">The surviving ticket.</param>
public sealed record TicketMergedEventData(Guid TicketId, Guid IntoId);

/// <summary>The persistence a merge needs: the tracked rows that move.</summary>
public interface IMergeStore
{
    /// <summary>The tracked messages of a ticket.</summary>
    Task<IReadOnlyList<TicketMessage>> GetMessagesAsync(Guid ticketId, CancellationToken cancellationToken);

    /// <summary>The tracked time entries of a ticket.</summary>
    Task<IReadOnlyList<TimeEntry>> GetTimeEntriesAsync(Guid ticketId, CancellationToken cancellationToken);

    /// <summary>The tracked links that start at the ticket or point at it.</summary>
    Task<IReadOnlyList<TicketLink>> GetLinksAsync(Guid ticketId, CancellationToken cancellationToken);
}

/// <summary>
/// Merges a ticket into another ticket of the same requester (PRD T6): its messages, time entries and links move to the surviving ticket, it becomes <c>closed</c> with a link <c>mergedInto</c> and
/// <see cref="Ticket.MergedIntoId"/>, and a later message to it is added to the survivor (<see cref="InboundMailHandler"/>). A merge is audited and cannot be undone.
/// </summary>
public sealed class MergeService(IMergeStore store, ILinkStore links, TicketService tickets, IUnitOfWork unit, IOutbox outbox, IAuditTrail audit, IIdGenerator ids, TimeProvider time)
{
    private const string Module = "helpdesk";

    /// <summary>Merges <paramref name="source"/> into the ticket <paramref name="request"/> names, commits, and returns the surviving ticket.</summary>
    public async Task<Ticket> MergeAsync(Ticket source, MergeTicket request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        if (request.TargetId is not { } targetId || targetId == source.Id)
        {
            throw new EolentValidationException([ValidationItem.Invalid("targetId")]);
        }

        var target = await tickets.FindAsync(targetId, cancellationToken).ConfigureAwait(false) ?? throw new EolentValidationException([ValidationItem.Invalid("targetId")]);
        if (TicketStatuses.IsClosed(source.Status) || TicketStatuses.IsClosed(target.Status))
        {
            throw EolentException.Of(HelpdeskErrors.TicketClosed, 409);
        }

        if (source.RequesterKind != target.RequesterKind || source.RequesterId != target.RequesterId)
        {
            throw EolentException.Of(HelpdeskErrors.MergeRequesterDiffers, 422);
        }

        var now = time.GetUtcNow();
        foreach (var message in await store.GetMessagesAsync(source.Id, cancellationToken).ConfigureAwait(false))
        {
            message.TicketId = target.Id;
        }

        foreach (var entry in await store.GetTimeEntriesAsync(source.Id, cancellationToken).ConfigureAwait(false))
        {
            entry.TicketId = target.Id;
        }

        await MoveLinksAsync(source, target, now, cancellationToken).ConfigureAwait(false);

        // The survivor is as lively as the newest message of either ticket.
        if (source.LastMessageAt > target.LastMessageAt)
        {
            target.LastMessageAt = source.LastMessageAt;
        }

        target.UpdatedAt = now;
        tickets.ApplyStatus(source, TicketStatuses.Closed);
        source.MergedIntoId = target.Id;
        links.Add(new TicketLink { Id = ids.NewId(), TicketId = source.Id, Kind = LinkKinds.MergedInto, TargetTicketId = target.Id, TargetKey = LinkService.TicketPairKey(source.Id, target.Id), CreatedAt = now });
        audit.RecordAction(Module, "Ticket", source.Id.ToString(), "merge");
        outbox.Publish(HelpdeskEvents.TicketMerged, new TicketMergedEventData(source.Id, target.Id), target.Id.ToString());
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is UniqueViolationException or ConcurrencyConflictException)
        {
            // Someone changed one of the two tickets or their links at the same moment: the caller repeats the call (PRD X3).
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }

        return target;
    }

    /// <summary>
    /// Moves the links of <paramref name="source"/> to <paramref name="target"/>: its own links start at the survivor and the links that point at it point at the survivor. A link that would join the survivor
    /// to itself, or that the survivor already has, is dropped. The twenty-link limit of PRD T5 is for what a client adds, not for what a merge brings.
    /// </summary>
    private async Task MoveLinksAsync(Ticket source, Ticket target, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var kept = (await links.GetForTicketAsync(target.Id, cancellationToken).ConfigureAwait(false)).Select(static l => (l.Kind, l.TargetKey)).ToHashSet();
        foreach (var link in await store.GetLinksAsync(source.Id, cancellationToken).ConfigureAwait(false))
        {
            if (link.Kind == LinkKinds.MergedInto)
            {
                // The tickets merged into the source now were merged into the survivor.
                if (link.TargetTicketId == source.Id)
                {
                    link.TargetTicketId = target.Id;
                    link.TargetKey = LinkService.TicketPairKey(link.TicketId, target.Id);
                }

                continue;
            }

            if (link.TicketId == source.Id)
            {
                link.TicketId = target.Id;
            }

            if (link.TargetTicketId == source.Id)
            {
                link.TargetTicketId = target.Id;
            }

            if (link.TargetTicketId is { } other)
            {
                if (other == link.TicketId)
                {
                    links.Remove(link);
                    continue;
                }

                link.TargetKey = LinkService.TicketPairKey(link.TicketId, other);
            }
            else
            {
                link.TargetKey = LinkService.RecordKey(link.TicketId, link.Module ?? string.Empty, link.EntityType ?? string.Empty, link.EntityId ?? string.Empty);
            }

            if (!kept.Add((link.Kind, link.TargetKey)))
            {
                links.Remove(link);
            }
        }
    }
}
