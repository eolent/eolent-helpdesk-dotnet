using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Domain;

/// <summary>
/// A prepared answer (PRD SR1, ERD SavedReply): a name, the team it belongs to or everyone, and the id of the CRM e-mail template that holds its subject and body. The module keeps no text of its own;
/// the template is rendered by the CRM when a reply is sent, so the id is a reference without a foreign key (ADR 0009).
/// </summary>
public sealed class SavedReply : ITenantScoped, IVersioned
{
    /// <summary>The scope key of a reply for everyone.</summary>
    public const string EveryoneScope = "all";

    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The name, up to 100 characters; unique within the team (or among the replies for everyone).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The name trimmed and lower-cased, for the unique index; computed by the application.</summary>
    [AuditIgnore]
    public string NameKey { get; set; } = string.Empty;

    /// <summary>The team the reply belongs to, or null for everyone. It never changes.</summary>
    public Guid? TeamId { get; set; }

    /// <summary>The team id as 32 hex digits, or <see cref="EveryoneScope"/>: a column that is never null, so that both databases enforce the unique index the same way (a null team would be many values in one and one in the other).</summary>
    [AuditIgnore]
    public string ScopeKey { get; set; } = EveryoneScope;

    /// <summary>The CRM e-mail template that holds the subject and the body.</summary>
    public Guid CrmTemplateId { get; set; }

    /// <summary>Whether agents may choose it; an inactive reply is kept, never deleted.</summary>
    public bool Active { get; set; } = true;

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>When the reply was made.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}
