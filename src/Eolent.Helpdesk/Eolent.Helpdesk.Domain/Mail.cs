using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Domain;

/// <summary>The role of an address on a message (ERD MessageParticipant.role).</summary>
public static class ParticipantRoles
{
    /// <summary>The sender.</summary>
    public const string From = "from";

    /// <summary>A recipient.</summary>
    public const string To = "to";

    /// <summary>A copy.</summary>
    public const string Cc = "cc";
}

/// <summary>An address on a mail message: what the message was sent from and to (ERD MessageParticipant). The only place the module keeps an address it did not read from Parties or the CRM; never in a log, event or audit entry (PRD M3).</summary>
public sealed class MessageParticipant : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The message.</summary>
    public Guid MessageId { get; set; }

    /// <summary>See <see cref="ParticipantRoles"/>.</summary>
    public string Role { get; set; } = ParticipantRoles.From;

    /// <summary>The address as written, up to 320 characters.</summary>
    [AuditIgnore]
    public string Address { get; set; } = string.Empty;

    /// <summary>The address trimmed and lower-cased, for comparison.</summary>
    [AuditIgnore]
    public string AddressKey { get; set; } = string.Empty;
}

/// <summary>An address of the tenant at which the helpdesk receives mail (PRD CH1, ERD SupportAddress). Teams arrive with a later step; until then an address belongs to the tenant.</summary>
public sealed class SupportAddress : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The address as written.</summary>
    public string Address { get; set; } = string.Empty;

    /// <summary>The address trimmed and lower-cased; unique within the tenant.</summary>
    public string AddressKey { get; set; } = string.Empty;

    /// <summary>The team the address belongs to (PRD CH1): a ticket opened by mail to it is the team's, or null.</summary>
    public Guid? TeamId { get; set; }

    /// <summary>When it was added.</summary>
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A sender from whom no ticket is opened (PRD T8, CH5, ERD BlockedSender).</summary>
public sealed class BlockedSender : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The address trimmed and lower-cased; unique within the tenant.</summary>
    [AuditIgnore]
    public string AddressKey { get; set; } = string.Empty;

    /// <summary>When it was blocked.</summary>
    public DateTimeOffset AddedAt { get; set; }

    /// <summary>The user who blocked it.</summary>
    public Guid? AddedBy { get; set; }

    /// <summary>How many messages from it were dropped (PRD CH5).</summary>
    public long DroppedCount { get; set; }
}

/// <summary>The count of messages from one address in the current hour, and the time until which it opens no ticket (PRD CH4, ERD LoopGuard).</summary>
public sealed class LoopGuard : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The address trimmed and lower-cased; unique within the tenant.</summary>
    [AuditIgnore]
    public string AddressKey { get; set; } = string.Empty;

    /// <summary>When the counted hour started.</summary>
    public DateTimeOffset WindowStart { get; set; }

    /// <summary>How many messages arrived in it.</summary>
    public int Count { get; set; }

    /// <summary>No ticket is opened from the address before this time, or null.</summary>
    public DateTimeOffset? BlockedUntil { get; set; }
}
