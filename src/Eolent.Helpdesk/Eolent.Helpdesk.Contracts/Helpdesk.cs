using System;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Helpdesk.Contracts;

/// <summary>What another module or the customer's own product gives to open a ticket (PRD K1, T1). The first message arrives with the step that adds messages.</summary>
/// <param name="RequesterKind">One of <c>person</c>, <c>lead</c>, <c>user</c>.</param>
/// <param name="RequesterId">The person, lead or user.</param>
/// <param name="Subject">The subject, up to 255 characters.</param>
/// <param name="Priority"><c>low</c>, <c>normal</c> (the default), <c>high</c> or <c>urgent</c>.</param>
/// <param name="Category">A code of the tenant's list of categories.</param>
/// <param name="CompanyId">A Parties company, or none.</param>
public sealed record NewTicket(string RequesterKind, Guid RequesterId, string Subject, string? Priority = null, string? Category = null, Guid? CompanyId = null);

/// <summary>A ticket as another module may see it: ids and codes, nothing personal (PRD M3).</summary>
/// <param name="Id">The ticket.</param>
/// <param name="Number">Its number in the tenant.</param>
/// <param name="Status">One of the six status codes.</param>
/// <param name="Priority">The priority code.</param>
/// <param name="AssigneeId">The user who works it, or none.</param>
public sealed record TicketInfo(Guid Id, long Number, string Status, string Priority, Guid? AssigneeId);

/// <summary>
/// What other modules may use of the helpdesk (PRD K1, ADR 0009): the module is an optional dependency (ADR 0023), so a module that shows tickets works without it. Messages and the tickets linked to
/// a record follow with the steps of the plan that build them.
/// </summary>
public interface IHelpdesk
{
    /// <summary>Opens a ticket with the same rules as the HTTP operation and returns its id.</summary>
    Task<Guid> OpenTicketAsync(NewTicket ticket, CancellationToken cancellationToken);

    /// <summary>One ticket of the caller's tenant, or null.</summary>
    Task<TicketInfo?> GetTicketAsync(Guid ticketId, CancellationToken cancellationToken);
}
