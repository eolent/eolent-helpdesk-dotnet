using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Domain;

/// <summary>The events a trigger reacts to (PRD TR1).</summary>
public static class TriggerEvents
{
    /// <summary>A ticket was created.</summary>
    public const string Created = "created";

    /// <summary>A ticket was changed (status, priority, category, team, assignee or tags).</summary>
    public const string Changed = "changed";

    /// <summary>The requester wrote a message.</summary>
    public const string RequesterMessage = "requesterMessage";

    /// <summary>Support wrote a public message.</summary>
    public const string SupportMessage = "supportMessage";

    /// <summary>The event of the time-based rules (PRD TR3): the job fires them, no change does. Their condition has a <c>time</c> part, and only theirs does.</summary>
    public const string Time = "time";

    /// <summary>The events a client may choose.</summary>
    public static readonly string[] Settable = [Created, Changed, RequesterMessage, SupportMessage, Time];
}

/// <summary>
/// A trigger (PRD TR1, ERD Trigger): data that says "when this happens to a ticket that looks like this, do these things". The condition and the actions are JSON the application validated when it was written.
/// A trigger that cannot be evaluated is switched off with a reason (PRD TR2).
/// </summary>
public sealed class Trigger : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The name, up to 100 characters, unique within the tenant without regard to case.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The name trimmed and lower-cased, for the unique index; computed by the application.</summary>
    [AuditIgnore]
    public string NameKey { get; set; } = string.Empty;

    /// <summary>The place in the order triggers run in, smallest first.</summary>
    public int SortOrder { get; set; }

    /// <summary>Whether the trigger runs.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>See <see cref="TriggerEvents"/>.</summary>
    public string Event { get; set; } = TriggerEvents.Created;

    /// <summary>The condition as JSON (what a ticket must look like); never null, <c>{}</c> matches every ticket.</summary>
    [AuditIgnore]
    public string Condition { get; set; } = "{}";

    /// <summary>The actions as a JSON array, in the order they run.</summary>
    [AuditIgnore]
    public string Actions { get; set; } = "[]";

    /// <summary>Why the application switched the trigger off, or null (PRD TR2). Switching it on again clears it.</summary>
    public string? DisabledReason { get; set; }

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>When the trigger was made.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// A trigger that ran for a ticket and an event (PRD TR2, ERD TriggerFiring). Written once. The unique index on trigger, ticket and key makes a trigger fire once per ticket and event, and
/// a time-based rule once per condition (PRD TR3), whatever repeats the work.
/// </summary>
public sealed class TriggerFiring : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The trigger.</summary>
    public Guid TriggerId { get; set; }

    /// <summary>The ticket.</summary>
    public Guid TicketId { get; set; }

    /// <summary>The event it fired for: <c>created</c>, the id of a message, or a fresh id for a change; a chained run adds its depth.</summary>
    public string FiringKey { get; set; } = string.Empty;

    /// <summary>When it fired.</summary>
    public DateTimeOffset FiredAt { get; set; }
}
