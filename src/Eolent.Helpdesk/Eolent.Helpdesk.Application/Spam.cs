using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.Helpdesk.Application;

/// <summary>What a client sends to mark a ticket as spam (PRD T8).</summary>
/// <param name="BlockSender">Also put the address of the one who opened the ticket by e-mail on the blocked senders list (PRD CH5).</param>
public sealed record MarkSpam(bool BlockSender = false);

/// <summary>The outcome of marking a ticket as spam.</summary>
/// <param name="SenderBlocked">Whether the sender is on the blocked list now because of this call (false when it was not asked for, was already there, or the ticket did not come by e-mail).</param>
public sealed record SpamResult(bool SenderBlocked);

/// <summary>Marks tickets as spam (PRD T8): the ticket becomes <c>closed</c> and leaves the lists, and its sender can be blocked in the same unit of work.</summary>
public sealed class SpamService(TicketService tickets, IMailStore mail, ICallerAccessor callers, IUnitOfWork unit, IAuditTrail audit, IIdGenerator ids, TimeProvider time)
{
    private const string Module = "helpdesk";

    /// <summary>
    /// Closes <paramref name="ticket"/> as spam and commits, with the sender on the blocked list when asked. A closed ticket takes no change (<c>Helpdesk.Tickets.Closed</c>, 409), so one that is already
    /// closed, spam or not, is refused.
    /// </summary>
    public async Task<SpamResult> MarkAsync(Ticket ticket, MarkSpam request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(request);
        if (TicketStatuses.IsClosed(ticket.Status))
        {
            throw EolentException.Of(HelpdeskErrors.TicketClosed, 409);
        }

        var now = time.GetUtcNow();
        tickets.ApplyStatus(ticket, TicketStatuses.Closed);
        ticket.Spam = true;
        ticket.ClosedAt = now;
        audit.RecordAction(Module, "Ticket", ticket.Id.ToString(), "mark-spam");

        var blocked = false;
        if (request.BlockSender && await mail.GetOpenerKeyAsync(ticket.Id, cancellationToken).ConfigureAwait(false) is { } key && await mail.GetBlockedAsync(key, cancellationToken).ConfigureAwait(false) is null)
        {
            var row = new BlockedSender { Id = ids.NewId(), AddressKey = key, AddedAt = now, AddedBy = callers.Current?.Id };
            mail.Add(row);
            audit.RecordAction(Module, nameof(BlockedSender), row.Id.ToString(), "create");
            blocked = true;
        }

        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // Another request blocked the same sender at once: the caller repeats the call (PRD X3).
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }

        return new SpamResult(blocked);
    }
}
