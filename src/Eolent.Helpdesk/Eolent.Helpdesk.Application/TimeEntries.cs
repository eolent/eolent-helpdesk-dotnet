using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.Helpdesk.Application;

/// <summary>What a client sends to log time on a ticket (PRD TE1).</summary>
/// <param name="Minutes">The duration, 1 to 1440.</param>
/// <param name="WorkDate">The day, <c>yyyy-MM-dd</c>.</param>
/// <param name="Note">A note of up to 500 characters; optional.</param>
/// <param name="Billable">Whether the time is billable; the default is false.</param>
public sealed record LogTime(int? Minutes, string? WorkDate, string? Note = null, bool? Billable = null);

/// <summary>What a client sends to change an entry; an absent property is left alone, an empty note clears it.</summary>
/// <param name="Minutes">The new duration.</param>
/// <param name="WorkDate">The new day.</param>
/// <param name="Note">The new note.</param>
/// <param name="Billable">The new flag.</param>
public sealed record UpdateTime(int? Minutes, string? WorkDate, string? Note, bool? Billable);

/// <summary>A filter of the time lists: every part is optional.</summary>
/// <param name="TicketId">One ticket.</param>
/// <param name="UserId">One person.</param>
/// <param name="From">The first day, inclusive.</param>
/// <param name="To">The last day, inclusive.</param>
public sealed record TimeFilter(Guid? TicketId, Guid? UserId, DateOnly? From, DateOnly? To);

/// <summary>The persistence the time use cases need.</summary>
public interface ITimeStore
{
    /// <summary>The entries that match, newest day first, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<TimeEntry>> ListAsync(TimeFilter filter, int limit, CancellationToken cancellationToken);

    /// <summary>One tracked entry, or null.</summary>
    Task<TimeEntry?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Starts tracking an entry.</summary>
    void Add(TimeEntry entry);

    /// <summary>Removes an entry.</summary>
    void Remove(TimeEntry entry);
}

/// <summary>The time use cases (PRD TE1): each person edits only their own entries unless they hold <c>Helpdesk.Time.Manage</c>.</summary>
public sealed class TimeService(ITimeStore store, TicketService tickets, ICallerAccessor callers, IPermissionChecker permissions, IUnitOfWork unit, IAuditTrail audit, IIdGenerator ids, TimeProvider time)
{
    /// <summary>The most entries one list returns.</summary>
    public const int ListLimit = 500;

    private const string Module = "helpdesk";
    private const string Entity = "TimeEntry";
    private const int NoteLength = 500;

    /// <summary>Lists the entries that match.</summary>
    public Task<IReadOnlyList<TimeEntry>> ListAsync(TimeFilter filter, CancellationToken cancellationToken) => store.ListAsync(filter, ListLimit, cancellationToken);

    /// <summary>The tracked entry, or a not found error.</summary>
    public async Task<TimeEntry> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>Logs time on an open ticket for the caller and commits.</summary>
    public async Task<TimeEntry> LogAsync(Ticket ticket, LogTime request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(request);
        var user = callers.Current is { Kind: PrincipalKind.User } caller ? caller.Id : throw EolentException.Of(HelpdeskErrors.TimeUserOnly, 422);
        if (TicketStatuses.IsClosed(ticket.Status))
        {
            throw EolentException.Of(HelpdeskErrors.TicketClosed, 409);
        }

        var now = time.GetUtcNow();
        var entry = new TimeEntry
        {
            Id = ids.NewId(),
            TicketId = ticket.Id,
            UserId = user,
            Minutes = CheckMinutes(request.Minutes),
            WorkDate = CheckDate(request.WorkDate),
            Note = CheckNote(request.Note),
            Billable = request.Billable ?? false,
            CreatedAt = now,
            UpdatedAt = now,
        };
        store.Add(entry);
        audit.RecordAction(Module, Entity, entry.Id.ToString(), "create");
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return entry;
    }

    /// <summary>Changes an entry and commits.</summary>
    public async Task UpdateAsync(TimeEntry entry, UpdateTime request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(request);
        await RequireEditableAsync(entry, cancellationToken).ConfigureAwait(false);
        if (request.Minutes is not null)
        {
            entry.Minutes = CheckMinutes(request.Minutes);
        }

        if (request.WorkDate is not null)
        {
            entry.WorkDate = CheckDate(request.WorkDate);
        }

        if (request.Note is not null)
        {
            entry.Note = CheckNote(request.Note);
        }

        if (request.Billable is { } billable)
        {
            entry.Billable = billable;
        }

        entry.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, Entity, entry.Id.ToString(), "update");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes an entry and commits.</summary>
    public async Task DeleteAsync(TimeEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await RequireEditableAsync(entry, cancellationToken).ConfigureAwait(false);
        store.Remove(entry);
        audit.RecordAction(Module, Entity, entry.Id.ToString(), "delete");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static int CheckMinutes(int? minutes)
        => minutes is >= 1 and <= 1440 ? minutes.Value : throw new EolentValidationException([ValidationItem.Invalid("minutes")]);

    private static DateOnly CheckDate(string? text)
        => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : throw new EolentValidationException([ValidationItem.Invalid("workDate")]);

    private static string? CheckNote(string? note)
    {
        var clean = HelpdeskText.Clean(note);
        return clean is { Length: > NoteLength } ? throw new EolentValidationException([ValidationItem.Invalid("note")]) : clean;
    }

    /// <summary>The entry's own author, or someone who holds <c>Helpdesk.Time.Manage</c>, may change it; the ticket must be open.</summary>
    private async Task RequireEditableAsync(TimeEntry entry, CancellationToken cancellationToken)
    {
        var caller = callers.Current ?? throw EolentException.NotFound();
        if (caller.Id != entry.UserId && !await permissions.HasAsync(caller, "Helpdesk.Time.Manage", cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Of(HelpdeskErrors.TimeNotOwn, 403);
        }

        var ticket = await tickets.FindAsync(entry.TicketId, cancellationToken).ConfigureAwait(false);
        if (ticket is not null && TicketStatuses.IsClosed(ticket.Status))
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
        catch (ConcurrencyConflictException)
        {
            // Someone changed the entry at the same moment: the caller repeats the call (PRD X3).
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }
    }
}
