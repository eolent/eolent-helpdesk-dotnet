using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.Helpdesk.Application;

/// <summary>
/// What a ticket must look like for a trigger to run (PRD TR1). Every property that is present must hold; a list holds when the ticket has any of its values. An absent property is not looked at.
/// </summary>
/// <param name="Status">Any of these statuses.</param>
/// <param name="Priority">Any of these priorities.</param>
/// <param name="Category">Any of these category codes.</param>
/// <param name="Channel">Any of these channels.</param>
/// <param name="TeamId">Any of these teams.</param>
/// <param name="Assigned">True: the ticket has an assignee; false: it has none.</param>
/// <param name="Tag">The ticket has any of these tags (without regard to case).</param>
/// <param name="SubjectContains">The subject contains this text (without regard to case).</param>
/// <param name="Time">The time test of a time-based rule (PRD TR3); only the triggers of the <c>time</c> event have one.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TriggerCondition(
    IReadOnlyList<string>? Status = null,
    IReadOnlyList<string>? Priority = null,
    IReadOnlyList<string>? Category = null,
    IReadOnlyList<string>? Channel = null,
    IReadOnlyList<Guid>? TeamId = null,
    bool? Assigned = null,
    IReadOnlyList<string>? Tag = null,
    string? SubjectContains = null,
    TimeCondition? Time = null);

/// <summary>The kinds of time test of a time-based rule (PRD TR3).</summary>
public static class TimeKinds
{
    /// <summary>The ticket is within <c>hours</c> business hours of a due time that is not met (<c>due</c>: firstResponse or resolution).</summary>
    public const string BeforeDue = "beforeDue";

    /// <summary>The ticket has been in <c>waitingForRequester</c> for <c>days</c> days.</summary>
    public const string Waiting = "waiting";

    /// <summary>The ticket has been <c>solved</c> for <c>days</c> days.</summary>
    public const string Solved = "solved";

    /// <summary>The kinds.</summary>
    public static readonly string[] All = [BeforeDue, Waiting, Solved];
}

/// <summary>The time part of the condition of a time-based rule (PRD TR3): <c>kind</c> with its <c>due</c> and <c>hours</c> (beforeDue) or <c>days</c> (waiting, solved).</summary>
/// <param name="Kind">See <see cref="TimeKinds"/>.</param>
/// <param name="Due"><c>firstResponse</c> or <c>resolution</c>, for <c>beforeDue</c> only.</param>
/// <param name="Hours">1 to 10000 business hours of the ticket's team (round the clock without opening hours), for <c>beforeDue</c> only.</param>
/// <param name="Days">1 to 365 calendar days, for <c>waiting</c> and <c>solved</c> only.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TimeCondition(string? Kind, string? Due = null, int? Hours = null, int? Days = null);

/// <summary>What <see cref="ITicketStore.FindForTimeRuleAsync"/> looks for.</summary>
/// <param name="Condition">The condition of the rule; its <c>Time</c> is set.</param>
/// <param name="Now">The time of the run.</param>
public sealed record TimeRuleCandidates(TriggerCondition Condition, DateTimeOffset Now);

/// <summary>The kinds of action a trigger has (PRD TR1).</summary>
public static class TriggerActionTypes
{
    /// <summary>Set the status (<c>value</c>: open, waitingForRequester, waitingForThirdParty or solved).</summary>
    public const string SetStatus = "setStatus";

    /// <summary>Set the priority (<c>value</c>).</summary>
    public const string SetPriority = "setPriority";

    /// <summary>Set the category (<c>value</c>); without a value it is cleared.</summary>
    public const string SetCategory = "setCategory";

    /// <summary>Set the team (<c>teamId</c>); without one it is cleared.</summary>
    public const string SetTeam = "setTeam";

    /// <summary>Set the assignee (<c>userId</c>); without one it is cleared.</summary>
    public const string SetAssignee = "setAssignee";

    /// <summary>Give an unassigned ticket the next available member of its team by turns, as the CRM keeps the order (PRD AS3); <c>teamId</c>, when given, sets the team first. Nothing happens when the ticket has an assignee or no team.</summary>
    public const string AssignNext = "assignNext";

    /// <summary>Set a due time (<c>due</c>: firstResponse or resolution; <c>businessHours</c> from now in the team's calendar).</summary>
    public const string SetDue = "setDue";

    /// <summary>Add a tag (<c>label</c>).</summary>
    public const string AddTag = "addTag";

    /// <summary>Remove a tag (<c>label</c>).</summary>
    public const string RemoveTag = "removeTag";

    /// <summary>Add an internal note (<c>text</c>).</summary>
    public const string AddNote = "addNote";

    /// <summary>Send a saved reply to the requester (<c>savedReplyId</c>).</summary>
    public const string SendSavedReply = "sendSavedReply";

    /// <summary>Notify users (<c>userIds</c>) or the members of a team (<c>teamId</c>) with a short <c>text</c>, by e-mail, one mail per person (the in-app channel waits for the kernel).</summary>
    public const string Notify = "notify";

    /// <summary>All of them.</summary>
    public static readonly string[] All = [SetStatus, SetPriority, SetCategory, SetTeam, SetAssignee, AssignNext, SetDue, AddTag, RemoveTag, AddNote, SendSavedReply, Notify];
}

/// <summary>One action of a trigger; which properties are used depends on <paramref name="Type"/> (see <see cref="TriggerActionTypes"/>).</summary>
/// <param name="Type">The kind of action.</param>
/// <param name="Value">A status, a priority or a category code.</param>
/// <param name="TeamId">A team.</param>
/// <param name="UserId">A user.</param>
/// <param name="UserIds">Users to notify.</param>
/// <param name="Due">firstResponse or resolution.</param>
/// <param name="BusinessHours">Business hours from now, 1 to 10 000.</param>
/// <param name="Label">A tag.</param>
/// <param name="Text">The text of a note or of a notification, up to 1000 characters.</param>
/// <param name="SavedReplyId">A saved reply.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TriggerAction(
    string? Type,
    string? Value = null,
    Guid? TeamId = null,
    Guid? UserId = null,
    IReadOnlyList<Guid>? UserIds = null,
    string? Due = null,
    int? BusinessHours = null,
    string? Label = null,
    string? Text = null,
    Guid? SavedReplyId = null);

/// <summary>What a client sends to make a trigger (PRD TR1).</summary>
/// <param name="Name">The name, 1 to 100 characters, unique without regard to case.</param>
/// <param name="Event">created, changed, requesterMessage or supportMessage.</param>
/// <param name="SortOrder">The place in the order; the default is after the last one.</param>
/// <param name="Enabled">Whether it runs; the default is true.</param>
/// <param name="Condition">What a ticket must look like; the default matches every ticket.</param>
/// <param name="Actions">One to ten actions, in the order they run.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateTrigger(string? Name, string? Event, int? SortOrder = null, bool? Enabled = null, TriggerCondition? Condition = null, IReadOnlyList<TriggerAction>? Actions = null);

/// <summary>What a client sends to change a trigger; an absent property is left alone. Switching it on clears the reason it was switched off.</summary>
/// <param name="Name">The new name.</param>
/// <param name="Event">The new event.</param>
/// <param name="SortOrder">The new place.</param>
/// <param name="Enabled">Whether it runs.</param>
/// <param name="Condition">The new condition; it replaces the old one.</param>
/// <param name="Actions">The new actions; they replace the old ones.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateTrigger(string? Name, string? Event, int? SortOrder, bool? Enabled, TriggerCondition? Condition, IReadOnlyList<TriggerAction>? Actions);

/// <summary>A trigger with its condition and actions read back.</summary>
/// <param name="Trigger">The trigger.</param>
/// <param name="Condition">The condition.</param>
/// <param name="Actions">The actions.</param>
public sealed record TriggerView(Trigger Trigger, TriggerCondition Condition, IReadOnlyList<TriggerAction> Actions);

/// <summary>The persistence the triggers need.</summary>
public interface ITriggerStore
{
    /// <summary>The triggers in the order they run, then by name.</summary>
    Task<IReadOnlyList<Trigger>> ListAsync(CancellationToken cancellationToken);

    /// <summary>One tracked trigger, or null.</summary>
    Task<Trigger?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Whether a trigger has this name key, other than <paramref name="exceptId"/>.</summary>
    Task<bool> NameTakenAsync(string nameKey, Guid? exceptId, CancellationToken cancellationToken);

    /// <summary>The place after the last trigger.</summary>
    Task<int> NextSortOrderAsync(CancellationToken cancellationToken);

    /// <summary>Starts tracking a trigger.</summary>
    void Add(Trigger trigger);

    /// <summary>The enabled triggers of an event in the order they run, tracked so that the engine can switch one off.</summary>
    Task<IReadOnlyList<Trigger>> ListEnabledAsync(string eventName, CancellationToken cancellationToken);

    /// <summary>Whether the trigger already fired for the ticket and key.</summary>
    Task<bool> FiringExistsAsync(Guid triggerId, Guid ticketId, string key, CancellationToken cancellationToken);

    /// <summary>Starts tracking a firing.</summary>
    void Add(TriggerFiring firing);
}

/// <summary>The trigger use cases (PRD TR1): data a tenant administrator keeps, checked when it is written so that a trigger that cannot run is refused rather than found out later.</summary>
public sealed class TriggerService(ITriggerStore store, ITeamStore teams, ISavedReplyStore savedReplies, OptionService options, IPrincipalDirectory directory, IUnitOfWork unit, IAuditTrail audit, IIdGenerator ids, TimeProvider time)
{
    /// <summary>The most actions of one trigger.</summary>
    public const int MaxActions = 10;

    private const string Module = "helpdesk";
    private const string Entity = "Trigger";
    private const int NameLength = 100;
    private const int MaxItems = 20;
    private const int MaxHours = 10000;
    private const int MaxDays = 365;
    private const string DueFirstResponse = "firstResponse";
    private const string DueResolution = "resolution";
    private const int TextLength = 1000;
    private const int ConditionColumn = 2000;
    private const int ActionsColumn = 4000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The triggers in the order they run.</summary>
    public async Task<IReadOnlyList<TriggerView>> ListAsync(CancellationToken cancellationToken)
        => [.. (await store.ListAsync(cancellationToken).ConfigureAwait(false)).Select(Read)];

    /// <summary>One tracked trigger, or a not found error.</summary>
    public async Task<Trigger> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>A trigger with its condition and actions read back from what is stored.</summary>
    public static TriggerView Read(Trigger trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        return new TriggerView(
            trigger,
            JsonSerializer.Deserialize<TriggerCondition>(trigger.Condition, Json) ?? new TriggerCondition(),
            JsonSerializer.Deserialize<List<TriggerAction>>(trigger.Actions, Json) ?? []);
    }

    /// <summary>Makes a trigger and commits.</summary>
    public async Task<Trigger> CreateAsync(CreateTrigger request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = CheckName(request.Name);
        var ev = CheckEvent(request.Event);
        var condition = await CheckConditionAsync(request.Condition ?? new TriggerCondition(), cancellationToken).ConfigureAwait(false);
        CheckPair(ev, condition);
        var actions = await CheckActionsAsync(request.Actions, cancellationToken).ConfigureAwait(false);
        if (await store.NameTakenAsync(name.ToLowerInvariant(), null, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }

        var now = time.GetUtcNow();
        var trigger = new Trigger
        {
            Id = ids.NewId(),
            Name = name,
            NameKey = name.ToLowerInvariant(),
            SortOrder = request.SortOrder ?? await store.NextSortOrderAsync(cancellationToken).ConfigureAwait(false),
            Enabled = request.Enabled ?? true,
            Event = ev,
            Condition = condition,
            Actions = actions,
            CreatedAt = now,
            UpdatedAt = now,
        };
        store.Add(trigger);
        audit.RecordAction(Module, Entity, trigger.Id.ToString(), "create");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
        return trigger;
    }

    /// <summary>Changes a trigger and commits. Switching it on or off is audited as such; switching it on clears the reason it was switched off.</summary>
    public async Task UpdateAsync(Trigger trigger, UpdateTrigger request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(request);
        var enabledChanged = false;
        if (request.Name is not null)
        {
            var name = CheckName(request.Name);
            if (await store.NameTakenAsync(name.ToLowerInvariant(), trigger.Id, cancellationToken).ConfigureAwait(false))
            {
                throw EolentException.Of(HelpdeskErrors.Conflict, 409);
            }

            trigger.Name = name;
            trigger.NameKey = name.ToLowerInvariant();
        }

        if (request.Event is not null)
        {
            trigger.Event = CheckEvent(request.Event);
        }

        if (request.SortOrder is { } order)
        {
            trigger.SortOrder = order;
        }

        if (request.Condition is not null)
        {
            trigger.Condition = await CheckConditionAsync(request.Condition, cancellationToken).ConfigureAwait(false);
        }

        if (request.Actions is not null)
        {
            trigger.Actions = await CheckActionsAsync(request.Actions, cancellationToken).ConfigureAwait(false);
        }

        if (request.Enabled is { } enabled && enabled != trigger.Enabled)
        {
            trigger.Enabled = enabled;
            enabledChanged = true;
        }

        if (enabledChanged && trigger.Enabled)
        {
            trigger.DisabledReason = null;
        }

        CheckPair(trigger.Event, trigger.Condition);
        trigger.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, Entity, trigger.Id.ToString(), "update");
        if (enabledChanged)
        {
            // Switching is audited as such, besides the change itself, so that a request that does both leaves both entries.
            audit.RecordAction(Module, Entity, trigger.Id.ToString(), trigger.Enabled ? "enable" : "disable");
        }

        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string CheckName(string? name)
    {
        var clean = HelpdeskText.Clean(name);
        return clean is null || clean.Length > NameLength ? throw new EolentValidationException([ValidationItem.Invalid("name")]) : clean;
    }

    private static string CheckEvent(string? ev)
        => ev is not null && TriggerEvents.Settable.Contains(ev) ? ev : throw new EolentValidationException([ValidationItem.Invalid("event")]);

    private static List<string> Pick(IReadOnlyList<string>? values, string name, IReadOnlyCollection<string> allowed)
    {
        var list = values!.Select(v => v ?? string.Empty).Distinct(StringComparer.Ordinal).ToList();
        return list.Count is 0 or > MaxItems || list.Any(v => !allowed.Contains(v)) ? throw new EolentValidationException([ValidationItem.Invalid(name)]) : list;
    }

    private static List<string> Codes(IReadOnlyList<string>? values, string name)
    {
        var list = values!.Select(v => v ?? string.Empty).Distinct(StringComparer.Ordinal).ToList();
        return list.Count is 0 or > MaxItems || list.Any(static v => v.Length is 0 or > 50 || !v.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) ? throw new EolentValidationException([ValidationItem.Invalid(name)]) : list;
    }

    private async Task<string> CheckConditionAsync(TriggerCondition condition, CancellationToken cancellationToken)
    {
        var clean = condition with
        {
            Status = condition.Status is null ? null : Pick(condition.Status, "condition.status", TicketStatuses.All),
            Priority = condition.Priority is null ? null : Pick(condition.Priority, "condition.priority", TicketPriorities.All),
            Channel = condition.Channel is null ? null : Pick(condition.Channel, "condition.channel", TicketChannels.All),
            Category = condition.Category is null ? null : Codes(condition.Category, "condition.category"),
            TeamId = condition.TeamId is null ? null : [.. condition.TeamId.Distinct()],
            Tag = condition.Tag is null ? null : [.. condition.Tag.Select(t => TagService.KeyOf(t) is null ? throw new EolentValidationException([ValidationItem.Invalid("condition.tag")]) : HelpdeskText.Clean(t)!).Distinct(StringComparer.OrdinalIgnoreCase)],
            SubjectContains = condition.SubjectContains is null ? null : (HelpdeskText.Clean(condition.SubjectContains) is { Length: <= 100 } s ? s : throw new EolentValidationException([ValidationItem.Invalid("condition.subjectContains")])),
        };
        if (clean.TeamId is { } ts && (ts.Count is 0 or > MaxItems))
        {
            throw new EolentValidationException([ValidationItem.Invalid("condition.teamId")]);
        }

        if (clean.Tag is { } tags && (tags.Count is 0 or > MaxItems))
        {
            throw new EolentValidationException([ValidationItem.Invalid("condition.tag")]);
        }

        if (clean.Category is { } categories)
        {
            // A condition may name a category that was deactivated since (tickets keep it), but never one the tenant never had.
            var known = (await options.ListAsync(OptionKinds.Category, includeInactive: true, cancellationToken).ConfigureAwait(false)).Select(static o => o.Code).ToHashSet(StringComparer.Ordinal);
            if (categories.Any(c => !known.Contains(c)))
            {
                throw new EolentValidationException([ValidationItem.Invalid("condition.category")]);
            }
        }

        foreach (var team in clean.TeamId ?? [])
        {
            await RequireTeamAsync(team, "condition.teamId", false, cancellationToken).ConfigureAwait(false);
        }

        if (clean.Time is { } timePart)
        {
            clean = clean with { Time = CheckTime(timePart) };
        }

        var json = JsonSerializer.Serialize(clean, Json);
        return json.Length > ConditionColumn ? throw new EolentValidationException([ValidationItem.Invalid("condition")]) : json;
    }

    private static TimeCondition CheckTime(TimeCondition t)
    {
        var valid = t.Kind switch
        {
            TimeKinds.BeforeDue => t.Due is DueFirstResponse or DueResolution && t.Hours is >= 1 and <= MaxHours && t.Days is null,
            TimeKinds.Waiting or TimeKinds.Solved => t.Days is >= 1 and <= MaxDays && t.Due is null && t.Hours is null,
            _ => false,
        };
        return valid ? t : throw new EolentValidationException([ValidationItem.Invalid("condition.time")]);
    }

    /// <summary>Checks that a time-based rule has a time condition and no other trigger has one (PRD TR3).</summary>
    private static void CheckPair(string ev, string conditionJson)
    {
        var hasTime = JsonSerializer.Deserialize<TriggerCondition>(conditionJson, Json)?.Time is not null;
        if (hasTime != (ev == TriggerEvents.Time))
        {
            throw new EolentValidationException([ValidationItem.Invalid(ev == TriggerEvents.Time ? "condition.time" : "event")]);
        }
    }

    private async Task RequireTeamAsync(Guid team, string name, bool active, CancellationToken cancellationToken)
    {
        // A condition may name a team that was deactivated since (tickets keep it); an action only sends tickets to a team that takes them.
        if (team == Guid.Empty || await teams.GetAsync(team, cancellationToken).ConfigureAwait(false) is not { } found || (active && !found.Active))
        {
            throw new EolentValidationException([ValidationItem.Invalid(name)]);
        }
    }

    private async Task<string> CheckActionsAsync(IReadOnlyList<TriggerAction>? actions, CancellationToken cancellationToken)
    {
        if (actions is null || actions.Count is 0 or > MaxActions)
        {
            throw new EolentValidationException([ValidationItem.Invalid("actions")]);
        }

        var clean = new List<TriggerAction>(actions.Count);
        foreach (var action in actions)
        {
            clean.Add(await CheckActionAsync(action ?? throw new EolentValidationException([ValidationItem.Invalid("actions")]), cancellationToken).ConfigureAwait(false));
        }

        var json = JsonSerializer.Serialize(clean, Json);
        return json.Length > ActionsColumn ? throw new EolentValidationException([ValidationItem.Invalid("actions")]) : json;
    }

    private async Task<TriggerAction> CheckActionAsync(TriggerAction action, CancellationToken cancellationToken)
    {
        var type = action.Type;
        switch (type)
        {
            case TriggerActionTypes.SetStatus:
                return new TriggerAction(type, Value: Pick([action.Value ?? string.Empty], "actions.value", TicketStatuses.AgentSettable)[0]);
            case TriggerActionTypes.SetPriority:
                return new TriggerAction(type, Value: Pick([action.Value ?? string.Empty], "actions.value", TicketPriorities.All)[0]);
            case TriggerActionTypes.SetCategory:
                return new TriggerAction(type, Value: await options.RequireActiveAsync(OptionKinds.Category, HelpdeskText.Clean(action.Value), "actions.value", cancellationToken).ConfigureAwait(false));
            case TriggerActionTypes.SetTeam:
                if (action.TeamId is { } team)
                {
                    await RequireTeamAsync(team, "actions.teamId", true, cancellationToken).ConfigureAwait(false);
                }

                return new TriggerAction(type, TeamId: action.TeamId);
            case TriggerActionTypes.SetAssignee:
                if (action.UserId is { } user)
                {
                    await RequireUsersAsync([user], "actions.userId", cancellationToken).ConfigureAwait(false);
                }

                return new TriggerAction(type, UserId: action.UserId);
            case TriggerActionTypes.AssignNext:
                if (action.TeamId is { } turnTeam)
                {
                    await RequireTeamAsync(turnTeam, "actions.teamId", true, cancellationToken).ConfigureAwait(false);
                }

                return new TriggerAction(type, TeamId: action.TeamId);
            case TriggerActionTypes.SetDue:
                return action.BusinessHours is >= 1 and <= 10_000
                    ? new TriggerAction(type, Due: Pick([action.Due ?? string.Empty], "actions.due", ["firstResponse", "resolution"])[0], BusinessHours: action.BusinessHours)
                    : throw new EolentValidationException([ValidationItem.Invalid("actions.businessHours")]);
            case TriggerActionTypes.AddTag:
            case TriggerActionTypes.RemoveTag:
                return TagService.KeyOf(action.Label) is not null ? new TriggerAction(type, Label: HelpdeskText.Clean(action.Label)) : throw new EolentValidationException([ValidationItem.Invalid("actions.label")]);
            case TriggerActionTypes.AddNote:
                return new TriggerAction(type, Text: CheckText(action.Text));
            case TriggerActionTypes.SendSavedReply:
                return action.SavedReplyId is { } id && await savedReplies.GetAsync(id, cancellationToken).ConfigureAwait(false) is { Active: true }
                    ? new TriggerAction(type, SavedReplyId: id)
                    : throw new EolentValidationException([ValidationItem.Invalid("actions.savedReplyId")]);
            case TriggerActionTypes.Notify:
                if ((action.UserIds is null) == (action.TeamId is null))
                {
                    throw new EolentValidationException([ValidationItem.Invalid("actions.userIds")]);
                }

                if (action.TeamId is { } notifyTeam)
                {
                    await RequireTeamAsync(notifyTeam, "actions.teamId", true, cancellationToken).ConfigureAwait(false);
                    return new TriggerAction(type, TeamId: notifyTeam, Text: CheckText(action.Text));
                }

                var users = action.UserIds!.Distinct().ToList();
                if (users.Count is 0 or > MaxItems)
                {
                    throw new EolentValidationException([ValidationItem.Invalid("actions.userIds")]);
                }

                await RequireUsersAsync(users, "actions.userIds", cancellationToken).ConfigureAwait(false);
                return new TriggerAction(type, UserIds: users, Text: CheckText(action.Text));
            default:
                throw new EolentValidationException([ValidationItem.Invalid("actions.type")]);
        }
    }

    private async Task RequireUsersAsync(List<Guid> users, string name, CancellationToken cancellationToken)
    {
        if (users.Any(static u => u == Guid.Empty) || (await directory.GetContactsAsync(users, cancellationToken).ConfigureAwait(false)).Count != users.Count)
        {
            throw new EolentValidationException([ValidationItem.Invalid(name)]);
        }
    }

    private static string CheckText(string? text)
    {
        var clean = HelpdeskText.Clean(text);
        return clean is null || clean.Length > TextLength ? throw new EolentValidationException([ValidationItem.Invalid("actions.text")]) : clean;
    }

    private async Task CommitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is UniqueViolationException or ConcurrencyConflictException)
        {
            // Two requests took the same name or changed the same row at once: the caller repeats the call (PRD X3).
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }
    }
}
