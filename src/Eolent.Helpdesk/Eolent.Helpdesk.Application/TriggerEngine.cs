using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Mail;

namespace Eolent.Helpdesk.Application;

/// <summary>
/// Says who is making the changes of a ticket right now: a person (the default) or a trigger (PRD TR1, ERD TicketChange). The engine sets it while it runs the actions of a trigger, so that the
/// history says <c>trigger</c> and names it, and the caller's id is not put on a change the person did not make.
/// </summary>
public sealed class ChangeOrigin
{
    /// <summary>See <see cref="ChangeSources"/>.</summary>
    public string Source { get; private set; } = ChangeSources.User;

    /// <summary>The trigger making the changes, or null.</summary>
    public Guid? TriggerId { get; private set; }

    /// <summary>Makes the changes those of <paramref name="triggerId"/> until the returned scope is disposed, which restores what was there before.</summary>
    public IDisposable ByTrigger(Guid triggerId)
    {
        var restore = new Restore(this, Source, TriggerId);
        Source = ChangeSources.Trigger;
        TriggerId = triggerId;
        return restore;
    }

    /// <summary>Makes the changes those of the system itself (a job) until the returned scope is disposed, which restores what was there before.</summary>
    public IDisposable BySystem()
    {
        var restore = new Restore(this, Source, TriggerId);
        Source = ChangeSources.System;
        TriggerId = null;
        return restore;
    }

    private sealed class Restore(ChangeOrigin owner, string source, Guid? triggerId) : IDisposable
    {
        public void Dispose()
        {
            owner.Source = source;
            owner.TriggerId = triggerId;
        }
    }
}

/// <summary>Runs the triggers of an event for a ticket in the caller's unit of work (PRD TR2).</summary>
public interface ITriggerRunner
{
    /// <summary>
    /// Runs the enabled triggers of <paramref name="eventName"/> in order, after the change that fired them and before the caller commits. A trigger that cannot be evaluated is switched off and audited and
    /// never stops the change. <paramref name="key"/> identifies the event (the same trigger never fires twice for the same ticket and key); <paramref name="tagKeys"/> are the ticket's tags (comparison keys)
    /// when the caller has just changed them and the database does not show it yet, otherwise null.
    /// </summary>
    Task RunAsync(Ticket ticket, string eventName, string key, IReadOnlyCollection<string>? tagKeys, CancellationToken cancellationToken);
}

/// <summary>
/// The trigger engine (PRD TR2). Triggers run in order; each fires at most once per ticket and event; what the actions change fires the <c>changed</c> event again, to a depth of three, after which the
/// chain stops and the audit says so. The action that needs the CRM's channels (<c>notify</c>) is skipped and audited.
/// </summary>
public sealed class TriggerEngine(
    ITriggerStore store,
    ITagStore tagStore,
    TicketService tickets,
    MessageService messages,
    BusinessHours businessHours,
    ITeamStore teamStore,
    ITeamAssignment assignment,
    ISavedReplyStore savedReplyStore,
    ISavedReplyRenderer renderer,
    IPrincipalDirectory principals,
    IMailSender sender,
    IMailStore mailStore,
    ChangeOrigin origin,
    IAuditTrail audit,
    IIdGenerator ids,
    TimeProvider time) : ITriggerRunner
{
    /// <summary>
    /// How many times the changes of triggers fire triggers again: the run for the change itself is run 0, and its triggers' changes fire up to three chained runs (1, 2, 3); a change made by run 3 starts no fifth run, the chain stops
    /// and the audit says <c>trigger-chain-stopped</c>.
    /// </summary>
    public const int MaxDepth = 3;

    private const string Module = "helpdesk";
    private const string Entity = "Trigger";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task RunAsync(Ticket ticket, string eventName, string key, IReadOnlyCollection<string>? tagKeys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(eventName);
        ArgumentNullException.ThrowIfNull(key);
        var tags = new HashSet<string>(tagKeys ?? (await tagStore.GetForTicketAsync(ticket.Id, cancellationToken).ConfigureAwait(false)).Select(static t => t.LabelKey), StringComparer.Ordinal);
        await RunAsync(ticket, eventName, key, tags, 0, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunAsync(Ticket ticket, string eventName, string key, HashSet<string> tags, int depth, CancellationToken cancellationToken)
    {
        var changedAny = false;
        foreach (var trigger in await store.ListEnabledAsync(eventName, cancellationToken).ConfigureAwait(false))
        {
            // A trigger an earlier trigger of this run switched off (or one switched off since the list was read) does not run.
            if (!trigger.Enabled || TicketStatuses.IsClosed(ticket.Status))
            {
                continue;
            }

            TriggerCondition condition;
            try
            {
                condition = JsonSerializer.Deserialize<TriggerCondition>(trigger.Condition, Json) ?? new TriggerCondition();
            }
            catch (JsonException)
            {
                Disable(trigger, "unreadable");
                continue;
            }

            if (!Matches(condition, ticket, tags))
            {
                continue;
            }

            changedAny |= (await FireAsync(trigger, ticket, tags, key, cancellationToken).ConfigureAwait(false)).Changed;
        }

        if (!changedAny)
        {
            return;
        }

        if (depth >= MaxDepth)
        {
            audit.RecordAction(Module, "Ticket", ticket.Id.ToString(), "trigger-chain-stopped");
            return;
        }

        await RunAsync(ticket, TriggerEvents.Changed, key + ":" + (depth + 1).ToString(CultureInfo.InvariantCulture), tags, depth + 1, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Fires a time-based rule for a ticket (PRD TR3) in the caller's unit of work, without committing: the actions, then the <c>changed</c> chain for what they changed. Returns false when the rule had already
    /// fired for the ticket or the tags and the rest of the condition do not hold.
    /// </summary>
    public async Task<bool> RunTimeRuleAsync(Trigger trigger, TriggerCondition condition, Ticket ticket, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(ticket);
        var tags = new HashSet<string>((await tagStore.GetForTicketAsync(ticket.Id, cancellationToken).ConfigureAwait(false)).Select(static t => t.LabelKey), StringComparer.Ordinal);
        if (!Matches(condition, ticket, tags))
        {
            return false;
        }

        var result = await FireAsync(trigger, ticket, tags, TimeKey, cancellationToken).ConfigureAwait(false);
        if (result.Fired && result.Changed)
        {
            await RunAsync(ticket, TriggerEvents.Changed, TimeKey + ":1", tags, 1, cancellationToken).ConfigureAwait(false);
        }

        return result.Fired;
    }

    /// <summary>The firing key of a time-based rule: it fires once per ticket, whatever the time it noticed.</summary>
    public const string TimeKey = "time";

    private readonly record struct FireResult(bool Fired, bool Changed);

    private async Task<FireResult> FireAsync(Trigger trigger, Ticket ticket, HashSet<string> tags, string key, CancellationToken cancellationToken)
    {
        if (await store.FiringExistsAsync(trigger.Id, ticket.Id, key, cancellationToken).ConfigureAwait(false))
        {
            return new FireResult(false, false);
        }

        store.Add(new TriggerFiring { Id = ids.NewId(), TriggerId = trigger.Id, TicketId = ticket.Id, FiringKey = key, FiredAt = time.GetUtcNow() });
        var before = Snapshot(ticket, tags);
        var applied = 0;
        var total = 0;
        try
        {
            var actions = JsonSerializer.Deserialize<List<TriggerAction>>(trigger.Actions, Json) ?? [];
            total = actions.Count;
            using (origin.ByTrigger(trigger.Id))
            {
                foreach (var action in actions)
                {
                    await ApplyAsync(trigger, action, ticket, tags, cancellationToken).ConfigureAwait(false);
                    applied++;
                }
            }
        }
        catch (Exception e) when (e is EolentException or EolentValidationException or JsonException)
        {
            // A trigger that cannot run (actions that cannot be read, an action the ticket refuses) is switched off, and the change that fired it goes on (PRD TR2). The actions before the failing one stay applied
            // (they are in the change's unit of work); the audit says how many, so that a half-done trigger is not a secret. The reason is a code, never the ticket's text. A failure of the database or of anything
            // else is not the trigger's fault: it propagates and fails the change, which can be repeated.
            audit.RecordAction(Module, Entity, trigger.Id.ToString(), "applied-" + applied.ToString(CultureInfo.InvariantCulture) + "-of-" + total.ToString(CultureInfo.InvariantCulture));
            Disable(trigger, e is JsonException ? "unreadable" : "failed");
        }

        return new FireResult(true, Snapshot(ticket, tags) != before);
    }

    private void Disable(Trigger trigger, string reason)
    {
        trigger.Enabled = false;
        trigger.DisabledReason = reason;
        trigger.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, Entity, trigger.Id.ToString(), "auto-disable");
    }

    private static string Snapshot(Ticket t, HashSet<string> tags)
        => string.Join('|', t.Status, t.Priority, t.Category, t.TeamId, t.AssigneeId, t.FirstResponseDueAt?.UtcTicks, t.ResolutionDueAt?.UtcTicks, string.Join(',', tags.Order(StringComparer.Ordinal)));

    private static bool Matches(TriggerCondition c, Ticket t, HashSet<string> tags)
        => (c.Status is null || c.Status.Contains(t.Status))
            && (c.Priority is null || c.Priority.Contains(t.Priority))
            && (c.Category is null || (t.Category is not null && c.Category.Contains(t.Category)))
            && (c.Channel is null || c.Channel.Contains(t.Channel))
            && (c.TeamId is null || (t.TeamId is { } team && c.TeamId.Contains(team)))
            && (c.Assigned is null || c.Assigned == (t.AssigneeId is not null))
            && (c.Tag is null || c.Tag.Any(label => TagService.KeyOf(label) is { } k && tags.Contains(k)))
            && (c.SubjectContains is null || t.Subject.Contains(c.SubjectContains, StringComparison.OrdinalIgnoreCase));

    private async Task ApplyAsync(Trigger trigger, TriggerAction action, Ticket ticket, HashSet<string> tags, CancellationToken cancellationToken)
    {
        switch (action.Type)
        {
            case TriggerActionTypes.SetStatus when action.Value is { } status && status != ticket.Status:
                await tickets.ApplyStatusChangeAsync(ticket, status, cancellationToken).ConfigureAwait(false);
                break;
            case TriggerActionTypes.SetPriority:
                await PatchAsync(ticket, "priority", action.Value, cancellationToken).ConfigureAwait(false);
                break;
            case TriggerActionTypes.SetCategory:
                await PatchAsync(ticket, "category", action.Value, cancellationToken).ConfigureAwait(false);
                break;
            case TriggerActionTypes.SetTeam:
                await PatchAsync(ticket, "teamId", action.TeamId?.ToString(), cancellationToken).ConfigureAwait(false);
                break;
            case TriggerActionTypes.SetAssignee:
                await PatchAsync(ticket, "assigneeId", action.UserId?.ToString(), cancellationToken).ConfigureAwait(false);
                break;
            case TriggerActionTypes.AssignNext:
                if (action.TeamId is { } turnTeam && ticket.TeamId != turnTeam)
                {
                    await PatchAsync(ticket, "teamId", turnTeam.ToString(), cancellationToken).ConfigureAwait(false);
                }

                if (ticket.AssigneeId is null && ticket.TeamId is { } team)
                {
                    var available = (await teamStore.GetMembersAsync([team], cancellationToken).ConfigureAwait(false)).Where(static m => !m.Away).Select(static m => m.UserId).ToList();
                    if (available.Count > 0 && await assignment.NextAsync(team, available, cancellationToken).ConfigureAwait(false) is { } next && available.Contains(next))
                    {
                        await PatchAsync(ticket, "assigneeId", next.ToString(), cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        audit.RecordAction(Module, Entity, trigger.Id.ToString(), "assign-next-nobody");
                    }
                }

                break;
            case TriggerActionTypes.SetDue:
                var now = time.GetUtcNow();
                var seconds = (long)action.BusinessHours!.Value * 3600;
                // The team's business hours when it has them; otherwise the hours run round the clock.
                var due = (await businessHours.ForTeamAsync(ticket.TeamId, cancellationToken).ConfigureAwait(false))?.AddSeconds(now, seconds) ?? now.AddSeconds(seconds);
                await PatchAsync(ticket, action.Due == "firstResponse" ? "firstResponseDueAt" : "resolutionDueAt", MergePatch.Stamp(due), cancellationToken).ConfigureAwait(false);
                break;
            case TriggerActionTypes.AddTag when TagService.KeyOf(action.Label) is { } add:
                if (tags.Add(add))
                {
                    if (tags.Count > TagService.MaxTags)
                    {
                        tags.Remove(add);
                        throw EolentException.Of(HelpdeskErrors.TagsLimit, 422);
                    }

                    tagStore.Add(new TicketTag { Id = ids.NewId(), TicketId = ticket.Id, Label = HelpdeskText.Clean(action.Label)!, LabelKey = add, CreatedAt = time.GetUtcNow() });
                    ticket.UpdatedAt = time.GetUtcNow();
                }

                break;
            case TriggerActionTypes.RemoveTag when TagService.KeyOf(action.Label) is { } remove:
                if (tags.Remove(remove) && await tagStore.GetAsync(ticket.Id, remove, cancellationToken).ConfigureAwait(false) is { } existing)
                {
                    tagStore.Remove(existing);
                    ticket.UpdatedAt = time.GetUtcNow();
                }

                break;
            case TriggerActionTypes.AddNote:
                await messages.AddAutomaticNoteAsync(ticket, action.Text!, cancellationToken).ConfigureAwait(false);
                break;
            case TriggerActionTypes.SendSavedReply:
                var reply = action.SavedReplyId is { } replyId ? await savedReplyStore.GetAsync(replyId, cancellationToken).ConfigureAwait(false) : null;
                var rendered = reply is { Active: true } ? await renderer.RenderAsync(reply.CrmTemplateId, ticket, cancellationToken).ConfigureAwait(false) : null;
                if (rendered is null)
                {
                    // An inactive or removed reply, no CRM, or a requester the CRM does not know: nothing is sent and the audit says so.
                    audit.RecordAction(Module, Entity, trigger.Id.ToString(), "skipped-" + action.Type);
                }
                else
                {
                    if (await messages.AddAutomaticReplyAsync(ticket, rendered.Body, cancellationToken).ConfigureAwait(false) is null)
                    {
                        audit.RecordAction(Module, Entity, trigger.Id.ToString(), "skipped-" + action.Type);
                    }
                }

                break;
            case TriggerActionTypes.Notify:
                await NotifyAsync(trigger, ticket, action, cancellationToken).ConfigureAwait(false);
                break;
            default:
                break;
        }
    }

    /// <summary>Notifies by e-mail (the in-app channel does not exist yet): one mail per user, so no address is shown to another; the text is the rule's own and nothing of the ticket but its number is in it. Nobody reachable, or no mail module: nothing is sent and the audit says so.</summary>
    private async Task NotifyAsync(Trigger trigger, Ticket ticket, TriggerAction action, CancellationToken cancellationToken)
    {
        var userIds = action.UserIds is { } listed
            ? listed
            : action.TeamId is { } teamId ? [.. (await teamStore.GetMembersAsync([teamId], cancellationToken).ConfigureAwait(false)).Select(static m => m.UserId).Distinct()] : [];
        var contacts = userIds.Count == 0 ? [] : await principals.GetContactsAsync(userIds, cancellationToken).ConfigureAwait(false);
        var addresses = contacts.Select(static c => c.Email).OfType<string>().Where(MailLimits.IsAddress).DistinctBy(TicketMail.Key).ToList();
        // Never to an address of the tenant's own support desk: it would be read back in and open or answer a ticket (PRD CH4); one mail per address, however many people share it.
        var own = addresses.Count == 0 ? new HashSet<string>() : await mailStore.FindSupportKeysAsync([.. addresses.Select(TicketMail.BaseKey).Distinct()], cancellationToken).ConfigureAwait(false);
        var sent = 0;
        foreach (var address in addresses.Where(a => !own.Contains(TicketMail.BaseKey(a))))
        {
            var subject = "Helpdesk: ticket #" + ticket.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var body = (action.Text ?? string.Empty) + "\n\n" + subject;
            var queued = await sender.QueueAsync(new MailMessage("helpdesk-notify-" + ids.NewId().ToString("N"), [address], subject, body, null, null, [], null, null), cancellationToken).ConfigureAwait(false);
            if (queued == MailQueueResult.NotAvailable)
            {
                break;
            }

            sent++;
        }

        audit.RecordAction(Module, Entity, trigger.Id.ToString(), sent > 0 ? "notify" : "skipped-" + action.Type);
    }

    private async Task PatchAsync(Ticket ticket, string name, string? value, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.SerializeToElement(new Dictionary<string, string?> { [name] = value });
        await tickets.ApplyPatchAsync(ticket, MergePatch.Read(body, TicketService.PatchNames), cancellationToken).ConfigureAwait(false);
    }
}
