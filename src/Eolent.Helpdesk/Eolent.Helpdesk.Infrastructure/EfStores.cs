using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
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
    public async Task<IReadOnlyList<Ticket>> FindSolvedBeforeAsync(DateTimeOffset solvedBefore, Guid? after, int limit, CancellationToken cancellationToken)
    {
        var query = context.Set<Ticket>().Where(t => t.Status == TicketStatuses.Solved && (t.SolvedAt ?? t.StatusChangedAt ?? t.UpdatedAt) <= solvedBefore);
        if (after is { } cursor)
        {
            query = query.Where(t => t.Id.CompareTo(cursor) > 0);
        }

        return await query.OrderBy(static t => t.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<Ticket>> FindForTimeRuleAsync(Guid triggerId, TimeRuleCandidates candidates, Guid? after, int limit, CancellationToken cancellationToken)
    {
        var c = candidates.Condition;
        var time = c.Time!;
        var now = candidates.Now;
        var query = context.Set<Ticket>().Where(t => t.Status != TicketStatuses.Closed && !context.Set<TriggerFiring>().Any(f => f.TriggerId == triggerId && f.TicketId == t.Id));
        switch (time.Kind)
        {
            case TimeKinds.BeforeDue:
                // The database prunes only on what business time cannot change: a due time still ahead. The business hours left are judged by the caller.
                query = query.Where(t => t.Status != TicketStatuses.Solved);
                query = time.Due == "firstResponse"
                    ? query.Where(t => t.FirstRespondedAt == null && t.FirstResponseDueAt > now)
                    : query.Where(t => t.ResolutionDueAt > now);
                break;
            case TimeKinds.Waiting:
                var waitingBefore = now.AddDays(-time.Days!.Value);
                query = query.Where(t => t.Status == TicketStatuses.WaitingForRequester && (t.StatusChangedAt ?? t.UpdatedAt) <= waitingBefore);
                break;
            default:
                var solvedBefore = now.AddDays(-time.Days!.Value);
                query = query.Where(t => t.Status == TicketStatuses.Solved && (t.SolvedAt ?? t.StatusChangedAt ?? t.UpdatedAt) <= solvedBefore);
                break;
        }

        if (c.Status is { } statuses)
        {
            query = query.Where(t => statuses.Contains(t.Status));
        }

        if (c.Priority is { } priorities)
        {
            query = query.Where(t => priorities.Contains(t.Priority));
        }

        if (c.Channel is { } channels)
        {
            query = query.Where(t => channels.Contains(t.Channel));
        }

        if (c.Category is { } categories)
        {
            query = query.Where(t => t.Category != null && categories.Contains(t.Category));
        }

        if (c.TeamId is { } teams)
        {
            query = query.Where(t => t.TeamId != null && teams.Contains(t.TeamId.Value));
        }

        if (c.Assigned is { } assigned)
        {
            query = query.Where(t => (t.AssigneeId != null) == assigned);
        }

        if (after is { } cursor)
        {
            query = query.Where(t => t.Id.CompareTo(cursor) > 0);
        }

        return await query.OrderBy(static t => t.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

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
    public Task<Ticket?> FindByTokenAsync(string token, CancellationToken cancellationToken) => context.Set<Ticket>().SingleOrDefaultAsync(t => t.Token == token, cancellationToken);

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
        tickets = filter.Statuses is { } statuses
            ? tickets.Where(t => statuses.Contains(t.Status))
            : filter.Status is { } status ? tickets.Where(t => t.Status == status) : tickets.Where(static t => t.Status != TicketStatuses.Closed);
        if (filter.Priorities is { } priorities)
        {
            tickets = tickets.Where(t => priorities.Contains(t.Priority));
        }

        if (filter.Categories is { } categories)
        {
            tickets = tickets.Where(t => t.Category != null && categories.Contains(t.Category));
        }

        if (filter.TeamIds is { } teamIds)
        {
            tickets = tickets.Where(t => t.TeamId != null && teamIds.Contains(t.TeamId.Value));
        }

        if (filter.AssigneeId is { } assignee)
        {
            tickets = tickets.Where(t => t.AssigneeId == assignee);
        }

        if (filter.OverdueAt is { } now)
        {
            // Overdue (PRD DU3): still being worked, and past a due time that is not met: the resolution due time, or the first-response due time while nobody has answered.
            tickets = tickets.Where(t => t.Status != TicketStatuses.Solved && t.Status != TicketStatuses.Closed
                && ((t.ResolutionDueAt != null && t.ResolutionDueAt < now) || (t.FirstResponseDueAt != null && t.FirstRespondedAt == null && t.FirstResponseDueAt < now)));
        }

        if (filter.TeamId is { } team)
        {
            tickets = tickets.Where(t => t.TeamId == team);
        }

        if (filter.Tag is { } tag)
        {
            tickets = tickets.Where(t => context.Set<TicketTag>().Any(g => g.TicketId == t.Id && g.LabelKey == tag));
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

        if (filter.ExcludeErased)
        {
            tickets = tickets.Where(static t => t.ErasedAt == null);
        }

        return tickets;
    }
}

/// <summary>The view store over the application's context.</summary>
public sealed class EfViewStore(EolentDbContext context) : IViewStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<TicketView>> ListAsync(bool activeOnly, CancellationToken cancellationToken)
    {
        var views = context.Set<TicketView>().AsNoTracking();
        if (activeOnly)
        {
            views = views.Where(static v => v.Active);
        }

        return await views.OrderBy(static v => v.Name).ThenBy(static v => v.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<TicketView?> GetAsync(Guid id, CancellationToken cancellationToken) => context.Set<TicketView>().SingleOrDefaultAsync(v => v.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<bool> NameTakenAsync(string nameKey, Guid? exceptId, CancellationToken cancellationToken)
        => context.Set<TicketView>().AnyAsync(v => v.NameKey == nameKey && (exceptId == null || v.Id != exceptId), cancellationToken);

    /// <inheritdoc />
    public void Add(TicketView view) => context.Set<TicketView>().Add(view);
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
    public async Task<MessageRows> GetAsync(Guid ticketId, bool publicOnly, bool withStrangers, int limit, MessagePosition? after, CancellationToken cancellationToken)
    {
        var messages = context.Set<TicketMessage>().AsNoTracking().Where(m => m.TicketId == ticketId);
        if (publicOnly)
        {
            messages = messages.Where(static m => m.Visibility == MessageVisibilities.Public);
        }

        if (!withStrangers)
        {
            messages = messages.Where(static m => !m.FromStranger);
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

/// <summary>The mail store over the application's context.</summary>
public sealed class EfMailStore(EolentDbContext context) : IMailStore
{
    /// <inheritdoc />
    public Task<bool> MessageExistsAsync(string messageId, CancellationToken cancellationToken) => context.Set<TicketMessage>().AnyAsync(m => m.MessageId == messageId, cancellationToken);

    /// <inheritdoc />
    public async Task<Guid?> FindTicketByMessageIdsAsync(IReadOnlyList<string> messageIds, CancellationToken cancellationToken)
    {
        var ids = messageIds.Distinct(StringComparer.Ordinal).ToList();
        var found = await context.Set<TicketMessage>().AsNoTracking().Where(m => m.MessageId != null && ids.Contains(m.MessageId)).Select(static m => new { m.MessageId, m.TicketId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        // The first id of the list that names a stored message wins: the newest reference is the closest one.
        foreach (var id in ids)
        {
            var hit = found.FirstOrDefault(f => f.MessageId == id);
            if (hit is not null)
            {
                return hit.TicketId;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public Task<Ticket?> FindTicketByTokenAsync(string token, CancellationToken cancellationToken) => context.Set<Ticket>().SingleOrDefaultAsync(t => t.Token == token, cancellationToken);

    /// <inheritdoc />
    public async Task<Guid?> GetSupportTeamAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        var wanted = keys.Distinct(StringComparer.Ordinal).ToList();
        return await context.Set<SupportAddress>().AsNoTracking().Where(a => wanted.Contains(a.AddressKey) && a.TeamId != null).OrderBy(static a => a.CreatedAt).ThenBy(static a => a.Id).Select(static a => a.TeamId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> FindSupportKeysAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        var wanted = keys.Distinct(StringComparer.Ordinal).ToList();
        var found = await context.Set<SupportAddress>().AsNoTracking().Where(a => wanted.Contains(a.AddressKey)).Select(static a => a.AddressKey).ToListAsync(cancellationToken).ConfigureAwait(false);
        return found.ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public Task<BlockedSender?> GetBlockedAsync(string key, CancellationToken cancellationToken) => context.Set<BlockedSender>().SingleOrDefaultAsync(b => b.AddressKey == key, cancellationToken);

    /// <inheritdoc />
    public Task<LoopGuard?> GetLoopGuardAsync(string key, CancellationToken cancellationToken) => context.Set<LoopGuard>().SingleOrDefaultAsync(g => g.AddressKey == key, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SupportAddress>> ListSupportAddressesAsync(CancellationToken cancellationToken)
        => await context.Set<SupportAddress>().AsNoTracking().OrderBy(static a => a.CreatedAt).ThenBy(static a => a.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<SupportAddress?> GetSupportAddressAsync(Guid id, CancellationToken cancellationToken) => context.Set<SupportAddress>().SingleOrDefaultAsync(a => a.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<BlockedSender>> ListBlockedAsync(CancellationToken cancellationToken)
        => await context.Set<BlockedSender>().AsNoTracking().OrderBy(static b => b.AddedAt).ThenBy(static b => b.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<BlockedSender?> GetBlockedAsync(Guid id, CancellationToken cancellationToken) => context.Set<BlockedSender>().SingleOrDefaultAsync(b => b.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<string?> GetOpenerKeyAsync(Guid ticketId, CancellationToken cancellationToken)
        => (await OpenerAsync(ticketId, cancellationToken).ConfigureAwait(false))?.AddressKey;

    /// <inheritdoc />
    public async Task<string?> GetOpenerAddressAsync(Guid ticketId, CancellationToken cancellationToken)
        => (await OpenerAsync(ticketId, cancellationToken).ConfigureAwait(false))?.Address;

    private async Task<MessageParticipant?> OpenerAsync(Guid ticketId, CancellationToken cancellationToken)
        => await context.Set<MessageParticipant>().AsNoTracking().Where(static p => p.Role == ParticipantRoles.From)
            .Join(context.Set<TicketMessage>().Where(m => m.TicketId == ticketId && m.Direction == MessageDirections.In && !m.FromStranger), static p => p.MessageId, static m => m.Id, static (p, m) => new { Participant = p, m.SentAt, m.Id })
            .OrderBy(static x => x.SentAt).ThenBy(static x => x.Id).Select(static x => x.Participant).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<bool> IsParticipantAsync(Guid ticketId, string key, CancellationToken cancellationToken)
        => context.Set<MessageParticipant>().AsNoTracking().Where(p => p.AddressKey == key)
            // Only the participants of accepted messages count: a message marked FromStranger came from someone the ticket did not know and vouches for nobody.
            .Join(context.Set<TicketMessage>().Where(m => m.TicketId == ticketId && !m.FromStranger), static p => p.MessageId, static m => m.Id, static (p, _) => p.Id)
            .AnyAsync(cancellationToken);

    /// <inheritdoc />
    public void Add(MessageParticipant participant) => context.Set<MessageParticipant>().Add(participant);

    /// <inheritdoc />
    public void Add(SupportAddress address) => context.Set<SupportAddress>().Add(address);

    /// <inheritdoc />
    public void Add(BlockedSender sender) => context.Set<BlockedSender>().Add(sender);

    /// <inheritdoc />
    public void Add(LoopGuard guard) => context.Set<LoopGuard>().Add(guard);

    /// <inheritdoc />
    public void Remove(SupportAddress address) => context.Set<SupportAddress>().Remove(address);

    /// <inheritdoc />
    public void Remove(BlockedSender sender) => context.Set<BlockedSender>().Remove(sender);
}

/// <summary>The link store over the application's context.</summary>
public sealed class EfLinkStore(EolentDbContext context) : ILinkStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<TicketLink>> GetForTicketAsync(Guid ticketId, CancellationToken cancellationToken)
        => await context.Set<TicketLink>().AsNoTracking().Where(l => l.TicketId == ticketId || l.TargetTicketId == ticketId).OrderBy(static l => l.CreatedAt).ThenBy(static l => l.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<int> CountOutgoingAsync(Guid ticketId, CancellationToken cancellationToken) => context.Set<TicketLink>().CountAsync(l => l.TicketId == ticketId, cancellationToken);

    /// <inheritdoc />
    public Task<bool> ExistsAsync(string kind, string targetKey, CancellationToken cancellationToken) => context.Set<TicketLink>().AnyAsync(l => l.Kind == kind && l.TargetKey == targetKey, cancellationToken);

    /// <inheritdoc />
    public Task<TicketLink?> GetAsync(Guid ticketId, Guid linkId, CancellationToken cancellationToken) => context.Set<TicketLink>().SingleOrDefaultAsync(l => l.Id == linkId && l.TicketId == ticketId, cancellationToken);

    /// <inheritdoc />
    public void Add(TicketLink link) => context.Set<TicketLink>().Add(link);

    /// <inheritdoc />
    public void Remove(TicketLink link) => context.Set<TicketLink>().Remove(link);
}

/// <summary>The merge store over the application's context.</summary>
public sealed class EfMergeStore(EolentDbContext context) : IMergeStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<TicketMessage>> GetMessagesAsync(Guid ticketId, CancellationToken cancellationToken)
        => await context.Set<TicketMessage>().Where(m => m.TicketId == ticketId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<TimeEntry>> GetTimeEntriesAsync(Guid ticketId, CancellationToken cancellationToken)
        => await context.Set<TimeEntry>().Where(e => e.TicketId == ticketId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<TicketLink>> GetLinksAsync(Guid ticketId, CancellationToken cancellationToken)
        => await context.Set<TicketLink>().Where(l => l.TicketId == ticketId || l.TargetTicketId == ticketId).ToListAsync(cancellationToken).ConfigureAwait(false);
}

/// <summary>The erasure store over the application's context.</summary>
public sealed class EfErasureStore(EolentDbContext context) : IErasureStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<TicketMessage>> GetMessagesAsync(Guid ticketId, CancellationToken cancellationToken)
        => await context.Set<TicketMessage>().Where(m => m.TicketId == ticketId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MessageParticipant>> GetParticipantsAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken)
        => await context.Set<MessageParticipant>().Where(p => messageIds.Contains(p.MessageId)).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Ticket>> FindOfRequesterAsync(string requesterKind, Guid requesterId, int limit, CancellationToken cancellationToken)
    {
        var tickets = context.Set<Ticket>().Where(t => t.RequesterKind == requesterKind && t.RequesterId == requesterId && t.ErasedAt == null);
        return await tickets.OrderBy(static t => t.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TimeEntry>> GetTimeEntriesAsync(Guid ticketId, CancellationToken cancellationToken)
        => await context.Set<TimeEntry>().Where(e => e.TicketId == ticketId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public void Remove(MessageParticipant participant) => context.Set<MessageParticipant>().Remove(participant);
}

/// <summary>The team store over the application's context.</summary>
public sealed class EfTeamStore(EolentDbContext context) : ITeamStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<Team>> ListAsync(CancellationToken cancellationToken)
        => await context.Set<Team>().AsNoTracking().OrderBy(static t => t.Name).ThenBy(static t => t.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<Team?> GetAsync(Guid id, CancellationToken cancellationToken) => context.Set<Team>().SingleOrDefaultAsync(t => t.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<bool> NameTakenAsync(string name, Guid? exceptId, CancellationToken cancellationToken)
    {
        var key = name.ToLowerInvariant();
        return context.Set<Team>().AnyAsync(t => t.NameKey == key && (exceptId == null || t.Id != exceptId), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TeamMember>> GetMembersAsync(IReadOnlyCollection<Guid> teamIds, CancellationToken cancellationToken)
        => await context.Set<TeamMember>().AsNoTracking().Where(m => teamIds.Contains(m.TeamId)).OrderBy(static m => m.AddedAt).ThenBy(static m => m.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> TeamIdsOfAsync(Guid userId, CancellationToken cancellationToken)
        => await context.Set<TeamMember>().AsNoTracking().Where(m => m.UserId == userId).Select(static m => m.TeamId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<TeamMember?> GetMemberAsync(Guid teamId, Guid userId, CancellationToken cancellationToken) => context.Set<TeamMember>().SingleOrDefaultAsync(m => m.TeamId == teamId && m.UserId == userId, cancellationToken);

    /// <inheritdoc />
    public void Add(Team team) => context.Set<Team>().Add(team);

    /// <inheritdoc />
    public void Add(TeamMember member) => context.Set<TeamMember>().Add(member);

    /// <inheritdoc />
    public void Remove(TeamMember member) => context.Set<TeamMember>().Remove(member);
}

/// <summary>The rating store over the application's context.</summary>
public sealed class EfSatisfactionStore(EolentDbContext context) : ISatisfactionStore
{
    /// <inheritdoc />
    public Task<SatisfactionRating?> GetForTicketAsync(Guid ticketId, CancellationToken cancellationToken)
        => context.Set<SatisfactionRating>().SingleOrDefaultAsync(r => r.TicketId == ticketId, cancellationToken);

    /// <inheritdoc />
    public void Add(SatisfactionRating rating) => context.Set<SatisfactionRating>().Add(rating);
}

/// <summary>The time store over the application's context.</summary>
public sealed class EfTimeStore(EolentDbContext context) : ITimeStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<TimeEntry>> ListAsync(TimeFilter filter, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var entries = context.Set<TimeEntry>().AsNoTracking();
        if (filter.TicketId is { } ticket)
        {
            entries = entries.Where(e => e.TicketId == ticket);
        }

        if (filter.UserId is { } user)
        {
            entries = entries.Where(e => e.UserId == user);
        }

        if (filter.From is { } from)
        {
            entries = entries.Where(e => e.WorkDate >= from);
        }

        if (filter.To is { } to)
        {
            entries = entries.Where(e => e.WorkDate <= to);
        }

        return await entries.OrderByDescending(static e => e.WorkDate).ThenByDescending(static e => e.CreatedAt).ThenBy(static e => e.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<TimeEntry?> GetAsync(Guid id, CancellationToken cancellationToken) => context.Set<TimeEntry>().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);

    /// <inheritdoc />
    public void Add(TimeEntry entry) => context.Set<TimeEntry>().Add(entry);

    /// <inheritdoc />
    public void Remove(TimeEntry entry) => context.Set<TimeEntry>().Remove(entry);
}


/// <summary>The knowledge base store over the application's context.</summary>
public sealed class EfArticleStore(EolentDbContext context) : IArticleStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<ArticleCategory>> ListCategoriesAsync(CancellationToken cancellationToken)
        => await context.Set<ArticleCategory>().AsNoTracking().OrderBy(static c => c.SortOrder).ThenBy(static c => c.CreatedAt).ThenBy(static c => c.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<ArticleCategory?> GetCategoryAsync(Guid id, CancellationToken cancellationToken) => context.Set<ArticleCategory>().SingleOrDefaultAsync(c => c.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<bool> HasMoreOpenArticleAsync(Guid categoryId, int rank, CancellationToken cancellationToken)
    {
        var tooOpen = ArticleVisibilities.All.Where(v => ArticleVisibilities.Rank(v) > rank).ToList();
        return context.Set<Article>().AnyAsync(a => a.CategoryId == categoryId && tooOpen.Contains(a.Visibility), cancellationToken);
    }

    /// <inheritdoc />
    public void Add(ArticleCategory category) => context.Set<ArticleCategory>().Add(category);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Article>> ListAsync(ArticleFilter filter, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var articles = context.Set<Article>().AsNoTracking();
        if (filter.Visibilities is { } visibilities)
        {
            var allowed = visibilities.ToList();
            articles = articles.Where(a => allowed.Contains(a.Visibility));
        }

        if (filter.PublishedOnly)
        {
            articles = articles.Where(static a => a.State == ArticleStates.Published);
        }

        if (filter.State is { } state)
        {
            articles = articles.Where(a => a.State == state);
        }

        if (filter.CategoryId is { } category)
        {
            articles = articles.Where(a => a.CategoryId == category);
        }

        foreach (var term in filter.Terms)
        {
            var t = term;
            articles = articles.Where(a => a.SearchText != null && a.SearchText.Contains(t));
        }

        var preferred = filter.PreferredLanguage;
        return await articles
            .OrderBy(a => a.Language == preferred ? 0 : 1)
            .ThenBy(static a => a.Title)
            .ThenBy(static a => a.Id)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Article>> FindCandidatesAsync(IReadOnlyCollection<string>? visibilities, IReadOnlyList<string> terms, int minMatches, string? preferredLanguage, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(terms);
        if (terms.Count == 0)
        {
            return [];
        }

        var articles = context.Set<Article>().AsNoTracking().Where(static a => a.State == ArticleStates.Published && a.SearchText != null);
        if (visibilities is not null)
        {
            var allowed = visibilities.ToList();
            articles = articles.Where(a => allowed.Contains(a.Visibility));
        }

        // The number of words the article holds, as one sum of 0/1 terms the database can count and sort by.
        var parameter = Expression.Parameter(typeof(Article), "a");
        var search = Expression.Property(parameter, nameof(Article.SearchText));
        var contains = typeof(string).GetMethod(nameof(string.Contains), [typeof(string)])!;
        Expression matches = Expression.Constant(0);
        foreach (var term in terms)
        {
            var one = Expression.Condition(Expression.Call(search, contains, Expression.Constant(term)), Expression.Constant(1), Expression.Constant(0));
            matches = Expression.Add(matches, one);
        }

        var count = Expression.Lambda<Func<Article, int>>(matches, parameter);
        var enough = Expression.Lambda<Func<Article, bool>>(Expression.GreaterThanOrEqual(matches, Expression.Constant(Math.Max(1, minMatches))), parameter);
        return await articles
            .Where(enough)
            .OrderBy(a => a.Language == preferredLanguage ? 0 : 1)
            .ThenByDescending(count)
            .ThenBy(static a => a.Id)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task CountAsync(Guid articleId, ArticleCounter counter, CancellationToken cancellationToken)
    {
        if (context.Database.IsRelational())
        {
            // One statement in the database: no lost count when two readers come at once, and the row's version stays, so an editor's change does not conflict.
            var rows = context.Set<Article>().Where(a => a.Id == articleId);
            _ = counter switch
            {
                ArticleCounter.Views => await rows.ExecuteUpdateAsync(s => s.SetProperty(a => a.Views, a => a.Views + 1), cancellationToken).ConfigureAwait(false),
                ArticleCounter.HelpfulYes => await rows.ExecuteUpdateAsync(s => s.SetProperty(a => a.HelpfulYes, a => a.HelpfulYes + 1), cancellationToken).ConfigureAwait(false),
                _ => await rows.ExecuteUpdateAsync(s => s.SetProperty(a => a.HelpfulNo, a => a.HelpfulNo + 1), cancellationToken).ConfigureAwait(false),
            };
            return;
        }

        var article = await context.Set<Article>().SingleAsync(a => a.Id == articleId, cancellationToken).ConfigureAwait(false);
        switch (counter)
        {
            case ArticleCounter.Views:
                article.Views++;
                break;
            case ArticleCounter.HelpfulYes:
                article.HelpfulYes++;
                break;
            default:
                article.HelpfulNo++;
                break;
        }
    }

    /// <inheritdoc />
    public Task<Article?> GetAsync(Guid id, CancellationToken cancellationToken) => context.Set<Article>().SingleOrDefaultAsync(a => a.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<Article?> GetBySlugAsync(string language, string slug, CancellationToken cancellationToken)
        => context.Set<Article>().SingleOrDefaultAsync(a => a.Language == language && a.Slug == slug, cancellationToken);

    /// <inheritdoc />
    public Task<bool> SlugTakenAsync(string language, string slug, Guid? exceptId, CancellationToken cancellationToken)
        => context.Set<Article>().AnyAsync(a => a.Language == language && a.Slug == slug && (exceptId == null || a.Id != exceptId), cancellationToken);

    /// <inheritdoc />
    public void Add(Article article) => context.Set<Article>().Add(article);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ArticleVersion>> ListVersionsAsync(Guid articleId, CancellationToken cancellationToken)
        => await context.Set<ArticleVersion>().AsNoTracking().Where(v => v.ArticleId == articleId).OrderByDescending(static v => v.PublishedAt).ThenBy(static v => v.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<ArticleVersion?> GetVersionAsync(Guid articleId, Guid versionId, CancellationToken cancellationToken)
        => context.Set<ArticleVersion>().AsNoTracking().SingleOrDefaultAsync(v => v.ArticleId == articleId && v.Id == versionId, cancellationToken);

    /// <inheritdoc />
    public Task<bool> IsVersionFileAsync(Guid articleId, Guid fileId, CancellationToken cancellationToken)
        => context.Set<ArticleVersion>().AnyAsync(v => v.ArticleId == articleId && v.BodyFileId == fileId, cancellationToken);

    /// <inheritdoc />
    public void Add(ArticleVersion version) => context.Set<ArticleVersion>().Add(version);
}

/// <summary>The saved replies in the module's database (PRD SR1).</summary>
public sealed class EfSavedReplyStore(EolentDbContext context) : ISavedReplyStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<SavedReply>> ListAsync(bool activeOnly, Guid? teamId, CancellationToken cancellationToken)
    {
        var replies = context.Set<SavedReply>().AsNoTracking();
        if (activeOnly)
        {
            replies = replies.Where(static r => r.Active);
        }

        if (teamId is { } team)
        {
            replies = replies.Where(r => r.TeamId == null || r.TeamId == team);
        }

        return await replies.OrderBy(static r => r.TeamId != null).ThenBy(static r => r.ScopeKey).ThenBy(static r => r.Name).ThenBy(static r => r.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<SavedReply?> GetAsync(Guid id, CancellationToken cancellationToken) => context.Set<SavedReply>().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<bool> NameTakenAsync(string scopeKey, string nameKey, Guid? exceptId, CancellationToken cancellationToken)
        => context.Set<SavedReply>().AnyAsync(r => r.ScopeKey == scopeKey && r.NameKey == nameKey && (exceptId == null || r.Id != exceptId), cancellationToken);

    /// <inheritdoc />
    public void Add(SavedReply reply) => context.Set<SavedReply>().Add(reply);
}

/// <summary>The tags of tickets in the module's database (PRD T4).</summary>
public sealed class EfTagStore(EolentDbContext context) : ITagStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<TicketTag>> GetForTicketAsync(Guid ticketId, CancellationToken cancellationToken)
        => await context.Set<TicketTag>().Where(t => t.TicketId == ticketId).OrderBy(static t => t.CreatedAt).ThenBy(static t => t.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<TicketTag?> GetAsync(Guid ticketId, string labelKey, CancellationToken cancellationToken)
        => context.Set<TicketTag>().SingleOrDefaultAsync(t => t.TicketId == ticketId && t.LabelKey == labelKey, cancellationToken);

    /// <inheritdoc />
    public void Add(TicketTag tag) => context.Set<TicketTag>().Add(tag);

    /// <inheritdoc />
    public void Remove(TicketTag tag) => context.Set<TicketTag>().Remove(tag);
}

/// <summary>The triggers in the module's database (PRD TR1).</summary>
public sealed class EfTriggerStore(EolentDbContext context) : ITriggerStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<Trigger>> ListAsync(CancellationToken cancellationToken)
        => await context.Set<Trigger>().AsNoTracking().OrderBy(static t => t.SortOrder).ThenBy(static t => t.Name).ThenBy(static t => t.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<Trigger?> GetAsync(Guid id, CancellationToken cancellationToken) => context.Set<Trigger>().SingleOrDefaultAsync(t => t.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<bool> NameTakenAsync(string nameKey, Guid? exceptId, CancellationToken cancellationToken)
        => context.Set<Trigger>().AnyAsync(t => t.NameKey == nameKey && (exceptId == null || t.Id != exceptId), cancellationToken);

    /// <inheritdoc />
    public async Task<int> NextSortOrderAsync(CancellationToken cancellationToken)
        => (await context.Set<Trigger>().Select(static t => (int?)t.SortOrder).MaxAsync(cancellationToken).ConfigureAwait(false) ?? 0) + 10;

    /// <inheritdoc />
    public void Add(Trigger trigger) => context.Set<Trigger>().Add(trigger);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Trigger>> ListEnabledAsync(string eventName, CancellationToken cancellationToken)
        => await context.Set<Trigger>().Where(t => t.Enabled && t.Event == eventName).OrderBy(static t => t.SortOrder).ThenBy(static t => t.Name).ThenBy(static t => t.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool> FiringExistsAsync(Guid triggerId, Guid ticketId, string key, CancellationToken cancellationToken)
        => context.Set<TriggerFiring>().Local.Any(f => f.TriggerId == triggerId && f.TicketId == ticketId && f.FiringKey == key)
            || await context.Set<TriggerFiring>().AnyAsync(f => f.TriggerId == triggerId && f.TicketId == ticketId && f.FiringKey == key, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(TriggerFiring firing) => context.Set<TriggerFiring>().Add(firing);
}


/// <summary>The report store over the application's context: read-only projections, no tracking.</summary>
public sealed class EfReportStore(EolentDbContext context) : IReportStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportTicket>> TicketsAsync(ReportQuery query, ReportDate placedBy, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var (start, end) = (query.FromInstant, query.ToInstant);
        var tickets = Filter(query);
        tickets = placedBy switch
        {
            ReportDate.Created => tickets.Where(t => t.CreatedAt >= start && t.CreatedAt < end),
            ReportDate.Solved => tickets.Where(t => t.SolvedAt >= start && t.SolvedAt < end),
            ReportDate.FirstResponded => tickets.Where(t => t.FirstRespondedAt >= start && t.FirstRespondedAt < end),
            _ => tickets.Where(t => (t.FirstResponseDueAt >= start && t.FirstResponseDueAt < end) || (t.ResolutionDueAt >= start && t.ResolutionDueAt < end)),
        };
        return await tickets.OrderBy(static t => t.CreatedAt).ThenBy(static t => t.Id).Take(limit)
            .Select(static t => new ReportTicket(t.Id, t.Channel, t.Status, t.CreatedAt, t.SolvedAt, t.FirstResponseDueAt, t.ResolutionDueAt, t.FirstRespondedAt, t.FirstResponseSeconds, t.ResolutionSeconds, t.FirstResponseBusinessSeconds, t.ResolutionBusinessSeconds))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<(int FirstResponse, int Resolution)> OverdueAsync(ReportQuery query, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var open = Filter(query).Where(static t => t.Status != TicketStatuses.Solved && t.Status != TicketStatuses.Closed);
        var first = await open.CountAsync(t => t.FirstRespondedAt == null && t.FirstResponseDueAt < now, cancellationToken).ConfigureAwait(false);
        var resolution = await open.CountAsync(t => t.ResolutionDueAt < now, cancellationToken).ConfigureAwait(false);
        return (first, resolution);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportRating>> RatingsAsync(ReportQuery query, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var (start, end) = (query.FromInstant, query.ToInstant);
        var rows = await (from r in context.Set<SatisfactionRating>().AsNoTracking()
                          join t in Filter(query) on r.TicketId equals t.Id
                          where r.Score != null && r.RatedAt >= start && r.RatedAt < end
                          orderby r.RatedAt descending, r.Id
                          select new { r.TicketId, r.Score, r.Comment, r.RatedAt })
            .Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(static r => new ReportRating(r.TicketId, r.Score!, r.Comment, r.RatedAt!.Value))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BacklogTicket>> BacklogTicketsAsync(ReportQuery query, DateTimeOffset until, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return await Candidates(query, until).OrderBy(static t => t.CreatedAt).ThenBy(static t => t.Id).Take(limit)
            .Select(static t => new BacklogTicket(t.Id, t.CreatedAt, t.Status, t.TeamId)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BacklogChange>> BacklogChangesAsync(ReportQuery query, DateTimeOffset until, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return await (from c in context.Set<TicketChange>().AsNoTracking()
                      join t in Candidates(query, until) on c.TicketId equals t.Id
                      where c.Field == TicketFields.Status || c.Field == TicketFields.Team
                      orderby c.ChangedAt, c.Id
                      select new BacklogChange(c.TicketId, c.Field, c.FromValue, c.ToValue, c.ChangedAt))
            .Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportTime>> TimeAsync(ReportQuery query, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var (first, last) = (query.From, query.To);
        return await (from e in context.Set<TimeEntry>().AsNoTracking()
                      join t in Filter(query) on e.TicketId equals t.Id
                      where e.WorkDate >= first && e.WorkDate <= last
                      orderby e.WorkDate, e.Id
                      select new ReportTime(e.UserId, t.TeamId, t.CompanyId, e.Billable, e.Minutes))
            .Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    // Tickets that can have been open on a day of the range or now: created before the later of its end and now and not closed before its start (a closed ticket stays closed).
    private IQueryable<Ticket> Candidates(ReportQuery query, DateTimeOffset end)
    {
        var start = query.FromInstant;
        return Filter(query).Where(t => t.CreatedAt < end && (t.ClosedAt == null || t.ClosedAt >= start));
    }

    // The tickets a report may count: not spam, not merged away, not erased; then the filters of the query.
    private IQueryable<Ticket> Filter(ReportQuery query)
    {
        var tickets = context.Set<Ticket>().AsNoTracking().Where(static t => !t.Spam && t.MergedIntoId == null && t.ErasedAt == null);
        if (query.TeamId is { } team)
        {
            tickets = tickets.Where(t => t.TeamId == team);
        }

        if (query.AssigneeId is { } assignee)
        {
            tickets = tickets.Where(t => t.AssigneeId == assignee);
        }

        if (query.Category is { } category)
        {
            tickets = tickets.Where(t => t.Category == category);
        }

        if (query.Channel is { } channel)
        {
            tickets = tickets.Where(t => t.Channel == channel);
        }

        if (query.CompanyId is { } company)
        {
            tickets = tickets.Where(t => t.CompanyId == company);
        }

        return tickets;
    }
}

/// <summary>The store of mailboxes and their folders (PRD E4).</summary>
public sealed class EfMailboxStore(EolentDbContext context) : IMailboxStore
{
    /// <inheritdoc />
    public Task<Mailbox?> GetAsync(Guid id, CancellationToken cancellationToken) => context.Set<Mailbox>().SingleOrDefaultAsync(m => m.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Mailbox>> ListAsync(CancellationToken cancellationToken)
        => await context.Set<Mailbox>().AsNoTracking().OrderBy(static m => m.Name).ThenBy(static m => m.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Mailbox>> ListActiveAsync(int max, CancellationToken cancellationToken)
        => await context.Set<Mailbox>().AsNoTracking().Where(static m => m.Status == MailboxStatuses.Active).OrderBy(static m => m.LastPolledAt == null ? 0 : 1).ThenBy(static m => m.LastPolledAt).ThenBy(static m => m.Id).Take(max).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MailboxFolder>> GetFoldersAsync(Guid mailboxId, CancellationToken cancellationToken)
        => await context.Set<MailboxFolder>().Where(f => f.MailboxId == mailboxId).OrderBy(static f => f.Name).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<string>>> GetFolderNamesAsync(IReadOnlyCollection<Guid> mailboxIds, CancellationToken cancellationToken)
    {
        var rows = await context.Set<MailboxFolder>().AsNoTracking().Where(f => mailboxIds.Contains(f.MailboxId)).OrderBy(static f => f.Name).Select(static f => new { f.MailboxId, f.Name }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.GroupBy(static r => r.MailboxId).ToDictionary(static g => g.Key, static g => (IReadOnlyList<string>)[.. g.Select(static r => r.Name)]);
    }

    /// <inheritdoc />
    public Task<MailboxFolder?> GetFolderAsync(Guid id, CancellationToken cancellationToken) => context.Set<MailboxFolder>().SingleOrDefaultAsync(f => f.Id == id, cancellationToken);

    /// <inheritdoc />
    public void Add(Mailbox mailbox) => context.Set<Mailbox>().Add(mailbox);

    /// <inheritdoc />
    public void Add(MailboxFolder folder) => context.Set<MailboxFolder>().Add(folder);

    /// <inheritdoc />
    public void Remove(Mailbox mailbox) => context.Set<Mailbox>().Remove(mailbox);

    /// <inheritdoc />
    public void Remove(MailboxFolder folder) => context.Set<MailboxFolder>().Remove(folder);
}
