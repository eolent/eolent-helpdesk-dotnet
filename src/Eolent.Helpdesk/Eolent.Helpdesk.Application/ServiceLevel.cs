using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Identifiers;

namespace Eolent.Helpdesk.Application;

/// <summary>What happened to a ticket when a service-level provider is asked (PRD R4).</summary>
public static class ServiceLevelChanges
{
    /// <summary>The ticket was opened.</summary>
    public const string Created = "created";

    /// <summary>The priority changed.</summary>
    public const string Priority = "priority";

    /// <summary>The team changed.</summary>
    public const string Team = "team";

    /// <summary>The status changed.</summary>
    public const string Status = "status";

    /// <summary>A public message was added, by either side.</summary>
    public const string Message = "message";
}

/// <summary>The due times a provider answers with; a null time leaves that due time as it is (PRD DU1).</summary>
/// <param name="FirstResponseDueAt">When the first response is due.</param>
/// <param name="ResolutionDueAt">When the resolution is due.</param>
public sealed record DueTimes(DateTimeOffset? FirstResponseDueAt, DateTimeOffset? ResolutionDueAt);

/// <summary>
/// The extension point of PRD K3 and R4: given a ticket and what changed, answers with its due times. The module ships none (PRD DU5): policies with targets, clocks that pause, breaches and escalations are
/// commercial. At most one provider is registered per application; it may publish its own events and keep its own tables.
/// </summary>
public interface IServiceLevel
{
    /// <summary>The due times for <paramref name="ticket"/> after <paramref name="change"/> (one of <see cref="ServiceLevelChanges"/>), or null to change nothing. It runs in the caller's unit of work.</summary>
    Task<DueTimes?> EvaluateAsync(Ticket ticket, string change, CancellationToken cancellationToken);
}

/// <summary>Asks the registered <see cref="IServiceLevel"/> provider, if any, and stores the due times it answers as changes with the source <c>serviceLevel</c> (PRD DU1, R4).</summary>
public sealed class ServiceLevels(IEnumerable<IServiceLevel> providers, ITicketStore store, ICallerAccessor callers, IIdGenerator ids, TimeProvider time)
{
    private readonly IServiceLevel? _provider = One(providers);

    private static IServiceLevel? One(IEnumerable<IServiceLevel> providers)
    {
        var all = providers.ToList();
        return all.Count > 1 ? throw new InvalidOperationException("At most one IServiceLevel provider can be registered (PRD R4).") : all.FirstOrDefault();
    }

    /// <summary>Asks the provider about <paramref name="change"/> and applies the answer to <paramref name="ticket"/>; nothing happens without a provider or for a closed ticket.</summary>
    public async Task ApplyAsync(Ticket ticket, string change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (_provider is null || TicketStatuses.IsClosed(ticket.Status))
        {
            return;
        }

        if (await _provider.EvaluateAsync(ticket, change, cancellationToken).ConfigureAwait(false) is not { } due)
        {
            return;
        }

        if (due.FirstResponseDueAt is { } first && first != ticket.FirstResponseDueAt)
        {
            store.Add(Change(ticket, TicketFields.FirstResponseDue, ticket.FirstResponseDueAt, first));
            ticket.FirstResponseDueAt = first;
        }

        if (due.ResolutionDueAt is { } resolution && resolution != ticket.ResolutionDueAt)
        {
            store.Add(Change(ticket, TicketFields.ResolutionDue, ticket.ResolutionDueAt, resolution));
            ticket.ResolutionDueAt = resolution;
        }
    }

    private TicketChange Change(Ticket ticket, string field, DateTimeOffset? from, DateTimeOffset to) => new()
    {
        Id = ids.NewId(),
        TicketId = ticket.Id,
        Field = field,
        FromValue = from is { } f ? MergePatch.Stamp(f) : null,
        ToValue = MergePatch.Stamp(to),
        ChangedAt = time.GetUtcNow(),
        ChangedBy = callers.Current?.Id,
        Source = ChangeSources.ServiceLevel,
    };
}
