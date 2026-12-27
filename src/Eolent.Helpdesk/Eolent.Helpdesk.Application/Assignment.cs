using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Helpdesk.Application;

/// <summary>
/// Chooses the next person of a team by turns (PRD AS3). The order is not kept here: the CRM keeps it, so that one assignment engine serves both add-ons. The CRM adapter replaces the default when the CRM is installed.
/// The turn is recorded in the caller's unit of work.
/// </summary>
public interface ITeamAssignment
{
    /// <summary>The next of <paramref name="candidates"/> (the team's members who are not away) for the pool of <paramref name="teamId"/>, or null when there is nobody to choose.</summary>
    Task<Guid?> NextAsync(Guid teamId, IReadOnlyCollection<Guid> candidates, CancellationToken cancellationToken);
}

/// <summary>The assignment used until a CRM adapter is registered: it chooses nobody, so the ticket stays unassigned.</summary>
public sealed class NoTeamAssignment : ITeamAssignment
{
    /// <inheritdoc />
    public Task<Guid?> NextAsync(Guid teamId, IReadOnlyCollection<Guid> candidates, CancellationToken cancellationToken) => Task.FromResult<Guid?>(null);
}
