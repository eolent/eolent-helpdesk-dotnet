using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Persistence;

namespace Eolent.Helpdesk.Application;

/// <summary>What a requester sends to open a ticket in the portal (PRD PO1).</summary>
/// <param name="Subject">The subject, up to 255 characters.</param>
/// <param name="Body">The first message.</param>
public sealed record OpenPortalTicket(string? Subject, string? Body);

/// <summary>What a requester sends to answer a ticket in the portal.</summary>
/// <param name="Body">The text.</param>
public sealed record PortalAnswer(string? Body);

/// <summary>
/// The requester's side of the helpdesk (PRD PO1, PO2): a signed-in user who holds <c>Helpdesk.Requester</c> reads and answers their own tickets, opens new ones and marks them solved. Another person's
/// ticket is 404, never 403. Internal notes, the assignee and the audit are never shown (the endpoints return their own, smaller shapes).
/// </summary>
public sealed class PortalService(TicketService tickets, MessageService messages, ICallerAccessor callers, IUnitOfWork unit)
{
    /// <summary>The most tickets one list returns.</summary>
    public const int MaxList = 100;

    /// <summary>The caller's own tickets, newest first, at most <paramref name="limit"/>.</summary>
    public async Task<IReadOnlyList<Ticket>> ListAsync(int limit, CancellationToken cancellationToken)
    {
        var caller = Caller();
        // Every status, closed included: the requester keeps seeing what was closed. The store leaves out spam and, asked to, erased tickets, as in GetOwnAsync, before the page is cut.
        var page = await tickets.ListAsync(new TicketFilter(null, null, false, null, null, caller, Statuses: TicketStatuses.All, ExcludeErased: true), Math.Clamp(limit, 1, MaxList), null, cancellationToken).ConfigureAwait(false);
        return [.. page.Items.Where(t => Visible(t, caller))];
    }

    /// <summary>The caller's own ticket, or 404.</summary>
    public async Task<Ticket> GetOwnAsync(Guid id, CancellationToken cancellationToken)
    {
        var caller = Caller();
        var ticket = await tickets.FindAsync(id, cancellationToken).ConfigureAwait(false);
        return ticket is not null && Visible(ticket, caller) ? ticket : throw EolentException.NotFound();
    }

    /// <summary>Opens a ticket for the caller on the channel <c>portal</c>, with the first message, in one unit of work.</summary>
    public async Task<Ticket> OpenAsync(OpenPortalTicket request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caller = Caller();
        var subject = TicketService.CheckSubject(request.Subject);
        try
        {
            return await HelpdeskTransactions.RunAsync(unit, async token =>
            {
                var ticket = await tickets.AddTicketAsync(RequesterKinds.User, caller, subject, TicketChannels.Portal, null, token).ConfigureAwait(false);
                await messages.AddRequesterMessageAsync(ticket, request.Body, false, token).ConfigureAwait(false);
                await unit.CommitAsync(token).ConfigureAwait(false);
                return ticket;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }
    }

    /// <summary>The caller's answer on their ticket.</summary>
    public Task<TicketMessage> AnswerAsync(Ticket ticket, PortalAnswer request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return messages.AddRequesterMessageAsync(ticket, request.Body, true, cancellationToken);
    }

    /// <summary>The caller marks their ticket solved. A closed ticket is refused (409); a solved one stays as it is.</summary>
    public Task SolveAsync(Ticket ticket, CancellationToken cancellationToken) => tickets.SetStatusAsync(ticket, TicketStatuses.Solved, cancellationToken);

    // The one rule of what a requester sees: their own tickets (as a user), not spam, not erased.
    private static bool Visible(Ticket ticket, Guid caller) => ticket is { ErasedAt: null, Spam: false } && ticket.RequesterKind == RequesterKinds.User && ticket.RequesterId == caller;

    private Guid Caller() => callers.Current is { Kind: PrincipalKind.User } caller ? caller.Id : throw EolentException.NotFound();
}
