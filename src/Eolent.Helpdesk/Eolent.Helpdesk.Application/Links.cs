using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.Helpdesk.Application;

/// <summary>What a client sends to link a ticket (PRD T5).</summary>
/// <param name="Kind"><c>related</c> or <c>duplicateOf</c> (with <paramref name="TicketId"/>), or <c>record</c> (with module, entity type and entity id).</param>
/// <param name="TicketId">The other ticket.</param>
/// <param name="Module">The module of a linked record (ADR 0009), at most 64 characters of letters, digits, dot, dash and underscore.</param>
/// <param name="EntityType">The entity type of a linked record, at most 128 characters.</param>
/// <param name="EntityId">The id of a linked record as text, at most 200 characters.</param>
public sealed record AddLink(string? Kind, Guid? TicketId = null, string? Module = null, string? EntityType = null, string? EntityId = null);

/// <summary>One link as read for a ticket: the row and whether it starts at the ticket (<c>out</c>) or points at it (<c>in</c>).</summary>
/// <param name="Link">The row.</param>
/// <param name="Direction"><c>out</c> or <c>in</c>.</param>
public sealed record LinkView(TicketLink Link, string Direction);

/// <summary>The persistence the link use cases need.</summary>
public interface ILinkStore
{
    /// <summary>The links that start at the ticket or point at it, oldest first.</summary>
    Task<IReadOnlyList<TicketLink>> GetForTicketAsync(Guid ticketId, CancellationToken cancellationToken);

    /// <summary>How many links start at the ticket.</summary>
    Task<int> CountOutgoingAsync(Guid ticketId, CancellationToken cancellationToken);

    /// <summary>Whether a link of this kind with this <see cref="TicketLink.TargetKey"/> exists.</summary>
    Task<bool> ExistsAsync(string kind, string targetKey, CancellationToken cancellationToken);

    /// <summary>One tracked link that starts at the ticket, or null.</summary>
    Task<TicketLink?> GetAsync(Guid ticketId, Guid linkId, CancellationToken cancellationToken);

    /// <summary>Starts tracking a link.</summary>
    void Add(TicketLink link);

    /// <summary>Removes a link.</summary>
    void Remove(TicketLink link);
}

/// <summary>The link use cases (PRD T5): up to twenty links start at a ticket; a closed ticket takes no change.</summary>
public sealed partial class LinkService(ILinkStore store, TicketService tickets, ICallerAccessor callers, IUnitOfWork unit, IAuditTrail audit, IIdGenerator ids, TimeProvider time)
{
    /// <summary>The most links that start at one ticket.</summary>
    public const int MaxLinks = 20;

    private const string Module = "helpdesk";

    /// <summary>The links of a ticket, those that start at it and those that point at it.</summary>
    public async Task<IReadOnlyList<LinkView>> ListAsync(Guid ticketId, CancellationToken cancellationToken)
        => [.. (await store.GetForTicketAsync(ticketId, cancellationToken).ConfigureAwait(false)).Select(l => new LinkView(l, l.TicketId == ticketId ? "out" : "in"))];

    /// <summary>Adds a link to <paramref name="ticket"/> and commits.</summary>
    public async Task<TicketLink> AddAsync(Ticket ticket, AddLink request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(request);
        Refuse(ticket);
        var link = new TicketLink { Id = ids.NewId(), TicketId = ticket.Id, Kind = request.Kind ?? string.Empty, CreatedAt = time.GetUtcNow(), CreatedBy = callers.Current?.Id };
        if (request.Kind is LinkKinds.Related or LinkKinds.DuplicateOf)
        {
            if (request.TicketId is not { } otherId || otherId == ticket.Id)
            {
                throw new EolentValidationException([ValidationItem.Invalid("ticketId")]);
            }

            if (await tickets.FindAsync(otherId, cancellationToken).ConfigureAwait(false) is null)
            {
                throw new EolentValidationException([ValidationItem.Invalid("ticketId")]);
            }

            link.TargetTicketId = otherId;
            // One key for the pair whichever end it was added from, so that two requests that race from both ends meet in the unique index.
            link.TargetKey = TicketPairKey(ticket.Id, otherId);
        }
        else if (request.Kind == LinkKinds.Record)
        {
            link.Module = Check(request.Module, 64, "module", Name());
            link.EntityType = Check(request.EntityType, 128, "entityType", null);
            link.EntityId = Check(request.EntityId, 200, "entityId", null);
            // Length-prefixed, so that a separator inside a field cannot make two records one key.
            link.TargetKey = RecordKey(ticket.Id, link.Module, link.EntityType, link.EntityId);
        }
        else
        {
            throw new EolentValidationException([ValidationItem.Invalid("kind")]);
        }

        if (await store.ExistsAsync(link.Kind, link.TargetKey, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }

        if (await store.CountOutgoingAsync(ticket.Id, cancellationToken).ConfigureAwait(false) >= MaxLinks)
        {
            throw EolentException.Of(HelpdeskErrors.LinksLimit, 422);
        }

        // Touching the ticket makes two requests that add a link to it at once meet in its version, so the twenty-link limit cannot be passed by a race.
        ticket.UpdatedAt = link.CreatedAt;
        store.Add(link);
        audit.RecordAction(Module, nameof(TicketLink), link.Id.ToString(), "create");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
        return link;
    }

    /// <summary>Removes a link that starts at <paramref name="ticket"/> and commits. A link written by a merge (PRD T6) cannot be removed.</summary>
    public async Task RemoveAsync(Ticket ticket, Guid linkId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        Refuse(ticket);
        var link = await store.GetAsync(ticket.Id, linkId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        if (!LinkKinds.Settable.Contains(link.Kind))
        {
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }

        ticket.UpdatedAt = time.GetUtcNow();
        store.Remove(link);
        audit.RecordAction(Module, nameof(TicketLink), link.Id.ToString(), "delete");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The key of a link to a record, length-prefixed so that a separator inside a field cannot make two records one key.</summary>
    public static string RecordKey(Guid ticketId, string module, string entityType, string entityId)
        => "r:" + ticketId.ToString("N") + ":" + module.Length + ":" + module + entityType.Length + ":" + entityType + entityId;

    /// <summary>The key of a pair of tickets, the same from either end: <c>t:</c> and the two ids in order.</summary>
    internal static string TicketPairKey(Guid a, Guid b) => a.CompareTo(b) <= 0 ? "t:" + a.ToString("N") + ":" + b.ToString("N") : "t:" + b.ToString("N") + ":" + a.ToString("N");

    private static void Refuse(Ticket ticket)
    {
        if (TicketStatuses.IsClosed(ticket.Status))
        {
            throw EolentException.Of(HelpdeskErrors.TicketClosed, 409);
        }
    }

    private static string Check(string? value, int max, string name, Regex? pattern)
    {
        var text = HelpdeskText.Clean(value);
        return text is null || text.Length > max || (pattern is not null && !pattern.IsMatch(text)) ? throw new EolentValidationException([ValidationItem.Invalid(name)]) : text;
    }

    private async Task CommitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is UniqueViolationException or ConcurrencyConflictException)
        {
            // The same link was added at once (the unique index on ticket, kind and target is the net): the caller repeats the call (PRD X3).
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }
    }

    [GeneratedRegex("^[A-Za-z0-9._-]+$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex Name();
}
