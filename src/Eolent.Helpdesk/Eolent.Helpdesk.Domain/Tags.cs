using System;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Domain;

/// <summary>A label on a ticket (PRD T4, ERD TicketTag). The label is a short word or phrase the tenant chooses; two labels that differ only in case are the same tag.</summary>
public sealed class TicketTag : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The ticket.</summary>
    public Guid TicketId { get; set; }

    /// <summary>The label as it was first written, 1 to 50 characters.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>The label trimmed and lower-cased, what the unique index and the filters compare.</summary>
    public string LabelKey { get; set; } = string.Empty;

    /// <summary>When the tag was added.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Who added it; null when a trigger or the system did.</summary>
    public Guid? CreatedBy { get; set; }
}
