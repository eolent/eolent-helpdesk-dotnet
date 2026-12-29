using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Contracts;
using Eolent.Helpdesk.Application;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Infrastructure;

/// <summary>
/// The requester directory over the CRM (PRD CH2, K1): finds or creates the contact of an address through <see cref="ICrmModuleClient"/> and returns the lead or person as the requester of a ticket.
/// An erased contact, or an address kept only as a hash of one, is not a requester: the mail is dropped (null) so that the delivery does not fail and repeat for ever.
/// The CRM client joins the caller's unit of work (ADR 0009: modules of one application share it), so a rollback takes a created lead with it; any other refusal of the CRM fails the delivery, which the provider repeats.
/// The CRM contracts give no address of a contact, so <see cref="AddressOfAsync"/> says nothing and the module falls back to the address the ticket was opened from.
/// </summary>
public sealed class CrmRequesterDirectory(ICrmModuleClient crm) : IRequesterDirectory
{
    /// <inheritdoc />
    public async Task<RequesterRef?> FindOrCreateAsync(string address, string? name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        try
        {
            var contact = await crm.FindOrCreateContactByEmailAsync(address, string.IsNullOrWhiteSpace(name) ? address : name, cancellationToken).ConfigureAwait(false);
            return new RequesterRef(contact.Kind, contact.Id);
        }
        catch (EolentException exception) when (exception.Code == CrmErrors.ContactErased)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public Task<string?> AddressOfAsync(string kind, Guid id, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
}

/// <summary>
/// Puts a public message on the CRM timeline of the requester (PRD M4, K1) as an entry of this module: one entry per message (the message id is the event id, so a repeat writes nothing), a title with the
/// ticket number and the direction and never the subject or the text, and a link to the ticket. A requester who is a user, or a contact the CRM refuses, gets nothing; the entry is written in the caller's unit of work, so a rollback takes it too.
/// </summary>
public sealed class CrmMessageTimeline(ICrmModuleClient crm) : IMessageTimeline
{
    /// <inheritdoc />
    public async Task<Guid?> LogAsync(Ticket ticket, TicketMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(message);
        if (message.Visibility != MessageVisibilities.Public || ticket.RequesterKind is not (RequesterKinds.Lead or RequesterKinds.Person))
        {
            return null;
        }

        var kind = message.Direction == MessageDirections.In ? "ticket.message-in" : "ticket.message-out";
        var title = message.Direction == MessageDirections.In ? $"Ticket #{ticket.Number}: message from the requester" : $"Ticket #{ticket.Number}: answer sent";
        try
        {
            return await crm.AppendTimelineEntryAsync(
                new CrmRecordRef(ticket.RequesterKind, ticket.RequesterId),
                new CrmTimelineAppend(ticket.Id.ToString("D"), message.Id.ToString("D"), kind, title, $"/helpdesk/{ticket.Id:D}", message.SentAt),
                cancellationToken).ConfigureAwait(false);
        }
        catch (EolentException)
        {
            // The timeline is a side record: a refusal of the CRM (an erased contact, a limit) never fails the answer or the mail. A failure of the database is not an EolentException and still fails the change.
            return null;
        }
    }
}

/// <summary>The next member of a team by turns (PRD AS3): the CRM keeps the order in the pool <c>helpdesk:team:&lt;teamId&gt;</c> and records the turn in the caller's unit of work.</summary>
public sealed class CrmTeamAssignment(ICrmModuleClient crm) : ITeamAssignment
{
    /// <inheritdoc />
    public Task<Guid?> NextAsync(Guid teamId, IReadOnlyCollection<Guid> candidates, CancellationToken cancellationToken)
        => crm.NextAssigneeAsync("team:" + teamId.ToString("D"), candidates, cancellationToken);
}

/// <summary>
/// Fills a saved reply's CRM template (PRD SR1) for a lead or person requester through <see cref="ICrmModuleClient.RenderTemplateAsync"/>. The fields offered are <c>helpdesk.ticketNumber</c>, <c>helpdesk.ticketSubject</c> and, when the
/// setting <see cref="HelpdeskSettings.PortalBaseUrl"/> is set, <c>helpdesk.portalLink</c>; a template that uses a field without a value is refused by the CRM (PRD SR1). <c>helpdesk.agentName</c> waits for a caller to name (a rule has none). A requester who is a user has no CRM template language, so nothing is rendered. A refusal of the CRM (a missing field, a missing permission) is not caught: the rule that asked
/// is switched off with the code as its reason, so that an administrator sees it.
/// </summary>
public sealed class CrmSavedReplyRenderer(ICrmModuleClient crm, ISettings settings, ITenantContext tenantContext) : ISavedReplyRenderer
{
    /// <inheritdoc />
    public async Task<RenderedReply?> RenderAsync(Guid templateId, Ticket ticket, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (ticket.RequesterKind is not (RequesterKinds.Lead or RequesterKinds.Person))
        {
            return null;
        }

        var fields = new Dictionary<string, string>
        {
            ["helpdesk.ticketNumber"] = ticket.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["helpdesk.ticketSubject"] = ticket.Subject,
        };
        var baseUrl = await settings.GetAsync<string>(HelpdeskSettings.PortalBaseUrl, new SettingContext(tenantContext.CurrentTenantId), cancellationToken).ConfigureAwait(false);
        if (HelpdeskSettings.PortalLink(baseUrl) is { } link)
        {
            fields["helpdesk.portalLink"] = link;
        }

        var rendered = await crm.RenderTemplateAsync(templateId, new CrmRecordRef(ticket.RequesterKind, ticket.RequesterId), fields, cancellationToken).ConfigureAwait(false);
        return new RenderedReply(rendered.Body);
    }
}
