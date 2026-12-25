using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Application;

/// <summary>
/// Runs the time-based rules (PRD TR3, DU3): the triggers of the <c>time</c> event, which the changes of tickets never fire. Each fires at most once per ticket (the firing row), so a repeat of the job, or two jobs at once,
/// change nothing. One ticket is one unit of work: its actions, the firing, the audit entry and the events commit together.
/// </summary>
public sealed class TimeRuleService(
    ITriggerStore triggers,
    ITicketStore tickets,
    BusinessHours businessHours,
    TriggerEngine engine,
    IUnitOfWork unit,
    IOutbox outbox,
    IAuditTrail audit,
    TicketService ticketService,
    ChangeOrigin origin,
    ISettings settings,
    ITenantContext tenantContext,
    TimeProvider time)
{
    /// <summary>The most times one rule fires in one run; the next run goes on with the rest.</summary>
    public const int MaxFiredPerRun = 1000;

    /// <summary>The most tickets one rule looks at in one run, fired for or not (a "before a due time" rule looks at tickets whose due time is still far off).</summary>
    public const int MaxScannedPerRun = 10000;

    private const int Page = 200;
    private const string Module = "helpdesk";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Closes the tickets solved long enough (PRD T2), then runs every enabled time-based rule once; returns how many tickets were closed plus how many times a rule fired.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var fired = await CloseSolvedAsync(cancellationToken).ConfigureAwait(false);
        foreach (var trigger in await triggers.ListEnabledAsync(TriggerEvents.Time, cancellationToken).ConfigureAwait(false))
        {
            TriggerCondition condition;
            try
            {
                condition = JsonSerializer.Deserialize<TriggerCondition>(trigger.Condition, Json) ?? new TriggerCondition();
            }
            catch (JsonException)
            {
                condition = new TriggerCondition();
            }

            if (condition.Time is null)
            {
                // Written by something that is not this module: switch it off rather than run it for every ticket.
                trigger.Enabled = false;
                trigger.DisabledReason = "unreadable";
                trigger.UpdatedAt = time.GetUtcNow();
                audit.RecordAction(Module, "Trigger", trigger.Id.ToString(), "auto-disable");
                await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            fired += await RunRuleAsync(trigger, condition, cancellationToken).ConfigureAwait(false);
        }

        return fired;
    }

    private async Task<int> RunRuleAsync(Trigger trigger, TriggerCondition condition, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var candidates = new TimeRuleCandidates(condition, now);
        var seen = 0;
        var fired = 0;
        Guid? after = null;
        while (seen < MaxScannedPerRun && fired < MaxFiredPerRun && trigger.Enabled)
        {
            var page = await tickets.FindForTimeRuleAsync(trigger.Id, candidates, after, Page, cancellationToken).ConfigureAwait(false);
            if (page.Count == 0)
            {
                break;
            }

            foreach (var ticket in page)
            {
                if (!trigger.Enabled || fired >= MaxFiredPerRun)
                {
                    break;
                }

                if (await DueAsync(condition.Time!, ticket, now, cancellationToken).ConfigureAwait(false) && await engine.RunTimeRuleAsync(trigger, condition, ticket, cancellationToken).ConfigureAwait(false))
                {
                    // A rule an action switched off (the ticket refused it) reminds of nothing.
                    if (condition.Time!.Kind == TimeKinds.BeforeDue && trigger.Enabled)
                    {
                        var due = condition.Time.Due == "firstResponse" ? ticket.FirstResponseDueAt : ticket.ResolutionDueAt;
                        outbox.Publish(HelpdeskEvents.TicketDueReminder, new TicketDueReminderEventData(ticket.Id, trigger.Id, condition.Time.Due!, due!.Value), ticket.Id.ToString());
                    }

                    fired++;
                    await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            seen += page.Count;
            after = page[^1].Id;
            if (page.Count < Page)
            {
                break;
            }
        }

        // A trigger switched off during the run (an action failed) is saved even when nothing else changed.
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return fired;
    }

    /// <summary>
    /// Closes the tickets that have been solved for <c>Helpdesk.Close.Days</c> days (PRD T2; a message from the requester moves a solved ticket back to open, so one still solved had none). Each is its own unit of
    /// work, recorded in the history as a change by the system. Returns how many were closed.
    /// </summary>
    public async Task<int> CloseSolvedAsync(CancellationToken cancellationToken)
    {
        var days = await settings.GetAsync<int>(HelpdeskSettings.CloseDays, new SettingContext(tenantContext.CurrentTenantId), cancellationToken).ConfigureAwait(false);
        days = days <= 0 ? HelpdeskSettings.DefaultCloseDays : days;
        var before = time.GetUtcNow().AddDays(-days);
        var closed = 0;
        var seen = 0;
        Guid? after = null;
        while (seen < MaxScannedPerRun && closed < MaxFiredPerRun)
        {
            var page = await tickets.FindSolvedBeforeAsync(before, after, Page, cancellationToken).ConfigureAwait(false);
            foreach (var ticket in page)
            {
                if (closed >= MaxFiredPerRun)
                {
                    break;
                }

                using (origin.BySystem())
                {
                    await ticketService.ApplyStatusChangeAsync(ticket, TicketStatuses.Closed, cancellationToken).ConfigureAwait(false);
                }

                closed++;
                await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            seen += page.Count;
            if (page.Count < Page)
            {
                break;
            }

            after = page[^1].Id;
        }

        return closed;
    }

    /// <summary>Whether the time test holds beyond what the database judged: the business hours left to a due time.</summary>
    private async Task<bool> DueAsync(TimeCondition t, Ticket ticket, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (t.Kind != TimeKinds.BeforeDue)
        {
            return true;
        }

        var due = t.Due == "firstResponse" ? ticket.FirstResponseDueAt : ticket.ResolutionDueAt;
        if (due is not { } at || at <= now)
        {
            return false;
        }

        var left = (await businessHours.ForTeamAsync(ticket.TeamId, cancellationToken).ConfigureAwait(false))?.SecondsBetween(now, at) ?? (long)(at - now).TotalSeconds;
        return left <= (long)t.Hours!.Value * 3600;
    }
}

/// <summary>The job <c>Helpdesk.Rules.Run</c> (PRD TR3): every five minutes, per tenant, runs the time-based rules.</summary>
public sealed class RulesJob(TimeRuleService service) : IJob
{
    /// <summary>The job's manifest name.</summary>
    public const string Name = "Helpdesk.Rules.Run";

    /// <inheritdoc />
    public async Task RunAsync(JobContext context, CancellationToken cancellationToken) => _ = await service.RunAsync(cancellationToken).ConfigureAwait(false);
}
