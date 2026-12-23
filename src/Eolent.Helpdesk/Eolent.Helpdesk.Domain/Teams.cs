using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Domain;

/// <summary>A group of support users who work tickets together (PRD TM1, ERD Team). A team in use is deactivated, never deleted. Its calendar and business hours arrive with the step that measures them (DU2).</summary>
public sealed class Team : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The name, up to 100 characters, unique within the tenant.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The name trimmed and lower-cased, for the unique index; computed by the application.</summary>
    [AuditIgnore]
    public string NameKey { get; set; } = string.Empty;

    /// <summary>The name of a working-day calendar (a built-in one of the kernel such as <c>workingDays:CZ</c>, or one of the application), or null: every day counts (PRD DU2).</summary>
    public string? Calendar { get; set; }

    /// <summary>The IANA time zone of the opening hours, or null for UTC.</summary>
    public string? TimeZone { get; set; }

    /// <summary>The opening hours as JSON per weekday, or null: no business hours (PRD DU2).</summary>
    public string? OpeningHours { get; set; }

    /// <summary>The priority a ticket opened for the team starts with, or null for the module's default.</summary>
    public string? DefaultPriority { get; set; }

    /// <summary>Whether tickets can be given to the team; an inactive team stays on the tickets that have it.</summary>
    public bool Active { get; set; } = true;

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>When the team was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A user who is a member of a team (PRD TM1, ERD TeamMember). A user may be in several teams.</summary>
public sealed class TeamMember : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The team.</summary>
    public Guid TeamId { get; set; }

    /// <summary>The identity principal, an active user.</summary>
    public Guid UserId { get; set; }

    /// <summary>Whether the member marked themselves away, so that round-robin assignment skips them (PRD AS3).</summary>
    public bool Away { get; set; }

    /// <summary>When the member was added.</summary>
    public DateTimeOffset AddedAt { get; set; }
}
