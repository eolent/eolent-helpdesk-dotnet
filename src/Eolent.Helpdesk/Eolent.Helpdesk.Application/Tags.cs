using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.Helpdesk.Application;

/// <summary>What a client sends to tag a ticket.</summary>
/// <param name="Label">The label, 1 to 50 characters.</param>
public sealed record AddTag(string? Label);

/// <summary>The persistence the tags need.</summary>
public interface ITagStore
{
    /// <summary>The tags of a ticket, oldest first.</summary>
    Task<IReadOnlyList<TicketTag>> GetForTicketAsync(Guid ticketId, CancellationToken cancellationToken);

    /// <summary>One tracked tag of a ticket by its comparison key, or null.</summary>
    Task<TicketTag?> GetAsync(Guid ticketId, string labelKey, CancellationToken cancellationToken);

    /// <summary>Starts tracking a tag.</summary>
    void Add(TicketTag tag);

    /// <summary>Removes a tag.</summary>
    void Remove(TicketTag tag);
}

/// <summary>The tag use cases (PRD T4): up to twenty tags on a ticket; a closed ticket takes no change.</summary>
public sealed class TagService(ITagStore store, ICallerAccessor callers, IUnitOfWork unit, IAuditTrail audit, IIdGenerator ids, Lazy<ITriggerRunner> triggers, TimeProvider time)
{
    /// <summary>The most tags on one ticket.</summary>
    public const int MaxTags = 20;

    /// <summary>The most characters of a label.</summary>
    public const int LabelLength = 50;

    private const string Module = "helpdesk";

    /// <summary>The comparison form of a label, or null when it is not a valid label: 1 to 50 characters, no control character and no slash (a label is a path segment of the remove call, and a decoded slash would split it).</summary>
    public static string? KeyOf(string? label)
    {
        var clean = HelpdeskText.Clean(label);
        return clean is null || clean.Length > LabelLength || clean.Any(static c => char.IsControl(c) || c is '/' or '\\') ? null : clean.ToLowerInvariant();
    }

    /// <summary>The tags of a ticket, oldest first.</summary>
    public Task<IReadOnlyList<TicketTag>> ListAsync(Guid ticketId, CancellationToken cancellationToken) => store.GetForTicketAsync(ticketId, cancellationToken);

    /// <summary>Tags <paramref name="ticket"/> and commits; a tag the ticket already has is left as it is.</summary>
    public async Task AddAsync(Ticket ticket, AddTag request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(request);
        Refuse(ticket);
        var key = KeyOf(request.Label) ?? throw new EolentValidationException([ValidationItem.Invalid("label")]);
        var existing = await store.GetForTicketAsync(ticket.Id, cancellationToken).ConfigureAwait(false);
        if (existing.Any(t => t.LabelKey == key))
        {
            return;
        }

        if (existing.Count >= MaxTags)
        {
            throw EolentException.Of(HelpdeskErrors.TagsLimit, 422);
        }

        var now = time.GetUtcNow();
        var tag = new TicketTag { Id = ids.NewId(), TicketId = ticket.Id, Label = HelpdeskText.Clean(request.Label)!, LabelKey = key, CreatedAt = now, CreatedBy = callers.Current?.Id };
        // Touching the ticket makes two requests that tag it at once meet in its version, so the limit cannot be passed by a race.
        ticket.UpdatedAt = now;
        store.Add(tag);
        audit.RecordAction(Module, nameof(TicketTag), tag.Id.ToString(), "create");
        await triggers.Value.RunAsync(ticket, TriggerEvents.Changed, "changed:" + ids.NewId().ToString("N"), [.. existing.Select(static t => t.LabelKey), key], cancellationToken).ConfigureAwait(false);
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes a tag from <paramref name="ticket"/> and commits; a tag it does not have is not found.</summary>
    public async Task RemoveAsync(Ticket ticket, string label, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        Refuse(ticket);
        var key = KeyOf(label) ?? throw EolentException.NotFound();
        var tag = await store.GetAsync(ticket.Id, key, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        ticket.UpdatedAt = time.GetUtcNow();
        store.Remove(tag);
        audit.RecordAction(Module, nameof(TicketTag), tag.Id.ToString(), "delete");
        var remaining = (await store.GetForTicketAsync(ticket.Id, cancellationToken).ConfigureAwait(false)).Select(static t => t.LabelKey).Where(k => k != key).ToList();
        await triggers.Value.RunAsync(ticket, TriggerEvents.Changed, "changed:" + ids.NewId().ToString("N"), remaining, cancellationToken).ConfigureAwait(false);
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void Refuse(Ticket ticket)
    {
        if (TicketStatuses.IsClosed(ticket.Status))
        {
            throw EolentException.Of(HelpdeskErrors.TicketClosed, 409);
        }
    }

    private async Task CommitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is UniqueViolationException or ConcurrencyConflictException)
        {
            // The same tag was added at once, or the ticket changed under us: the caller repeats the call (PRD X3).
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }
    }
}
