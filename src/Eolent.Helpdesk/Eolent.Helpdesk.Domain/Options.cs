using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Domain;

/// <summary>The lists a tenant keeps (PRD OL1, T3): categories, close reasons and the names of the six statuses. A value in use is deactivated, never deleted.</summary>
public static class OptionKinds
{
    /// <summary>What a ticket is about.</summary>
    public const string Category = "category";

    /// <summary>Why a ticket was closed.</summary>
    public const string CloseReason = "closeReason";

    /// <summary>The names a tenant shows for the six statuses; the six codes are fixed and only the names change (PRD T3).</summary>
    public const string StatusName = "statusName";

    /// <summary>Every kind.</summary>
    public static readonly string[] All = [Category, CloseReason, StatusName];

    /// <summary>Whether the codes of the list are fixed by the module, so a tenant renames but never adds or deactivates (PRD T3).</summary>
    public static bool IsFixed(string kind) => kind == StatusName;

    /// <summary>The values a tenant starts with (PRD OL1): the module installs them the first time the list is read, so it works at once.</summary>
    public static string[] Defaults(string kind) => kind switch
    {
        Category => ["question", "problem", "request", "other"],
        CloseReason => ["resolved", "no-response", "duplicate", "spam", "other"],
        StatusName => [.. TicketStatuses.All],
        _ => [],
    };
}

/// <summary>One value of an option list (PRD OL1). The names are kept per culture as a JSON object.</summary>
public sealed class OptionValue : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>See <see cref="OptionKinds"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The code; unique within the tenant and the kind. A status code keeps its camel case; the others are lower case with hyphens.</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>The display names by culture, a JSON object such as <c>{"en":"Question"}</c>.</summary>
    public string Names { get; set; } = "{}";

    /// <summary>The position in the list.</summary>
    public int Position { get; set; }

    /// <summary>Whether the value can be chosen; an inactive value stays on the records that have it.</summary>
    public bool Active { get; set; } = true;

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}
