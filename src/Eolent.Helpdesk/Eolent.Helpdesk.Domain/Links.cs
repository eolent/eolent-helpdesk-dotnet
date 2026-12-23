using System;
using System.Collections.Generic;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Domain;

/// <summary>The kinds of a link of a ticket (PRD T5).</summary>
public static class LinkKinds
{
    /// <summary>Another ticket that is related.</summary>
    public const string Related = "related";

    /// <summary>The ticket is a duplicate of another ticket.</summary>
    public const string DuplicateOf = "duplicateOf";

    /// <summary>A record of another module (module, entity type and id as text, no foreign key).</summary>
    public const string Record = "record";

    /// <summary>The ticket was merged into another (PRD T6); only a merge writes it.</summary>
    public const string MergedInto = "mergedInto";

    /// <summary>The kinds a client may add.</summary>
    public static readonly IReadOnlyList<string> Settable = [Related, DuplicateOf, Record];
}

/// <summary>A link from a ticket to another ticket or to a record of another module (PRD T5, ERD TicketLink). Holds ids and codes, never personal text.</summary>
public sealed class TicketLink : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The ticket the link belongs to (the one it was added to).</summary>
    public Guid TicketId { get; set; }

    /// <summary>See <see cref="LinkKinds"/>.</summary>
    public string Kind { get; set; } = LinkKinds.Related;

    /// <summary>The other ticket for a link between tickets, or null.</summary>
    public Guid? TargetTicketId { get; set; }

    /// <summary>The module of a linked record, or null.</summary>
    public string? Module { get; set; }

    /// <summary>The entity type of a linked record, or null.</summary>
    public string? EntityType { get; set; }

    /// <summary>The id of a linked record as text, or null.</summary>
    public string? EntityId { get; set; }

    /// <summary>The identity of the link for the unique index (with the kind), never null so that every database treats it alike: for tickets the two ids in order (the same from either end), for a record the ticket and the length-prefixed fields.</summary>
    public string TargetKey { get; set; } = string.Empty;

    /// <summary>When it was added.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Who added it.</summary>
    public Guid? CreatedBy { get; set; }
}
