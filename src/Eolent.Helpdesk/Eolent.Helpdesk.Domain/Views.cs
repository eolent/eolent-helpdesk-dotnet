using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Domain;

/// <summary>A view a tenant defined: a saved filter of the ticket list (PRD AS1, ERD TicketView). The built-in views are code, not rows.</summary>
public sealed class TicketView : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The name, up to 100 characters, unique in the tenant without regard to case.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The name trimmed and lower-cased, for the unique index; computed by the application.</summary>
    [AuditIgnore]
    public string NameKey { get; set; } = string.Empty;

    /// <summary>The filter as JSON (status, priority, category, team, tag, assignee, overdue, due before); checked when written.</summary>
    [AuditIgnore]
    public string Filter { get; set; } = "{}";

    /// <summary>Whether agents see it; a view is deactivated, never deleted.</summary>
    public bool Active { get; set; } = true;

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>When the view was made.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}
