using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Domain;

/// <summary>The status codes stored in the tables and shown by the API (PRD T2, T3): six codes whose meaning a tenant cannot change, only the names it shows.</summary>
public static class TicketStatuses
{
    /// <summary>Opened, not yet looked at.</summary>
    public const string New = "new";

    /// <summary>Being worked.</summary>
    public const string Open = "open";

    /// <summary>Waiting for an answer of the requester.</summary>
    public const string WaitingForRequester = "waitingForRequester";

    /// <summary>Waiting for a third party.</summary>
    public const string WaitingForThirdParty = "waitingForThirdParty";

    /// <summary>Solved; closes by itself after the tenant's number of days (set by the job, TR3).</summary>
    public const string Solved = "solved";

    /// <summary>Final: no more changes except T9 and erasure (PRD T2, T7).</summary>
    public const string Closed = "closed";

    /// <summary>Every status code.</summary>
    public static readonly string[] All = [New, Open, WaitingForRequester, WaitingForThirdParty, Solved, Closed];

    /// <summary>The statuses an agent sets directly (PRD T2): never <c>new</c> (only a new ticket has it) and never <c>closed</c> (the job and merge, spam and erasure set it).</summary>
    public static readonly string[] AgentSettable = [Open, WaitingForRequester, WaitingForThirdParty, Solved];

    /// <summary>Whether the ticket is closed.</summary>
    public static bool IsClosed(string status) => status == Closed;

    /// <summary>Whether the ticket counts as active for the views and the due-time indexes: not solved and not closed.</summary>
    public static bool IsActive(string status) => status is not (Solved or Closed);
}

/// <summary>The priority codes (PRD T1).</summary>
public static class TicketPriorities
{
    /// <summary>Low.</summary>
    public const string Low = "low";

    /// <summary>Normal, the default.</summary>
    public const string Normal = "normal";

    /// <summary>High.</summary>
    public const string High = "high";

    /// <summary>Urgent.</summary>
    public const string Urgent = "urgent";

    /// <summary>Every priority, lowest first.</summary>
    public static readonly string[] All = [Low, Normal, High, Urgent];
}

/// <summary>Where a ticket came from (ERD Ticket.channel).</summary>
public static class TicketChannels
{
    /// <summary>An inbound e-mail.</summary>
    public const string Email = "email";

    /// <summary>The public web form.</summary>
    public const string Form = "form";

    /// <summary>The portal.</summary>
    public const string Portal = "portal";

    /// <summary>The API, by a service or another module.</summary>
    public const string Api = "api";

    /// <summary>A support user typed it in.</summary>
    public const string Agent = "agent";

    /// <summary>Every channel.</summary>
    public static readonly string[] All = [Email, Form, Portal, Api, Agent];
}

/// <summary>Who the requester of a ticket is (ERD Ticket.requesterKind): a Parties person, a CRM lead, or a signed-in user.</summary>
public static class RequesterKinds
{
    /// <summary>A person of Parties.</summary>
    public const string Person = "person";

    /// <summary>A lead of the CRM.</summary>
    public const string Lead = "lead";

    /// <summary>An identity principal: an employee or a customer with an account.</summary>
    public const string User = "user";

    /// <summary>Every kind.</summary>
    public static readonly string[] All = [Person, Lead, User];
}

/// <summary>The fields a <see cref="TicketChange"/> can name (ERD TicketChange.field).</summary>
public static class TicketFields
{
    /// <summary>The status.</summary>
    public const string Status = "status";

    /// <summary>The priority.</summary>
    public const string Priority = "priority";

    /// <summary>The team.</summary>
    public const string Team = "team";

    /// <summary>The assignee.</summary>
    public const string Assignee = "assignee";

    /// <summary>The category.</summary>
    public const string Category = "category";

    /// <summary>The company.</summary>
    public const string Company = "company";

    /// <summary>The requester (a lead that became a person, PRD T9).</summary>
    public const string Requester = "requester";

    /// <summary>When the first response is due (PRD DU1).</summary>
    public const string FirstResponseDue = "firstResponseDue";

    /// <summary>When the resolution is due (PRD DU1).</summary>
    public const string ResolutionDue = "resolutionDue";
}

/// <summary>Where a change came from (ERD TicketChange.source).</summary>
public static class ChangeSources
{
    /// <summary>A user.</summary>
    public const string User = "user";

    /// <summary>A trigger.</summary>
    public const string Trigger = "trigger";

    /// <summary>A service-level provider.</summary>
    public const string ServiceLevel = "serviceLevel";

    /// <summary>A responder.</summary>
    public const string Responder = "responder";

    /// <summary>The system itself (a job, an event of another module).</summary>
    public const string System = "system";
}

/// <summary>One question or problem of one requester (PRD T1). Never deleted (PRD T7): closed, merged or erased in place.</summary>
public sealed class Ticket : ITenantScoped, IVersioned
{
    /// <summary>The identifier, a UUIDv7 from <c>IIdGenerator</c>.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant the row belongs to; the data layer stamps it and never lets it change.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The number, unique in the tenant and increasing; gaps are possible (PRD T1).</summary>
    public long Number { get; set; }

    /// <summary>The subject; replaced by a placeholder on erasure (PRD D1).</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>See <see cref="RequesterKinds"/>.</summary>
    public string RequesterKind { get; set; } = RequesterKinds.User;

    /// <summary>A Parties person, a CRM lead or an identity principal; no foreign key.</summary>
    public Guid RequesterId { get; set; }

    /// <summary>A Parties company, or null.</summary>
    public Guid? CompanyId { get; set; }

    /// <summary>See <see cref="TicketStatuses"/>.</summary>
    public string Status { get; set; } = TicketStatuses.New;

    /// <summary>See <see cref="TicketPriorities"/>.</summary>
    public string Priority { get; set; } = TicketPriorities.Normal;

    /// <summary>A code of the tenant's category list (PRD OL1), or null.</summary>
    public string? Category { get; set; }

    /// <summary>The team, or null. The teams arrive with a later step; until then the API does not set it.</summary>
    public Guid? TeamId { get; set; }

    /// <summary>The identity principal who works the ticket, or null.</summary>
    public Guid? AssigneeId { get; set; }

    /// <summary>See <see cref="TicketChannels"/>.</summary>
    public string Channel { get; set; } = TicketChannels.Agent;

    /// <summary>The random reply token of PRD CH2; unique within the tenant.</summary>
    [AuditIgnore]
    public string Token { get; set; } = string.Empty;

    /// <summary>When the last message (or the opening of the ticket) happened; for the views and the collision check of PRD AS5.</summary>
    public DateTimeOffset LastMessageAt { get; set; }

    /// <summary>The last time the ticket moved to <c>solved</c> (PRD DU4), or null.</summary>
    public DateTimeOffset? SolvedAt { get; set; }

    /// <summary>When the ticket was closed; set exactly while the status is <c>closed</c>.</summary>
    public DateTimeOffset? ClosedAt { get; set; }

    /// <summary>When the first response is due, or null (PRD DU1).</summary>
    public DateTimeOffset? FirstResponseDueAt { get; set; }

    /// <summary>When the resolution is due, or null (PRD DU1).</summary>
    public DateTimeOffset? ResolutionDueAt { get; set; }

    /// <summary>When the status last changed (PRD TR3), or null for a ticket from before this was kept (then the last change of the row stands in).</summary>
    public DateTimeOffset? StatusChangedAt { get; set; }

    /// <summary>When the first public message from the support side was sent (PRD DU4), or null.</summary>
    public DateTimeOffset? FirstRespondedAt { get; set; }

    /// <summary>Seconds of calendar time from creation to the first response (PRD DU4), or null. Business hours arrive with the teams' calendars.</summary>
    public long? FirstResponseSeconds { get; set; }

    /// <summary>Seconds of calendar time from creation to the last move to <c>solved</c> (PRD DU4), or null.</summary>
    public long? ResolutionSeconds { get; set; }

    /// <summary>The seconds of the team's opening hours between creation and the first response (PRD DU4); null without a team that has opening hours.</summary>
    public long? FirstResponseBusinessSeconds { get; set; }

    /// <summary>The seconds of the team's opening hours between creation and the last move to solved (PRD DU4).</summary>
    public long? ResolutionBusinessSeconds { get; set; }

    /// <summary>The ticket this one was merged into (PRD T6), or null; set only while closed.</summary>
    public Guid? MergedIntoId { get; set; }

    /// <summary>The closed ticket this one follows up (PRD T2): a requester's message to a closed ticket opens a new ticket that links back; null for any other ticket.</summary>
    public Guid? FollowUpOfId { get; set; }

    /// <summary>Whether the ticket was marked as spam (PRD T8).</summary>
    public bool Spam { get; set; }

    /// <summary>When the ticket's personal data was erased (PRD D1), or null.</summary>
    public DateTimeOffset? ErasedAt { get; set; }

    /// <summary>Who opened the ticket: a user or a service, or null when the system did.</summary>
    public Guid? CreatedBy { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token and the version the API shows; the data layer sets it on every change.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change: kept out of the change sets of the audit entries.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One change of a ticket's status, priority, team, assignee, category, company or requester, with its time and who made it (PRD T4, ERD TicketChange). Written once; holds codes and ids, never personal text.</summary>
public sealed class TicketChange : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The ticket.</summary>
    public Guid TicketId { get; set; }

    /// <summary>See <see cref="TicketFields"/>.</summary>
    public string Field { get; set; } = string.Empty;

    /// <summary>The value before (a code or an id), or null for the first row of a field.</summary>
    public string? FromValue { get; set; }

    /// <summary>The value after (a code or an id), or null when cleared.</summary>
    public string? ToValue { get; set; }

    /// <summary>When it happened.</summary>
    public DateTimeOffset ChangedAt { get; set; }

    /// <summary>The principal who made the change; null when a trigger or a provider did.</summary>
    public Guid? ChangedBy { get; set; }

    /// <summary>The trigger that made the change, or null.</summary>
    public Guid? TriggerId { get; set; }

    /// <summary>See <see cref="ChangeSources"/>.</summary>
    public string Source { get; set; } = ChangeSources.User;
}

/// <summary>The last ticket number of a tenant (ERD TicketCounter): one row per tenant, advanced in the transaction that creates the ticket.</summary>
public sealed class TicketCounter : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant; unique.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The number of the newest ticket; 0 before the first.</summary>
    public long LastNumber { get; set; }
}
