using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Contracts;
using Eolent.Helpdesk.Domain;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;

namespace Eolent.Helpdesk.Application;

/// <summary>The position after which the next page of tickets starts.</summary>
public sealed record TicketPosition(DateTimeOffset CreatedAt, Guid Id);

/// <summary>What a list of tickets is narrowed by.</summary>
/// <param name="Status">One status, or null for every one that is not closed.</param>
/// <param name="AssigneeId">One assignee, or null.</param>
/// <param name="Unassigned">True for tickets with no assignee.</param>
/// <param name="Priority">One priority, or null.</param>
/// <param name="Category">One category code, or null.</param>
/// <param name="RequesterId">One requester, or null.</param>
/// <param name="TeamId">One team, or null.</param>
/// <param name="OverdueAt">When set, only the tickets that are overdue at this moment: not solved or closed, and past a due time that is not met (PRD DU3).</param>
/// <param name="Tag">The comparison key of one tag (<see cref="TagService.KeyOf"/>), or null.</param>
/// <param name="Statuses">Any of these statuses (a view); wins over <paramref name="Status"/> when both are set.</param>
/// <param name="Priorities">Any of these priorities (a view).</param>
/// <param name="Categories">Any of these category codes (a view).</param>
/// <param name="TeamIds">Any of these teams (a view); an empty list matches nothing.</param>
/// <param name="ExcludeErased">Leave out tickets whose personal data was erased (the portal).</param>
public sealed record TicketFilter(string? Status, Guid? AssigneeId, bool Unassigned, string? Priority, string? Category, Guid? RequesterId, DateTimeOffset? OverdueAt = null, Guid? TeamId = null, string? Tag = null, IReadOnlyCollection<string>? Statuses = null, IReadOnlyCollection<string>? Priorities = null, IReadOnlyCollection<string>? Categories = null, IReadOnlyCollection<Guid>? TeamIds = null, bool ExcludeErased = false);

/// <summary>A page of tickets, newest first.</summary>
public sealed record TicketPage(IReadOnlyList<Ticket> Items, bool HasMore);

/// <summary>What a client sends to open a ticket (PRD T1): a requester, a subject and, optionally, the rest. The first message arrives with the step that adds messages.</summary>
/// <param name="RequesterKind">One of <c>person</c>, <c>lead</c>, <c>user</c>.</param>
/// <param name="RequesterId">The requester.</param>
/// <param name="Subject">The subject, up to 255 characters.</param>
/// <param name="Priority">The priority code; <c>normal</c> when empty.</param>
/// <param name="Category">A code of the tenant's list of categories.</param>
/// <param name="CompanyId">A Parties company.</param>
/// <param name="AssigneeId">An active user who works the ticket.</param>
/// <param name="Channel"><c>agent</c> (the default) or <c>api</c>; the other channels are set by the module itself.</param>
/// <param name="TeamId">An active team; the ticket starts with the team's default priority unless <paramref name="Priority"/> is given, and an assignee must be a member of the team.</param>
public sealed record CreateTicket(string? RequesterKind, Guid? RequesterId, string? Subject, string? Priority = null, string? Category = null, Guid? CompanyId = null, Guid? AssigneeId = null, string? Channel = null, Guid? TeamId = null);

/// <summary>The fields a client may change on a ticket (PRD T4) as a merge patch: an absent field is left alone and <c>null</c> clears it. The requester, the channel, the number and the status are not here: the status has its own action.</summary>
/// <param name="Subject">The subject, up to 255 characters.</param>
/// <param name="Priority">The priority code.</param>
/// <param name="Category">A code of the tenant's list of categories; null clears it.</param>
/// <param name="AssigneeId">An active user; null clears it.</param>
/// <param name="CompanyId">A Parties company; null clears it.</param>
/// <param name="TeamId">An active team; null clears it. A change of team clears an assignee who is not a member of the new team.</param>
/// <param name="FirstResponseDueAt">When the first response is due (an ISO 8601 time); null clears it (PRD DU1).</param>
/// <param name="ResolutionDueAt">When the resolution is due; null clears it.</param>
public sealed record UpdateTicket(string? Subject, string? Priority, string? Category, Guid? AssigneeId, Guid? CompanyId, Guid? TeamId = null, DateTimeOffset? FirstResponseDueAt = null, DateTimeOffset? ResolutionDueAt = null);

/// <summary>The persistence the ticket use cases need.</summary>
public interface ITicketStore
{
    /// <summary>One tracked ticket, or null.</summary>
    Task<Ticket?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>A page of tickets.</summary>
    Task<TicketPage> ListAsync(TicketFilter filter, int limit, TicketPosition? after, CancellationToken cancellationToken);

    /// <summary>How many tickets match.</summary>
    Task<int> CountAsync(TicketFilter filter, CancellationToken cancellationToken);

    /// <summary>The changes of a ticket, oldest first.</summary>
    Task<IReadOnlyList<TicketChange>> GetHistoryAsync(Guid ticketId, CancellationToken cancellationToken);

    /// <summary>The tracked ticket with this reply token, or null.</summary>
    Task<Ticket?> FindByTokenAsync(string token, CancellationToken cancellationToken);

    /// <summary>The tenant's counter, tracked; null before the first ticket.</summary>
    Task<TicketCounter?> GetCounterAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The tracked tickets a time-based rule may fire for, after <paramref name="after"/> in id order (PRD TR3): not closed, not yet fired for by this trigger, and matching the part of the condition the database can
    /// judge (the condition's time part says which time test applies). The caller judges the rest.
    /// </summary>
    Task<IReadOnlyList<Ticket>> FindForTimeRuleAsync(Guid triggerId, TimeRuleCandidates candidates, Guid? after, int limit, CancellationToken cancellationToken);

    /// <summary>The tracked solved tickets that were solved at or before <paramref name="solvedBefore"/> (a ticket without a solved time counts from its last status change, then its last change), after <paramref name="after"/> in id order (PRD T2).</summary>
    Task<IReadOnlyList<Ticket>> FindSolvedBeforeAsync(DateTimeOffset solvedBefore, Guid? after, int limit, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new ticket.</summary>
    void Add(Ticket ticket);

    /// <summary>Starts tracking a change.</summary>
    void Add(TicketChange change);

    /// <summary>Starts tracking the tenant's first counter.</summary>
    void Add(TicketCounter counter);
}

/// <summary>The data of the events of a ticket: ids and codes only, never a subject, an address or a name (PRD M3).</summary>
/// <param name="TicketId">The ticket.</param>
public sealed record TicketEventData(Guid TicketId);

/// <summary>The data of <c>helpdesk.ticket.due-reminder</c> (PRD DU3): which due time is near. Ids and codes only.</summary>
/// <param name="TicketId">The ticket.</param>
/// <param name="TriggerId">The time-based rule that fired.</param>
/// <param name="Due"><c>firstResponse</c> or <c>resolution</c>.</param>
/// <param name="DueAt">The due time.</param>
public sealed record TicketDueReminderEventData(Guid TicketId, Guid TriggerId, string Due, DateTimeOffset DueAt);

/// <summary>The data of <c>helpdesk.ticket.created</c>.</summary>
/// <param name="TicketId">The ticket.</param>
/// <param name="Channel">Where it came from.</param>
/// <param name="TeamId">The team, or null.</param>
/// <param name="Priority">The priority code.</param>
/// <param name="Category">The category code, or null.</param>
public sealed record TicketCreatedEventData(Guid TicketId, string Channel, Guid? TeamId, string Priority, string? Category);

/// <summary>The data of the events that carry an old and a new code (status and priority).</summary>
/// <param name="TicketId">The ticket.</param>
/// <param name="From">The code before.</param>
/// <param name="To">The code after.</param>
public sealed record TicketCodeChangedEventData(Guid TicketId, string From, string To);

/// <summary>The data of <c>helpdesk.ticket.assigned</c>.</summary>
/// <param name="TicketId">The ticket.</param>
/// <param name="TeamId">The team now, or null.</param>
/// <param name="AssigneeId">The assignee now, or null.</param>
public sealed record TicketAssignedEventData(Guid TicketId, Guid? TeamId, Guid? AssigneeId);

/// <summary>The data of <c>helpdesk.ticket.replied</c>: who and which way, never the text (PRD M3).</summary>
/// <param name="TicketId">The ticket.</param>
/// <param name="MessageId">The message.</param>
/// <param name="Direction">See <see cref="MessageDirections"/>.</param>
/// <param name="AuthorKind">See <see cref="AuthorKinds"/>.</param>
public sealed record TicketRepliedEventData(Guid TicketId, Guid MessageId, string Direction, string AuthorKind);

/// <summary>The names of the events of the module (PRD section 7).</summary>
public static class HelpdeskEvents
{
    /// <summary>A ticket was opened.</summary>
    public const string TicketCreated = "helpdesk.ticket.created";

    /// <summary>The team or assignee changed.</summary>
    public const string TicketAssigned = "helpdesk.ticket.assigned";

    /// <summary>The status changed.</summary>
    public const string TicketStatusChanged = "helpdesk.ticket.status-changed";

    /// <summary>The priority changed.</summary>
    public const string TicketPriorityChanged = "helpdesk.ticket.priority-changed";

    /// <summary>The ticket moved to solved.</summary>
    public const string TicketSolved = "helpdesk.ticket.solved";

    /// <summary>A solved ticket asks its requester to rate it (PRD SA1).</summary>
    public const string TicketRatingRequested = "helpdesk.ticket.rating-requested";

    /// <summary>The requester rated the ticket (PRD SA1).</summary>
    public const string TicketRated = "helpdesk.ticket.rated";

    /// <summary>The ticket was merged into another (PRD T6).</summary>
    public const string TicketMerged = "helpdesk.ticket.merged";

    /// <summary>A ticket's personal data was erased (PRD D1).</summary>
    public const string TicketErased = "helpdesk.ticket.erased";

    /// <summary>A public message was added.</summary>
    public const string TicketReplied = "helpdesk.ticket.replied";

    /// <summary>A mailbox failed five runs in a row and was marked failed (PRD CH1); the data carries the mailbox id only.</summary>
    public const string MailboxFailed = "helpdesk.mailbox.failed";

    /// <summary>A time-based rule reminded of a due time (PRD DU3, TR3).</summary>
    public const string TicketDueReminder = "helpdesk.ticket.due-reminder";
}

/// <summary>The ticket use cases (PRD T1, T2, T4, T7, X1, X2, X3).</summary>
public sealed class TicketService(
    ITicketStore store,
    OptionService options,
    ITeamStore teams,
    BusinessHours businessHours,
    ServiceLevels serviceLevels,
    IPrincipalDirectory directory,
    ICallerAccessor callers,
    IUnitOfWork unit,
    IOutbox outbox,
    IAuditTrail audit,
    IIdGenerator ids,
    ChangeOrigin origin,
    Lazy<ITriggerRunner> triggers,
    SatisfactionService satisfaction,
    TimeProvider time) : IHelpdesk
{
    /// <summary>The names a ticket patch may carry.</summary>
    public static IReadOnlyList<string> PatchNames { get; } = ["subject", "priority", "category", "assigneeId", "companyId", "teamId", "firstResponseDueAt", "resolutionDueAt"];

    private const string Module = "helpdesk";
    private const string Entity = "Ticket";
    private const int SubjectLength = 255;

    /// <inheritdoc />
    public async Task<Guid> OpenTicketAsync(NewTicket ticket, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        var created = await CreateAsync(new CreateTicket(ticket.RequesterKind, ticket.RequesterId, ticket.Subject, ticket.Priority, ticket.Category, ticket.CompanyId, null, TicketChannels.Api), cancellationToken).ConfigureAwait(false);
        return created.Id;
    }

    /// <inheritdoc />
    public async Task<TicketInfo?> GetTicketAsync(Guid ticketId, CancellationToken cancellationToken)
    {
        var ticket = await store.GetAsync(ticketId, cancellationToken).ConfigureAwait(false);
        return ticket is null ? null : new TicketInfo(ticket.Id, ticket.Number, ticket.Status, ticket.Priority, ticket.AssigneeId);
    }

    /// <summary>Opens a ticket: checks the request, takes the next number of the tenant and commits (a race on the number or the token is repeated, PRD X3).</summary>
    public async Task<Ticket> CreateAsync(CreateTicket request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var subject = CheckSubject(request.Subject);
        var kind = request.RequesterKind?.Trim() ?? string.Empty;
        if (!RequesterKinds.All.Contains(kind))
        {
            throw new EolentValidationException([ValidationItem.Invalid("requesterKind")]);
        }

        if (request.RequesterId is not { } requester || requester == Guid.Empty)
        {
            throw new EolentValidationException([ValidationItem.Invalid("requesterId")]);
        }

        if (kind == RequesterKinds.User && !await IsActiveUserAsync(requester, cancellationToken).ConfigureAwait(false))
        {
            throw new EolentValidationException([ValidationItem.Invalid("requesterId")]);
        }

        var team = request.TeamId is { } teamId ? await RequireTeamAsync(teamId, "teamId", cancellationToken).ConfigureAwait(false) : null;
        var priority = CheckPriority(request.Priority) ?? team?.DefaultPriority ?? TicketPriorities.Normal;
        var category = await options.RequireActiveAsync(OptionKinds.Category, HelpdeskText.Clean(request.Category), "category", cancellationToken).ConfigureAwait(false);
        var assignee = request.AssigneeId is { } given ? await RequireAssigneeAsync(given, cancellationToken).ConfigureAwait(false) : (Guid?)null;
        if (team is not null && assignee is { } member && await teams.GetMemberAsync(team.Id, member, cancellationToken).ConfigureAwait(false) is null)
        {
            throw new EolentValidationException([new ValidationItem(HelpdeskErrors.AssigneeInvalid, "assigneeId", null, null)]);
        }
        var channel = HelpdeskText.Clean(request.Channel) ?? TicketChannels.Agent;
        if (channel is not (TicketChannels.Agent or TicketChannels.Api))
        {
            throw new EolentValidationException([ValidationItem.Invalid("channel")]);
        }

        try
        {
            return await HelpdeskTransactions.RunAsync(unit, async token =>
        {
            // Everything that changes is rebuilt on every attempt: a repeat starts with a clean change tracker.
            var ticket = await AddTicketAsync(kind, requester, subject, channel, null, token, priority, category, request.CompanyId, assignee, team?.Id).ConfigureAwait(false);
            await unit.CommitAsync(token).ConfigureAwait(false);
            return ticket;
        }, cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // A race on the number or the token that survived the repeats is a conflict the caller repeats, never a 500 (PRD X3).
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }
    }

    /// <summary>
    /// Opens a ticket in the caller's unit of work, without committing: takes the next number of the tenant, adds the ticket, its audit entry and its <c>created</c> event (and the assignee's change). The caller
    /// commits, and repeats the whole unit when a unique index rejects the number or the token (PRD X3). It checks nothing: the requester, the lists and the assignee are the caller's to check.
    /// </summary>
    public async Task<Ticket> AddTicketAsync(
        string requesterKind,
        Guid requesterId,
        string subject,
        string channel,
        Guid? followUpOf,
        CancellationToken cancellationToken,
        string? priority = null,
        string? category = null,
        Guid? companyId = null,
        Guid? assignee = null,
        Guid? teamId = null)
    {
        ArgumentNullException.ThrowIfNull(requesterKind);
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(channel);
        var counter = await store.GetCounterAsync(cancellationToken).ConfigureAwait(false);
        if (counter is null)
        {
            counter = new TicketCounter { Id = ids.NewId() };
            store.Add(counter);
        }

        counter.LastNumber++;
        var now = time.GetUtcNow();
        var ticket = new Ticket
        {
            Id = ids.NewId(),
            Number = counter.LastNumber,
            Subject = subject,
            RequesterKind = requesterKind,
            RequesterId = requesterId,
            CompanyId = companyId,
            Status = TicketStatuses.New,
            Priority = priority ?? TicketPriorities.Normal,
            Category = category,
            AssigneeId = assignee,
            TeamId = teamId,
            Channel = channel,
            FollowUpOfId = followUpOf,
            Token = NewToken(),
            LastMessageAt = now,
            CreatedBy = callers.Current?.Id,
            CreatedAt = now,
            UpdatedAt = now,
        };
        store.Add(ticket);
        audit.RecordAction(Module, Entity, ticket.Id.ToString(), "create");
        outbox.Publish(HelpdeskEvents.TicketCreated, new TicketCreatedEventData(ticket.Id, ticket.Channel, ticket.TeamId, ticket.Priority, ticket.Category), ticket.Id.ToString());
        if (assignee is not null)
        {
            store.Add(Change(ticket, TicketFields.Assignee, null, assignee.Value.ToString()));
            outbox.Publish(HelpdeskEvents.TicketAssigned, new TicketAssignedEventData(ticket.Id, ticket.TeamId, assignee), ticket.Id.ToString());
        }

        await serviceLevels.ApplyAsync(ticket, ServiceLevelChanges.Created, cancellationToken).ConfigureAwait(false);
        await triggers.Value.RunAsync(ticket, TriggerEvents.Created, "created", null, cancellationToken).ConfigureAwait(false);
        return ticket;
    }

    /// <summary>One tracked ticket, or null.</summary>
    public Task<Ticket?> FindAsync(Guid id, CancellationToken cancellationToken) => store.GetAsync(id, cancellationToken);

    /// <summary>One ticket, or a not found error.</summary>
    public async Task<Ticket> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>A page of tickets.</summary>
    public Task<TicketPage> ListAsync(TicketFilter filter, int limit, TicketPosition? after, CancellationToken cancellationToken) => store.ListAsync(filter, limit, after, cancellationToken);

    /// <summary>How many tickets match.</summary>
    public Task<int> CountAsync(TicketFilter filter, CancellationToken cancellationToken) => store.CountAsync(filter, cancellationToken);

    /// <summary>The changes of a ticket, oldest first.</summary>
    public Task<IReadOnlyList<TicketChange>> HistoryAsync(Guid id, CancellationToken cancellationToken) => store.GetHistoryAsync(id, cancellationToken);

    /// <summary>Changes the subject, priority, category, assignee or company by a merge patch and commits (PRD T4). A closed ticket takes no change.</summary>
    public async Task UpdateAsync(Ticket ticket, MergePatch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(patch);
        RefuseClosed(ticket);
        if (await ApplyPatchAsync(ticket, patch, cancellationToken).ConfigureAwait(false))
        {
            await triggers.Value.RunAsync(ticket, TriggerEvents.Changed, "changed:" + ids.NewId().ToString("N"), null, cancellationToken).ConfigureAwait(false);
        }

        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies a merge patch to a ticket in the caller's unit of work, without committing and without running triggers: the checks, the change rows, the events, the service levels and the audit entry (PRD T4).
    /// Returns whether anything changed. The caller has checked that the ticket is not closed.
    /// </summary>
    public async Task<bool> ApplyPatchAsync(Ticket ticket, MergePatch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(patch);
        var subject = patch.Has("subject") ? CheckSubject(patch.Apply("subject", ticket.Subject)) : ticket.Subject;
        var priority = patch.Has("priority") ? CheckPriority(patch.Apply("priority", ticket.Priority)) ?? throw new EolentValidationException([ValidationItem.Invalid("priority")]) : ticket.Priority;
        var category = patch.Has("category")
            ? await options.RequireActiveAsync(OptionKinds.Category, HelpdeskText.Clean(patch.Apply("category", ticket.Category)), "category", cancellationToken).ConfigureAwait(false)
            : ticket.Category;
        var assignee = patch.Has("assigneeId") ? await ReadAssigneeAsync(patch.Apply("assigneeId", null), cancellationToken).ConfigureAwait(false) : ticket.AssigneeId;
        var company = patch.Has("companyId") ? ReadId(patch.Apply("companyId", null), "companyId") : ticket.CompanyId;
        var team = ticket.TeamId;
        if (patch.Has("teamId"))
        {
            team = ReadId(patch.Apply("teamId", null), "teamId");
            if (team is { } wanted && team != ticket.TeamId)
            {
                await RequireTeamAsync(wanted, "teamId", cancellationToken).ConfigureAwait(false);
            }
        }

        if (team is { } owner && assignee is { } person && (assignee != ticket.AssigneeId || team != ticket.TeamId) && await teams.GetMemberAsync(owner, person, cancellationToken).ConfigureAwait(false) is null)
        {
            // An assignee is a member of the ticket's team (PRD T4): one named by the client who is not is refused; one a change of team leaves behind is cleared.
            if (patch.Has("assigneeId") && assignee != ticket.AssigneeId)
            {
                throw new EolentValidationException([new ValidationItem(HelpdeskErrors.AssigneeInvalid, "assigneeId", null, null)]);
            }

            assignee = null;
        }

        var firstDue = patch.Has("firstResponseDueAt") ? ReadTime(patch.Apply("firstResponseDueAt", null), "firstResponseDueAt") : ticket.FirstResponseDueAt;
        var resolutionDue = patch.Has("resolutionDueAt") ? ReadTime(patch.Apply("resolutionDueAt", null), "resolutionDueAt") : ticket.ResolutionDueAt;

        var changes = new List<TicketChange>();
        if (priority != ticket.Priority)
        {
            changes.Add(Change(ticket, TicketFields.Priority, ticket.Priority, priority));
            outbox.Publish(HelpdeskEvents.TicketPriorityChanged, new TicketCodeChangedEventData(ticket.Id, ticket.Priority, priority), ticket.Id.ToString());
        }

        var teamChanged = team != ticket.TeamId;
        if (teamChanged)
        {
            changes.Add(Change(ticket, TicketFields.Team, ticket.TeamId?.ToString(), team?.ToString()));
        }

        if (assignee != ticket.AssigneeId)
        {
            changes.Add(Change(ticket, TicketFields.Assignee, ticket.AssigneeId?.ToString(), assignee?.ToString()));
        }

        if (teamChanged || assignee != ticket.AssigneeId)
        {
            outbox.Publish(HelpdeskEvents.TicketAssigned, new TicketAssignedEventData(ticket.Id, team, assignee), ticket.Id.ToString());
        }

        if (category != ticket.Category)
        {
            changes.Add(Change(ticket, TicketFields.Category, ticket.Category, category));
        }

        if (company != ticket.CompanyId)
        {
            changes.Add(Change(ticket, TicketFields.Company, ticket.CompanyId?.ToString(), company?.ToString()));
        }

        if (firstDue != ticket.FirstResponseDueAt)
        {
            changes.Add(Change(ticket, TicketFields.FirstResponseDue, ticket.FirstResponseDueAt is { } f ? MergePatch.Stamp(f) : null, firstDue is { } f2 ? MergePatch.Stamp(f2) : null));
        }

        if (resolutionDue != ticket.ResolutionDueAt)
        {
            changes.Add(Change(ticket, TicketFields.ResolutionDue, ticket.ResolutionDueAt is { } r ? MergePatch.Stamp(r) : null, resolutionDue is { } r2 ? MergePatch.Stamp(r2) : null));
        }

        var priorityChanged = priority != ticket.Priority;
        var subjectChanged = subject != ticket.Subject;
        ticket.TeamId = team;
        ticket.FirstResponseDueAt = firstDue;
        ticket.ResolutionDueAt = resolutionDue;
        ticket.Subject = subject;
        ticket.Priority = priority;
        ticket.Category = category;
        ticket.AssigneeId = assignee;
        ticket.CompanyId = company;
        ticket.UpdatedAt = time.GetUtcNow();
        foreach (var change in changes)
        {
            store.Add(change);
        }

        if (teamChanged)
        {
            await serviceLevels.ApplyAsync(ticket, ServiceLevelChanges.Team, cancellationToken).ConfigureAwait(false);
        }

        if (priorityChanged)
        {
            // The provider answers after a change of priority; a due time the client set in the same patch is then the provider's to keep or move (the last to set wins, PRD DU1).
            await serviceLevels.ApplyAsync(ticket, ServiceLevelChanges.Priority, cancellationToken).ConfigureAwait(false);
        }

        audit.RecordAction(Module, Entity, ticket.Id.ToString(), "update");
        return changes.Count > 0 || subjectChanged;
    }

    /// <summary>
    /// Moves a ticket to <c>open</c>, <c>waitingForRequester</c>, <c>waitingForThirdParty</c> or <c>solved</c> (PRD T2). An agent never sets <c>new</c> or <c>closed</c>; a closed ticket takes no change.
    /// </summary>
    public async Task SetStatusAsync(Ticket ticket, string? status, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        RefuseClosed(ticket);
        if (status is null || !TicketStatuses.AgentSettable.Contains(status))
        {
            throw EolentException.Of(HelpdeskErrors.TicketStatusInvalid, 422, ("from", ticket.Status), ("to", status ?? string.Empty));
        }

        if (status == ticket.Status)
        {
            return;
        }

        await ApplyStatusChangeAsync(ticket, status, cancellationToken).ConfigureAwait(false);
        await triggers.Value.RunAsync(ticket, TriggerEvents.Changed, "changed:" + ids.NewId().ToString("N"), null, cancellationToken).ConfigureAwait(false);
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The whole of a status change without committing and without running triggers: <see cref="ApplyStatus"/>, the measured business time and the service levels. The caller has checked the status.</summary>
    public async Task ApplyStatusChangeAsync(Ticket ticket, string status, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ApplyStatus(ticket, status);
        if (status == TicketStatuses.Solved)
        {
            await satisfaction.RequestAsync(ticket, cancellationToken).ConfigureAwait(false);
        }

        await MeasureBusinessAsync(ticket, false, status == TicketStatuses.Solved || ticket.ResolutionSeconds is null, cancellationToken).ConfigureAwait(false);
        await serviceLevels.ApplyAsync(ticket, ServiceLevelChanges.Status, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets the status of a ticket in the caller's unit of work, without committing: the change, the audit entry and the events (<c>status-changed</c>, and <c>solved</c> for <c>solved</c>). The caller has checked
    /// that the ticket is not closed and that the status may be set.
    /// </summary>
    public void ApplyStatus(Ticket ticket, string status)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(status);
        var from = ticket.Status;
        var now = time.GetUtcNow();
        ticket.Status = status;
        ticket.StatusChangedAt = now;
        ticket.UpdatedAt = now;
        if (status == TicketStatuses.Solved)
        {
            ticket.SolvedAt = now;

            // The resolution time runs to the last move to solved (PRD DU4), in calendar time.
            ticket.ResolutionSeconds = Seconds(ticket.CreatedAt, now);
        }
        else if (status != TicketStatuses.Closed)
        {
            // A reopened ticket is not resolved: the value stays only for a ticket that is solved or closed.
            ticket.ResolutionSeconds = null;
        }
        else if (status == TicketStatuses.Closed)
        {
            ticket.ClosedAt = now;
        }

        store.Add(Change(ticket, TicketFields.Status, from, status));
        audit.RecordAction(Module, Entity, ticket.Id.ToString(), "set-status");
        outbox.Publish(HelpdeskEvents.TicketStatusChanged, new TicketCodeChangedEventData(ticket.Id, from, status), ticket.Id.ToString());
        if (status == TicketStatuses.Solved)
        {
            outbox.Publish(HelpdeskEvents.TicketSolved, new TicketEventData(ticket.Id), ticket.Id.ToString());
        }
    }

    /// <summary>
    /// Records the first response (PRD DU4) when <paramref name="ticket"/> has none yet: the time of the first public message from the support side and the calendar seconds since creation. A later
    /// answer changes nothing.
    /// </summary>
    public bool NoteFirstResponse(Ticket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (ticket.FirstRespondedAt is not null)
        {
            return false;
        }

        var now = time.GetUtcNow();
        ticket.FirstRespondedAt = now;
        ticket.FirstResponseSeconds = Seconds(ticket.CreatedAt, now);
        return true;
    }

    /// <summary>
    /// Records the time of the team's opening hours for what <see cref="ApplyStatus"/> and <see cref="NoteFirstResponse"/> have just measured in calendar time (PRD DU4). A value is measured once, at its event,
    /// with the hours the ticket's team has at that moment: <paramref name="firstResponse"/> is true when the first response was noted now, <paramref name="resolution"/> when the ticket was just solved or reopened
    /// (a reopened ticket loses its resolution value). A later change of the team or of its hours does not recompute anything, and a team without hours at that moment leaves the value null.
    /// </summary>
    public async Task MeasureBusinessAsync(Ticket ticket, bool firstResponse, bool resolution, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (resolution && ticket.ResolutionSeconds is null)
        {
            ticket.ResolutionBusinessSeconds = null;
            resolution = false;
        }

        if (!firstResponse && !resolution)
        {
            return;
        }

        var schedule = await businessHours.ForTeamAsync(ticket.TeamId, cancellationToken).ConfigureAwait(false);
        if (schedule is null)
        {
            ticket.ResolutionBusinessSeconds = resolution ? null : ticket.ResolutionBusinessSeconds;
            return;
        }

        if (firstResponse && ticket.FirstRespondedAt is { } responded)
        {
            ticket.FirstResponseBusinessSeconds = schedule.SecondsBetween(ticket.CreatedAt, responded);
        }

        if (resolution && ticket.SolvedAt is { } solved)
        {
            ticket.ResolutionBusinessSeconds = schedule.SecondsBetween(ticket.CreatedAt, solved);
        }
    }

    private async Task<Team> RequireTeamAsync(Guid id, string path, CancellationToken cancellationToken)
        => await teams.GetAsync(id, cancellationToken).ConfigureAwait(false) is { Active: true } team ? team : throw new EolentValidationException([ValidationItem.Invalid(path)]);

    private static long Seconds(DateTimeOffset from, DateTimeOffset to) => Math.Max(0, (long)(to - from).TotalSeconds);

    private static DateTimeOffset? ReadTime(string? text, string path)
        => text is null ? null : IsUtcText(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at.ToUniversalTime() : throw new EolentValidationException([ValidationItem.Invalid(path)]);

    // The text itself must say UTC (Z or +00:00): a time without an offset would mean the server's zone, so the same request would pass on one host and fail on another.
    private static bool IsUtcText(string text) => text.EndsWith('Z') || text.EndsWith("+00:00", StringComparison.Ordinal);

    private static void RefuseClosed(Ticket ticket)
    {
        if (TicketStatuses.IsClosed(ticket.Status))
        {
            throw EolentException.Of(HelpdeskErrors.TicketClosed, 409);
        }
    }

    private static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>The subject as the module stores it, or a validation error.</summary>
    public static string CheckSubject(string? subject)
    {
        var clean = HelpdeskText.Clean(subject);
        return clean is null || clean.Length > SubjectLength ? throw new EolentValidationException([ValidationItem.Invalid("subject")]) : clean;
    }

    private static string? CheckPriority(string? priority)
    {
        var clean = HelpdeskText.Clean(priority);
        return clean is null ? null : TicketPriorities.All.Contains(clean) ? clean : throw new EolentValidationException([ValidationItem.Invalid("priority")]);
    }

    private static Guid? ReadId(string? text, string path)
        => text is null ? null : Guid.TryParse(text, CultureInfo.InvariantCulture, out var id) && id != Guid.Empty ? id : throw new EolentValidationException([ValidationItem.Invalid(path)]);

    private TicketChange Change(Ticket ticket, string field, string? from, string? to) => new()
    {
        Id = ids.NewId(),
        TicketId = ticket.Id,
        Field = field,
        FromValue = from,
        ToValue = to,
        ChangedAt = time.GetUtcNow(),
        ChangedBy = origin.TriggerId is null ? callers.Current?.Id : null,
        TriggerId = origin.TriggerId,
        Source = origin.Source,
    };

    private async Task<bool> IsActiveUserAsync(Guid id, CancellationToken cancellationToken)
        => (await directory.GetContactsAsync([id], cancellationToken).ConfigureAwait(false)).Count > 0;

    private async Task<Guid> RequireAssigneeAsync(Guid id, CancellationToken cancellationToken)
        => await IsActiveUserAsync(id, cancellationToken).ConfigureAwait(false)
            ? id
            : throw new EolentValidationException([new ValidationItem(HelpdeskErrors.AssigneeInvalid, "assigneeId", null, null)]);

    private async Task<Guid?> ReadAssigneeAsync(string? text, CancellationToken cancellationToken)
        => ReadId(text, "assigneeId") is { } id ? await RequireAssigneeAsync(id, cancellationToken).ConfigureAwait(false) : null;
}
