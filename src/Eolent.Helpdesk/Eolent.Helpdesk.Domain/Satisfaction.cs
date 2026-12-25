using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Domain;

/// <summary>The scores of a rating (PRD SA1).</summary>
public static class SatisfactionScores
{
    /// <summary>The requester is satisfied.</summary>
    public const string Good = "good";

    /// <summary>The requester is not satisfied.</summary>
    public const string Bad = "bad";

    /// <summary>Every score.</summary>
    public static readonly string[] All = [Good, Bad];
}

/// <summary>
/// The request to rate a ticket and the rating (PRD SA1, ERD SatisfactionRating). The row is written when the ticket first becomes solved and is the only request ever made for it; <see cref="Score"/> stays
/// null until the requester rates. At most one row per ticket (unique index).
/// </summary>
public sealed class SatisfactionRating : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The ticket; unique in the tenant.</summary>
    public Guid TicketId { get; set; }

    /// <summary>One of <see cref="SatisfactionScores"/>, or null until the requester rates.</summary>
    public string? Score { get; set; }

    /// <summary>The requester's comment, up to 2000 characters; personal, never in an event, log or audit entry.</summary>
    [AuditIgnore]
    public string? Comment { get; set; }

    /// <summary>When the requester last rated, or null.</summary>
    public DateTimeOffset? RatedAt { get; set; }

    /// <summary>When the request was made (the ticket became solved the first time).</summary>
    public DateTimeOffset RequestSentAt { get; set; }
}
