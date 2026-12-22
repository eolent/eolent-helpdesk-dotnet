using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Application;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Helpdesk.Infrastructure;

/// <summary>The ticket store over the application's context; the data layer's tenant filter decides what exists.</summary>
public sealed class EfTicketStore(EolentDbContext context) : ITicketStore
{
    /// <inheritdoc />
    public Task<Ticket?> GetAsync(Guid id, CancellationToken cancellationToken) => context.Set<Ticket>().SingleOrDefaultAsync(t => t.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<TicketPage> ListAsync(TicketFilter filter, int limit, TicketPosition? after, CancellationToken cancellationToken)
    {
        var items = Filter(filter).AsNoTracking();
        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = items.Where(t => t.CreatedAt < at || (t.CreatedAt == at && t.Id.CompareTo(id) < 0));
        }

        var page = await items.OrderByDescending(static t => t.CreatedAt).ThenByDescending(static t => t.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new TicketPage(page.Take(limit).ToList(), page.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(TicketFilter filter, CancellationToken cancellationToken) => Filter(filter).CountAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<TicketChange>> GetHistoryAsync(Guid ticketId, CancellationToken cancellationToken)
        => await context.Set<TicketChange>().AsNoTracking().Where(c => c.TicketId == ticketId).OrderBy(static c => c.ChangedAt).ThenBy(static c => c.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<TicketCounter?> GetCounterAsync(CancellationToken cancellationToken) => context.Set<TicketCounter>().SingleOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public void Add(Ticket ticket) => context.Set<Ticket>().Add(ticket);

    /// <inheritdoc />
    public void Add(TicketChange change) => context.Set<TicketChange>().Add(change);

    /// <inheritdoc />
    public void Add(TicketCounter counter) => context.Set<TicketCounter>().Add(counter);

    private IQueryable<Ticket> Filter(TicketFilter filter)
    {
        // A spam ticket leaves every view (PRD T8).
        var tickets = context.Set<Ticket>().Where(static t => !t.Spam);
        tickets = filter.Status is { } status ? tickets.Where(t => t.Status == status) : tickets.Where(static t => t.Status != TicketStatuses.Closed);
        if (filter.AssigneeId is { } assignee)
        {
            tickets = tickets.Where(t => t.AssigneeId == assignee);
        }

        if (filter.Unassigned)
        {
            tickets = tickets.Where(static t => t.AssigneeId == null);
        }

        if (filter.Priority is { } priority)
        {
            tickets = tickets.Where(t => t.Priority == priority);
        }

        if (filter.Category is { } category)
        {
            tickets = tickets.Where(t => t.Category == category);
        }

        if (filter.RequesterId is { } requester)
        {
            tickets = tickets.Where(t => t.RequesterId == requester);
        }

        return tickets;
    }
}

/// <summary>The option store over the application's context.</summary>
public sealed class EfOptionStore(EolentDbContext context) : IOptionStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<OptionValue>> GetAsync(string kind, CancellationToken cancellationToken)
    {
        await context.Set<OptionValue>().Where(o => o.Kind == kind).LoadAsync(cancellationToken).ConfigureAwait(false);
        return [.. context.Set<OptionValue>().Local.Where(o => o.Kind == kind).OrderBy(static o => o.Position).ThenBy(static o => o.Code, StringComparer.Ordinal)];
    }

    /// <inheritdoc />
    public Task<OptionValue?> FindAsync(Guid id, CancellationToken cancellationToken) => context.Set<OptionValue>().SingleOrDefaultAsync(o => o.Id == id, cancellationToken);

    /// <inheritdoc />
    public void Add(OptionValue value) => context.Set<OptionValue>().Add(value);
}

/// <summary>The message store over the application's context.</summary>
public sealed class EfMessageStore(EolentDbContext context) : IMessageStore
{
    /// <inheritdoc />
    public async Task<MessageRows> GetAsync(Guid ticketId, bool publicOnly, int limit, MessagePosition? after, CancellationToken cancellationToken)
    {
        var messages = context.Set<TicketMessage>().AsNoTracking().Where(m => m.TicketId == ticketId);
        if (publicOnly)
        {
            messages = messages.Where(static m => m.Visibility == MessageVisibilities.Public);
        }

        if (after is not null)
        {
            var (at, id) = (after.SentAt, after.Id);
            messages = messages.Where(m => m.SentAt > at || (m.SentAt == at && m.Id.CompareTo(id) > 0));
        }

        var page = await messages.OrderBy(static m => m.SentAt).ThenBy(static m => m.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new MessageRows(page.Take(limit).ToList(), page.Count > limit);
    }

    /// <inheritdoc />
    public void Add(TicketMessage message) => context.Set<TicketMessage>().Add(message);
}
