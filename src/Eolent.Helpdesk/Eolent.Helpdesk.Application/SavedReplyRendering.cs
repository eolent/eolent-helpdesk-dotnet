using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;

namespace Eolent.Helpdesk.Application;

/// <summary>A saved reply filled in for one ticket: the text that is sent as the answer.</summary>
/// <param name="Body">The text of the answer.</param>
public sealed record RenderedReply(string Body);

/// <summary>
/// Fills a saved reply's CRM template for the requester of a ticket (PRD SR2). The CRM adapter replaces the default when the CRM is installed. The fields the module offers are named
/// <c>helpdesk.ticketNumber</c> and <c>helpdesk.ticketSubject</c>.
/// </summary>
public interface ISavedReplyRenderer
{
    /// <summary>The filled text of <paramref name="templateId"/> for the requester of <paramref name="ticket"/>, or null when it cannot be rendered (no CRM, or a requester who is not a CRM contact).</summary>
    Task<RenderedReply?> RenderAsync(Guid templateId, Ticket ticket, CancellationToken cancellationToken);
}

/// <summary>The renderer used until a CRM adapter is registered: it renders nothing, so a rule that sends a saved reply sends nothing and the audit says so.</summary>
public sealed class NoSavedReplyRenderer : ISavedReplyRenderer
{
    /// <inheritdoc />
    public Task<RenderedReply?> RenderAsync(Guid templateId, Ticket ticket, CancellationToken cancellationToken) => Task.FromResult<RenderedReply?>(null);
}
