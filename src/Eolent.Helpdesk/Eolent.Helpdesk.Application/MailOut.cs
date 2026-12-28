using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Mail;

namespace Eolent.Helpdesk.Application;

/// <summary>
/// Sends a public answer to the requester by e-mail (PRD CH3, M5). The message is queued through the kernel's mail sender in the caller's unit of work (ADR 0027), so a rolled-back change sends
/// nothing, and it is sent only when a mail module is installed (without one the kernel's sender queues nothing and the answer is still stored). Its <c>Reply-To</c> carries the ticket's token, so the
/// reply comes back to the ticket; the subject carries the tag <c>[HD:token]</c> for clients that drop <c>Reply-To</c>. A note is never passed here.
/// </summary>
public sealed class MailOut(IMailStore mail, IRequesterDirectory directory, IMailSender sender, IAuditTrail audit, IIdGenerator ids)
{
    /// <summary>The most addresses an agent may copy on one answer.</summary>
    public const int MaxCopies = 10;

    private const int MaxSubject = 255;

    /// <summary>The addresses of <paramref name="copies"/> that are valid, lower-cased and without repeats; a bad one is a validation error on <c>cc</c>.</summary>
    public static IReadOnlyList<string> CheckCopies(IReadOnlyList<string>? copies)
    {
        if (copies is null || copies.Count == 0)
        {
            return [];
        }

        var clean = copies.Select(static c => c?.Trim() ?? string.Empty).Where(static c => c.Length > 0).DistinctBy(TicketMail.Key).ToList();
        return clean.Count > MaxCopies || clean.Any(static c => !MailLimits.IsAddress(c)) ? throw new EolentValidationException([ValidationItem.Invalid("cc")]) : clean;
    }

    /// <summary>
    /// Queues the answer <paramref name="message"/> (with the text <paramref name="text"/>) to the requester of <paramref name="ticket"/>, with <paramref name="copies"/> in the <c>Cc</c> header, and
    /// stores the addresses of the mail as the participants of the message. Returns false when there is nobody to write to (the requester has no address known to the directory and never wrote by mail):
    /// the answer is then in the ticket only.
    /// </summary>
    public async Task<bool> SendAsync(Ticket ticket, TicketMessage message, string text, IReadOnlyList<string> copies, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(copies);
        var to = await directory.AddressOfAsync(ticket.RequesterKind, ticket.RequesterId, cancellationToken).ConfigureAwait(false)
            ?? await mail.GetOpenerAddressAsync(ticket.Id, cancellationToken).ConfigureAwait(false);
        if (to is null || !MailLimits.IsAddress(to))
        {
            return false;
        }

        // Never write to an address of the tenant's own support desk: it would open or answer a ticket by itself (PRD CH4).
        var own = await mail.FindSupportKeysAsync([.. copies.Append(to).Select(TicketMail.BaseKey).Distinct()], cancellationToken).ConfigureAwait(false);
        if (own.Contains(TicketMail.BaseKey(to)))
        {
            return false;
        }

        var cc = copies.Where(c => !own.Contains(TicketMail.BaseKey(c)) && TicketMail.Key(c) != TicketMail.Key(to)).ToList();
        var supports = await mail.ListSupportAddressesAsync(cancellationToken).ConfigureAwait(false);
        var support = supports.Count > 0 ? supports[0] : null;
        var replyTo = support is null ? null : TicketMail.ReplyAddress(support.Address, ticket.Token);
        var queued = await sender.QueueAsync(new MailMessage("helpdesk-reply-" + message.Id.ToString("N"), [to], SubjectOf(ticket), text, null, replyTo, cc, null, null), cancellationToken).ConfigureAwait(false);
        if (queued == MailQueueResult.NotAvailable)
        {
            return false;
        }

        if (support is not null)
        {
            Add(message.Id, ParticipantRoles.From, support.Address);
        }

        Add(message.Id, ParticipantRoles.To, to);
        foreach (var address in cc)
        {
            Add(message.Id, ParticipantRoles.Cc, address);
        }

        audit.RecordAction("helpdesk", "TicketMessage", message.Id.ToString(), MailActions.Send);
        return true;
    }

    /// <summary>
    /// Queues the request to rate a solved ticket (PRD SA1) to its requester, in the caller's unit of work: one mail per ticket (the key is the ticket id), with the link <paramref name="portalLink"/> and no
    /// ticket text but the subject line, written in <paramref name="language"/> (<see cref="HelpdeskMailText"/>; English when it is none of the twelve). Nothing is queued when there is no address, the address is the tenant's own desk, or no mail module is installed; the portal asks all the same.
    /// </summary>
    public async Task<bool> SendRatingRequestAsync(Ticket ticket, string portalLink, string? language, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(portalLink);
        var to = await directory.AddressOfAsync(ticket.RequesterKind, ticket.RequesterId, cancellationToken).ConfigureAwait(false)
            ?? await mail.GetOpenerAddressAsync(ticket.Id, cancellationToken).ConfigureAwait(false);
        if (to is null || !MailLimits.IsAddress(to) || (await mail.FindSupportKeysAsync([TicketMail.BaseKey(to)], cancellationToken).ConfigureAwait(false)).Contains(TicketMail.BaseKey(to)))
        {
            return false;
        }

        var body = HelpdeskMailText.RatingRequest(language, ticket.Number, portalLink);
        var queued = await sender.QueueAsync(new MailMessage("helpdesk-rating-" + ticket.Id.ToString("N"), [to], SubjectOf(ticket), body, null, null, [], null, null), cancellationToken).ConfigureAwait(false);
        if (queued == MailQueueResult.NotAvailable)
        {
            return false;
        }

        audit.RecordAction("helpdesk", "SatisfactionRating", ticket.Id.ToString(), "rating-mail");
        return true;
    }

    /// <summary>The subject of the mail for a ticket: <c>Re: subject [HD:token]</c>, at most 255 characters.</summary>
    public static string SubjectOf(Ticket ticket)
    {
        var tag = " " + TicketMail.SubjectTagOf(ticket.Token);
        var subject = string.Join(' ', ticket.Subject.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        var head = subject.StartsWith("re:", StringComparison.OrdinalIgnoreCase) ? subject : "Re: " + subject;
        var room = MaxSubject - tag.Length;
        if (head.Length > room)
        {
            // Never cut between the two halves of a surrogate pair: the header would not be valid text.
            head = head[..(char.IsHighSurrogate(head[room - 1]) ? room - 1 : room)];
        }

        return head + tag;
    }

    private void Add(Guid messageId, string role, string address)
        => mail.Add(new MessageParticipant { Id = ids.NewId(), MessageId = messageId, Role = role, Address = address.Trim(), AddressKey = TicketMail.Key(address) });
}
