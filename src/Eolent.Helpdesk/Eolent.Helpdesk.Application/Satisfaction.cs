using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;

namespace Eolent.Helpdesk.Application;

/// <summary>What a requester sends to rate a ticket (PRD SA1).</summary>
/// <param name="Score"><c>good</c> or <c>bad</c>.</param>
/// <param name="Comment">A comment of up to 2000 characters; optional. An empty comment clears the earlier one.</param>
public sealed record RateTicket(string? Score, string? Comment = null);

/// <summary>The event data of a request to rate and of a rating: ids and the score, never the comment.</summary>
/// <param name="TicketId">The ticket.</param>
/// <param name="Score">The score, or null for a request.</param>
public sealed record TicketRatingEventData(Guid TicketId, string? Score);

/// <summary>The persistence the rating use cases need.</summary>
public interface ISatisfactionStore
{
    /// <summary>The tracked rating of a ticket, or null.</summary>
    Task<SatisfactionRating?> GetForTicketAsync(Guid ticketId, CancellationToken cancellationToken);

    /// <summary>Starts tracking a rating.</summary>
    void Add(SatisfactionRating rating);
}

/// <summary>
/// The rating use cases (PRD SA1): the request when a ticket first becomes solved, and the requester's rating, which can be changed until the ticket is closed. The request is made once; a ticket that is
/// reopened and solved again is not asked again.
/// </summary>
public sealed class SatisfactionService(
    ISatisfactionStore store,
    MailOut mailOut,
    ISettings settings,
    ITenantContext tenantContext,
    ICallerAccessor callers,
    IUnitOfWork unit,
    IOutbox outbox,
    IAuditTrail audit,
    IIdGenerator ids,
    TimeProvider time)
{
    /// <summary>The most characters of a comment.</summary>
    public const int CommentLength = 2000;

    private const string Module = "helpdesk";
    private const string Entity = "SatisfactionRating";

    /// <summary>
    /// Asks the requester of a ticket that has just become solved to rate it, in the caller's unit of work and without committing: nothing when the tenant switched ratings off or the request was made before.
    /// The request is the event <c>helpdesk.ticket.rating-requested</c>, which the e-mail and the portal answer.
    /// </summary>
    public async Task RequestAsync(Ticket ticket, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        var enabled = await settings.GetAsync<bool>(HelpdeskSettings.SatisfactionEnabled, new SettingContext(tenantContext.CurrentTenantId), cancellationToken).ConfigureAwait(false);
        if (!enabled || await store.GetForTicketAsync(ticket.Id, cancellationToken).ConfigureAwait(false) is not null)
        {
            return;
        }

        var rating = new SatisfactionRating { Id = ids.NewId(), TicketId = ticket.Id, RequestSentAt = time.GetUtcNow() };
        store.Add(rating);
        audit.RecordAction(Module, Entity, rating.Id.ToString(), "request");
        outbox.Publish(HelpdeskEvents.TicketRatingRequested, new TicketRatingEventData(ticket.Id, null), ticket.Id.ToString());
        var baseUrl = await settings.GetAsync<string>(HelpdeskSettings.PortalBaseUrl, new SettingContext(tenantContext.CurrentTenantId), cancellationToken).ConfigureAwait(false);
        if (Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var root) && root.Scheme is "https" or "http" && string.IsNullOrEmpty(root.Query) && string.IsNullOrEmpty(root.Fragment))
        {
            var language = await settings.GetAsync<string>(HelpdeskSettings.MailLanguage, new SettingContext(tenantContext.CurrentTenantId), cancellationToken).ConfigureAwait(false);
            _ = await mailOut.SendRatingRequestAsync(ticket, root.GetLeftPart(UriPartial.Path).TrimEnd('/') + HelpdeskSettings.PortalPagePath, language, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The rating row of a ticket (the request and what the requester answered), or a not found error.</summary>
    public async Task<SatisfactionRating> GetRequiredAsync(Guid ticketId, CancellationToken cancellationToken)
        => await store.GetForTicketAsync(ticketId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>
    /// Records the rating of the ticket's requester and commits. Only the requester rates (a ticket of someone else is not found), only a ticket that was asked for a rating, and only until it is closed.
    /// </summary>
    public async Task<SatisfactionRating> RateAsync(Ticket ticket, RateTicket request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(request);
        if (callers.Current is not { Kind: PrincipalKind.User } caller || ticket.RequesterKind != RequesterKinds.User || ticket.RequesterId != caller.Id)
        {
            throw EolentException.NotFound();
        }

        var rating = await store.GetForTicketAsync(ticket.Id, cancellationToken).ConfigureAwait(false)
            ?? throw EolentException.Of(HelpdeskErrors.RatingNotRequested, 409);
        if (TicketStatuses.IsClosed(ticket.Status))
        {
            throw EolentException.Of(HelpdeskErrors.TicketClosed, 409);
        }

        var score = HelpdeskText.Clean(request.Score);
        if (score is null || !Array.Exists(SatisfactionScores.All, s => s == score))
        {
            throw new EolentValidationException([ValidationItem.Invalid("score")]);
        }

        var comment = HelpdeskText.Clean(request.Comment);
        if (comment is { Length: > CommentLength })
        {
            throw new EolentValidationException([ValidationItem.Invalid("comment")]);
        }

        rating.Score = score;
        rating.Comment = comment;
        rating.RatedAt = time.GetUtcNow();
        audit.RecordAction(Module, Entity, rating.Id.ToString(), "rate");
        outbox.Publish(HelpdeskEvents.TicketRated, new TicketRatingEventData(ticket.Id, score), ticket.Id.ToString());
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return rating;
    }
}
