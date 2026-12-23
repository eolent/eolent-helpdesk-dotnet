using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Domain;

/// <summary>Time a support user spent on a ticket (PRD TE1, ERD TimeEntry). The module does not invoice it and keeps no balance (TE2).</summary>
public sealed class TimeEntry : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The ticket; a merge moves the entry to the surviving ticket (PRD T6).</summary>
    public Guid TicketId { get; set; }

    /// <summary>The user who worked; the one who logged the entry.</summary>
    public Guid UserId { get; set; }

    /// <summary>The duration in minutes, 1 to 1440.</summary>
    public int Minutes { get; set; }

    /// <summary>The day the work was done.</summary>
    public DateOnly WorkDate { get; set; }

    /// <summary>A note of up to 500 characters; a sensitive property, never in an event, log or audit entry.</summary>
    [AuditIgnore]
    public string? Note { get; set; }

    /// <summary>Whether the time can be billed to the requester's company.</summary>
    public bool Billable { get; set; }

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>When the entry was logged.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}
