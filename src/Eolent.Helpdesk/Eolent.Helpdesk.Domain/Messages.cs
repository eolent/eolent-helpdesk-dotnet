using System;
using System.Collections.Generic;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Domain;

/// <summary>Which way a message went.</summary>
public static class MessageDirections
{
    /// <summary>From the requester to the support side.</summary>
    public const string In = "in";

    /// <summary>From the support side to the requester.</summary>
    public const string Out = "out";
}

/// <summary>Who may see a message (PRD M1).</summary>
public static class MessageVisibilities
{
    /// <summary>The requester sees it: it is sent and shown in the portal.</summary>
    public const string Public = "public";

    /// <summary>An internal note: never shown to the requester, never sent, never in the portal.</summary>
    public const string Internal = "internal";
}

/// <summary>Who wrote a message (PRD M2).</summary>
public static class AuthorKinds
{
    /// <summary>A person of the support side.</summary>
    public const string User = "user";

    /// <summary>The requester.</summary>
    public const string Requester = "requester";

    /// <summary>A service principal acting for the support side.</summary>
    public const string Agent = "agent";

    /// <summary>The module itself (a trigger, a responder).</summary>
    public const string System = "system";

    /// <summary>Every code.</summary>
    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal) { User, Requester, Agent, System };
}

/// <summary>
/// One message or note of a ticket (PRD M1, M2, ERD TicketMessage). Written once. The body is a file of the files module that belongs to this row, never a column; addresses, participants, HTML and
/// attachments arrive with the step that adds channels.
/// </summary>
public sealed class TicketMessage : ITenantScoped
{
    /// <summary>The identifier; the files of the message belong to it.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The ticket.</summary>
    public Guid TicketId { get; set; }

    /// <summary>See <see cref="MessageDirections"/>.</summary>
    public string Direction { get; set; } = MessageDirections.Out;

    /// <summary>See <see cref="MessageVisibilities"/>.</summary>
    public string Visibility { get; set; } = MessageVisibilities.Public;

    /// <summary>See <see cref="AuthorKinds"/>.</summary>
    public string AuthorKind { get; set; } = AuthorKinds.User;

    /// <summary>The identity principal or the requester who wrote it, or null for the system.</summary>
    public Guid? AuthorId { get; set; }

    /// <summary>When it was written.</summary>
    public DateTimeOffset SentAt { get; set; }

    /// <summary>The file of the files module that holds the text; null after erasure (PRD D1) or when there is no text.</summary>
    public Guid? BodyFileId { get; set; }

    /// <summary>True for a message a machine wrote (an auto-reply, PRD R2).</summary>
    public bool Automatic { get; set; }

    /// <summary>True for a mail that carried the ticket's token or headers but came from an address the ticket did not know (PRD CH2): it is kept, but it vouches for nobody and changed nothing.</summary>
    public bool FromStranger { get; set; }

    /// <summary>The <c>Message-ID</c> header of an e-mail, or null for a message that did not come or go by mail; unique within the tenant, so one mail is stored once (PRD X2).</summary>
    public string? MessageId { get; set; }

    /// <summary>The <c>Message-ID</c> of the mail this one answers, or null.</summary>
    public string? InReplyTo { get; set; }

    /// <summary>The CRM activity logged for this message (PRD M4), or null; no foreign key.</summary>
    public Guid? CrmActivityId { get; set; }
}
