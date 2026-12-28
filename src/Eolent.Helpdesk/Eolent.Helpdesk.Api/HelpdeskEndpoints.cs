using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Helpdesk.Application;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Helpdesk.Api;

/// <summary>A ticket as the API shows it. No message text and no address: the module's events and logs never carry them either (PRD M3).</summary>
public sealed record TicketResponse(
    Guid Id,
    long Number,
    string Subject,
    string RequesterKind,
    Guid RequesterId,
    Guid? CompanyId,
    string Status,
    string Priority,
    string? Category,
    Guid? TeamId,
    Guid? AssigneeId,
    string Channel,
    Guid? FollowUpOfId,
    DateTimeOffset LastMessageAt,
    DateTimeOffset? SolvedAt,
    DateTimeOffset? ClosedAt,
    string Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? FirstResponseDueAt = null,
    DateTimeOffset? ResolutionDueAt = null,
    DateTimeOffset? FirstRespondedAt = null,
    long? FirstResponseSeconds = null,
    long? ResolutionSeconds = null,
    long? FirstResponseBusinessSeconds = null,
    long? ResolutionBusinessSeconds = null,
    DateTimeOffset? ErasedAt = null);

/// <summary>A ticket as its requester sees it in the portal (PRD PO1): no assignee, team, priority, due times or measured times.</summary>
public sealed record PortalTicketResponse(Guid Id, long Number, string Subject, string Status, string? Category, DateTimeOffset CreatedAt, DateTimeOffset LastMessageAt, DateTimeOffset? SolvedAt, DateTimeOffset? ClosedAt, string Version);

/// <summary>The caller's own tickets, newest first.</summary>
public sealed record PortalTicketListResponse(IReadOnlyList<PortalTicketResponse> Items);

/// <summary>A public message as its requester sees it: no author id.</summary>
public sealed record PortalMessageResponse(Guid Id, string Direction, string AuthorKind, DateTimeOffset SentAt, string? Body);

/// <summary>A page of the public messages of a ticket.</summary>
public sealed record PortalMessageListResponse(IReadOnlyList<PortalMessageResponse> Items, string? NextCursor);

/// <summary>The envelope of a list of tickets (spec/api-conventions.md section 5).</summary>
public sealed record TicketListResponse(IReadOnlyList<TicketResponse> Items, string? NextCursor, int? TotalCount = null);

/// <summary>Body of <c>helpdeskTicketsSetStatus</c>.</summary>
public sealed record SetTicketStatusBody(string? Status);

/// <summary>The answer of <c>helpdeskTicketsMarkSpam</c>: the closed ticket and whether its sender was blocked.</summary>
public sealed record MarkSpamResponse(TicketResponse Ticket, bool SenderBlocked);

/// <summary>One link of a ticket (PRD T5).</summary>
public sealed record LinkResponse(Guid Id, string Kind, string Direction, Guid? TicketId, string? Module, string? EntityType, string? EntityId, DateTimeOffset CreatedAt, Guid? CreatedBy);

/// <summary>A trigger: an event, a condition on the ticket and actions (PRD TR1). <c>disabledReason</c> says why the application switched it off (PRD TR2).</summary>
public sealed record TriggerResponse(Guid Id, string Name, string Event, int SortOrder, bool Enabled, string? DisabledReason, TriggerCondition Condition, IReadOnlyList<TriggerAction> Actions, string Version, DateTimeOffset CreatedAt);

/// <summary>The triggers in the order they run.</summary>
public sealed record TriggerListResponse(IReadOnlyList<TriggerResponse> Items);

/// <summary>The tags of a ticket, oldest first (PRD T4).</summary>
public sealed record TagListResponse(IReadOnlyList<string> Items);

/// <summary>The links of a ticket.</summary>
public sealed record LinkListResponse(IReadOnlyList<LinkResponse> Items);

/// <summary>One change of a ticket.</summary>
public sealed record TicketChangeResponse(string Field, string? From, string? To, DateTimeOffset At, Guid? By, string Source, Guid? TriggerId = null);

/// <summary>The history of a ticket.</summary>
public sealed record TicketHistoryResponse(IReadOnlyList<TicketChangeResponse> Items);

/// <summary>A message or note of a ticket with its text. The text is in the response only: no log, trace, event or audit entry of the module carries it (PRD M3).</summary>
public sealed record MessageResponse(Guid Id, string Direction, string Visibility, string AuthorKind, Guid? AuthorId, DateTimeOffset SentAt, string? Body);

/// <summary>A page of the conversation of a ticket, oldest first (spec/api-conventions.md section 5).</summary>
public sealed record MessageListResponse(IReadOnlyList<MessageResponse> Items, string? NextCursor);

/// <summary>A value of an option list.</summary>
public sealed record OptionResponse(Guid Id, string Kind, string Code, IReadOnlyDictionary<string, string> Names, int Position, bool Active, string Version);

/// <summary>The values of an option list.</summary>
public sealed record OptionListResponse(IReadOnlyList<OptionResponse> Items);

/// <summary>Body of <c>helpdeskOptionsUpdate</c>: every property is optional.</summary>
public sealed record UpdateOptionBody(IReadOnlyDictionary<string, string>? Names, int? Position, bool? Active);

/// <summary>A support address.</summary>
public sealed record SupportAddressResponse(Guid Id, string Address, DateTimeOffset CreatedAt, Guid? TeamId = null);

/// <summary>A category of the knowledge base (PRD KB1).</summary>
public sealed record ArticleCategoryResponse(Guid Id, IReadOnlyDictionary<string, string> Names, int SortOrder, string Visibility, string Version, DateTimeOffset CreatedAt);

/// <summary>The categories the caller may see, by place.</summary>
public sealed record ArticleCategoryListResponse(IReadOnlyList<ArticleCategoryResponse> Items);

/// <summary>An article as the caller sees it; <c>body</c> is absent in a list (PRD KB1, KB2).</summary>
public sealed record ArticleResponse(Guid Id, Guid CategoryId, string Slug, string Language, string Visibility, string State, string Title, string? Body, DateTimeOffset? PublishedAt, Guid? PublishedBy, bool HasDraftChanges, int Views, int HelpfulYes, int HelpfulNo, string Version, DateTimeOffset CreatedAt);

/// <summary>The articles that match, at most 100.</summary>
public sealed record ArticleListResponse(IReadOnlyList<ArticleResponse> Items);

/// <summary>A published version of an article; the text is only in the single version.</summary>
public sealed record ArticleVersionResponse(Guid Id, string Title, string? Body, DateTimeOffset PublishedAt, Guid PublishedBy);

/// <summary>The versions of an article, newest first.</summary>
public sealed record ArticleVersionListResponse(IReadOnlyList<ArticleVersionResponse> Items);

/// <summary>A time entry (PRD TE1).</summary>
public sealed record TimeEntryResponse(Guid Id, Guid TicketId, Guid UserId, int Minutes, string WorkDate, string? Note, bool Billable, string Version, DateTimeOffset CreatedAt);

/// <summary>A view (PRD AS1): the built-in ones have a code as id and no version.</summary>
public sealed record ViewResponse(string Id, string Name, bool BuiltIn, ViewFilter Filter, bool Active, string? Version);

/// <summary>The views a caller may use.</summary>
public sealed record ViewListResponse(IReadOnlyList<ViewResponse> Items);

/// <summary>The request to rate a ticket and the rating (PRD SA1).</summary>
public sealed record RatingResponse(Guid TicketId, string? Score, string? Comment, DateTimeOffset? RatedAt, DateTimeOffset RequestSentAt);

/// <summary>The time entries that match, newest day first, at most 500.</summary>
public sealed record TimeEntryListResponse(IReadOnlyList<TimeEntryResponse> Items);

/// <summary>A member of a team.</summary>
public sealed record TeamMemberResponse(Guid UserId, bool Away, DateTimeOffset AddedAt);

/// <summary>A team with its members (PRD TM1).</summary>
public sealed record TeamResponse(Guid Id, string Name, string? DefaultPriority, string? Calendar, string? TimeZone, IReadOnlyDictionary<string, string[]> OpeningHours, bool Active, string Version, DateTimeOffset CreatedAt, IReadOnlyList<TeamMemberResponse> Members);

/// <summary>The teams of the tenant.</summary>
public sealed record TeamListResponse(IReadOnlyList<TeamResponse> Items);

/// <summary>Body of <c>helpdeskTeamsAddMember</c>.</summary>
public sealed record AddTeamMemberBody(Guid? UserId);

/// <summary>A saved reply: a name, the team (null for everyone) and the CRM template that holds its text (PRD SR1).</summary>
public sealed record SavedReplyResponse(Guid Id, string Name, Guid? TeamId, Guid CrmTemplateId, bool Active, string Version, DateTimeOffset CreatedAt);

/// <summary>The saved replies.</summary>
public sealed record SavedReplyListResponse(IReadOnlyList<SavedReplyResponse> Items);

/// <summary>Body of <c>helpdeskTeamsSetAway</c>.</summary>
public sealed record SetAwayBody(bool Away);

/// <summary>The support addresses of the tenant.</summary>
public sealed record SupportAddressListResponse(IReadOnlyList<SupportAddressResponse> Items);

/// <summary>A blocked sender: the address in its comparison form, and how many of its messages were dropped.</summary>
public sealed record BlockedSenderResponse(Guid Id, string Address, DateTimeOffset AddedAt, Guid? AddedBy, long DroppedCount);

/// <summary>The blocked senders of the tenant.</summary>
public sealed record BlockedSenderListResponse(IReadOnlyList<BlockedSenderResponse> Items);

/// <summary>The operations of the module, each declared once with <c>EolentOperation</c> (run the tests with <c>EOLENT_UPDATE_MANIFESTS=1</c> to rewrite the manifest <c>operations</c>).</summary>
public static class HelpdeskEndpoints
{
    /// <summary>The module's manifest name.</summary>
    public const string Module = "helpdesk";

    private const string TicketCursor = "helpdesk-tickets";
    private const string MessageCursor = "helpdesk-messages";

    private static readonly ListQuerySpec MessageSpec = new()
    {
        Filterable = [],
        Sortable = ["sentAt"],
        DefaultSort = new ListSort("sentAt", Descending: false),
    };

    private static readonly ListQuerySpec TicketSpec = new()
    {
        Filterable = [new ListFilterSpec("status"), new ListFilterSpec("assignee"), new ListFilterSpec("priority"), new ListFilterSpec("category"), new ListFilterSpec("requester"), new ListFilterSpec("overdue"), new ListFilterSpec("team"), new ListFilterSpec("tag")],
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
    };

    /// <summary>Maps the operations of the module.</summary>
    public static IEndpointRouteBuilder MapEolentHelpdesk(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/api/v1/helpdesk/tickets", (Func<HttpContext, TicketService, ListCursorCodec, TimeProvider, Task<IResult>>)ListTicketsAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskTicketsList", Tenancy.TenantScoped, "Ticket", "The tickets that are not closed and not spam, newest first; filter[status], filter[assignee] (a user id, or none for the unassigned ones), filter[priority], filter[category], filter[requester], filter[team] (a team id), filter[tag] (a tag, without regard to case), filter[overdue]=true (not solved or closed and past a due time that is not met, PRD DU3).")
            .EolentList(TicketSpec)
            .Produces<TicketListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/tickets", (Func<HttpContext, TicketService, Task<IResult>>)CreateTicketAsync)
            .RequirePermission("Helpdesk.Tickets.Create")
            .EolentOperation(Module, "helpdeskTicketsCreate", Tenancy.TenantScoped, "Ticket", "Open a ticket: a requester (kind and id) and a subject are required. The ticket gets the next number of the tenant.")
            .Idempotent()
            .Accepts<CreateTicket>("application/json")
            .EmitsETag()
            .Produces<TicketResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/helpdesk/tickets/{ticketId}", (Func<string, HttpContext, TicketService, Task<IResult>>)GetTicketAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskTicketsGet", Tenancy.TenantScoped, "Ticket", "One ticket.")
            .EmitsETag()
            .Produces<TicketResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/helpdesk/tickets/{ticketId}", (Func<string, HttpContext, TicketService, Task<IResult>>)UpdateTicketAsync)
            .RequirePermission("Helpdesk.Tickets.Update")
            .EolentOperation(Module, "helpdeskTicketsUpdate", Tenancy.TenantScoped, "Ticket", "Change the subject, priority, category, assignee, company, team (the ticket keeps its priority when the team changes; an assignee outside the new team is cleared) or the due times firstResponseDueAt and resolutionDueAt (JSON Merge Patch; UTC times in ISO 8601); a closed ticket is refused with 409.")
            .Accepts<UpdateTicket>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<TicketResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/tickets/{ticketId}/actions/mark-spam", (Func<string, HttpContext, TicketService, SpamService, Task<IResult>>)MarkSpamAsync)
            .RequirePermission("Helpdesk.Tickets.Update")
            .EolentOperation(Module, "helpdeskTicketsMarkSpam", Tenancy.TenantScoped, "Ticket", "Mark a ticket as spam: it becomes closed and leaves the lists; with blockSender the address of the one who wrote to open it is put on the blocked senders list. A closed ticket is refused with 409.")
            .Accepts<MarkSpam>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<MarkSpamResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/tickets/{ticketId}/actions/erase", (Func<string, HttpContext, TicketService, ErasureService, Task<IResult>>)EraseAsync)
            .RequirePermission("Helpdesk.Erase")
            .EolentOperation(Module, "helpdeskTicketsErase", Tenancy.TenantScoped, "Ticket", "Erase the personal data of a ticket on a data-protection request: the subject becomes a placeholder, the files of its messages (texts and attachments) and the addresses of their participants are removed, satisfaction comments and time-entry notes are cleared. The number, status, times, team, priority and history stay; a ticket that is not closed is closed first. It cannot be undone. Erasing an erased ticket changes nothing.")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<TicketResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/tickets/{ticketId}/actions/merge", (Func<string, HttpContext, TicketService, MergeService, Task<IResult>>)MergeAsync)
            .RequirePermission("Helpdesk.Tickets.Merge")
            .EolentOperation(Module, "helpdeskTicketsMerge", Tenancy.TenantScoped, "Ticket", "Merge the ticket into another ticket of the same requester (targetId): its messages and links move to the surviving ticket, it becomes closed with a link mergedInto, and a later message to it is added to the survivor. The answer is the surviving ticket. Tickets of different requesters are refused with 422, a closed ticket (either one) with 409. A merge cannot be undone.")
            .Accepts<MergeTicket>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .EmitsETag()
            .Produces<TicketResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/tickets/{ticketId}/actions/set-status", (Func<string, HttpContext, TicketService, Task<IResult>>)SetStatusAsync)
            .RequirePermission("Helpdesk.Tickets.Update")
            .EolentOperation(Module, "helpdeskTicketsSetStatus", Tenancy.TenantScoped, "Ticket", "Move a ticket between open, waitingForRequester, waitingForThirdParty and solved; new and closed are never set by hand, and a closed ticket is refused with 409.")
            .Accepts<SetTicketStatusBody>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<TicketResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/tickets/{ticketId}/history", (Func<string, HttpContext, TicketService, Task<IResult>>)HistoryAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskTicketsHistory", Tenancy.TenantScoped, "Ticket", "The changes of a ticket (status, priority, assignee, category, company), oldest first.")
            .Produces<TicketHistoryResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/portal/tickets", (Func<HttpContext, PortalService, Task<IResult>>)PortalListAsync)
            .RequirePermission("Helpdesk.Requester")
            .EolentOperation(Module, "helpdeskPortalTicketsList", Tenancy.TenantScoped, "Ticket", "The caller's own tickets, newest first (limit up to 100, default 50): the requester's view, without assignee, team, priority or times.")
            .Produces<PortalTicketListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/portal/tickets", (Func<HttpContext, PortalService, Task<IResult>>)PortalOpenAsync)
            .RequirePermission("Helpdesk.Requester")
            .EolentOperation(Module, "helpdeskPortalTicketsOpen", Tenancy.TenantScoped, "Ticket", "Open a ticket for the caller on the channel portal, with a subject and the first message.")
            .Idempotent()
            .Accepts<OpenPortalTicket>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<PortalTicketResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/helpdesk/portal/tickets/{ticketId}", (Func<string, HttpContext, PortalService, Task<IResult>>)PortalGetAsync)
            .RequirePermission("Helpdesk.Requester")
            .EolentOperation(Module, "helpdeskPortalTicketsGet", Tenancy.TenantScoped, "Ticket", "One of the caller's own tickets; a ticket of someone else is 404.")
            .EmitsETag()
            .Produces<PortalTicketResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/portal/tickets/{ticketId}/messages", (Func<string, HttpContext, PortalService, MessageService, ListCursorCodec, Task<IResult>>)PortalMessagesAsync)
            .RequirePermission("Helpdesk.Requester")
            .EolentOperation(Module, "helpdeskPortalTicketsMessages", Tenancy.TenantScoped, "TicketMessage", "The public conversation of one of the caller's own tickets, oldest first, a page at a time. Internal notes and messages from strangers are never shown.")
            .EolentList(MessageSpec)
            .Produces<PortalMessageListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/portal/tickets/{ticketId}/messages", (Func<string, HttpContext, PortalService, Task<IResult>>)PortalAnswerAsync)
            .RequirePermission("Helpdesk.Requester")
            .EolentOperation(Module, "helpdeskPortalTicketsAnswer", Tenancy.TenantScoped, "TicketMessage", "The requester answers their own ticket. A ticket that waits or is solved moves back to open. A closed ticket is refused with 409.")
            .Idempotent()
            .Accepts<PortalAnswer>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces<PortalMessageResponse>(StatusCodes.Status201Created);
        endpoints.MapPost("/api/v1/helpdesk/portal/tickets/{ticketId}/actions/solve", (Func<string, HttpContext, PortalService, Task<IResult>>)PortalSolveAsync)
            .RequirePermission("Helpdesk.Requester")
            .EolentOperation(Module, "helpdeskPortalTicketsSolve", Tenancy.TenantScoped, "Ticket", "The requester marks their own ticket solved. A closed ticket is refused with 409.")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<PortalTicketResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/tickets/{ticketId}/messages", (Func<string, HttpContext, TicketService, MessageService, ListCursorCodec, Task<IResult>>)ListMessagesAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskTicketsMessages", Tenancy.TenantScoped, "TicketMessage", "The conversation of a ticket, oldest first, a page at a time (limit and cursor), with the public messages and the internal notes and the text of each.")
            .EolentList(MessageSpec)
            .Produces<MessageListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/tickets/{ticketId}/messages", (Func<string, HttpContext, TicketService, MessageService, Task<IResult>>)ReplyAsync)
            .RequirePermission("Helpdesk.Tickets.Reply")
            .EolentOperation(Module, "helpdeskTicketsReply", Tenancy.TenantScoped, "TicketMessage", "Answer the requester with a public message. Unless the answer names a status, a new or open ticket moves to waitingForRequester. A closed ticket is refused with 409, and so is an answer whose seenUntil (the ticket's lastMessageAt when the composer opened) is older than the last message: read it first (Helpdesk.Messages.Collision).")
            .Idempotent()
            .Accepts<AddMessage>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces<MessageResponse>(StatusCodes.Status201Created);
        endpoints.MapPost("/api/v1/helpdesk/tickets/{ticketId}/notes", (Func<string, HttpContext, TicketService, MessageService, Task<IResult>>)NoteAsync)
            .RequirePermission("Helpdesk.Tickets.Update")
            .EolentOperation(Module, "helpdeskTicketsNote", Tenancy.TenantScoped, "TicketMessage", "Add an internal note: never shown to the requester, never sent, never on the CRM timeline, and it does not change the status. A closed ticket is refused with 409.")
            .Idempotent()
            .Accepts<AddNote>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces<MessageResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/helpdesk/options/{kind}", (Func<string, HttpContext, OptionService, Task<IResult>>)ListOptionsAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "helpdeskOptionsList", Tenancy.TenantScoped, "Option", "The values of one list (category, closeReason, statusName): the active ones, or every one with includeInactive=true.")
            .WithQueryParameter("includeInactive", "boolean", "Also return the deactivated values (true); by default only the active ones.")
            .Produces<OptionListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/options/{kind}", (Func<string, HttpContext, OptionService, Task<IResult>>)CreateOptionAsync)
            .RequirePermission("Helpdesk.Options.Manage")
            .EolentOperation(Module, "helpdeskOptionsCreate", Tenancy.TenantScoped, "Option", "Add a value to a list; the code is unique within the list. The statusName list is fixed and refuses it.")
            .Idempotent()
            .Accepts<CreateOption>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<OptionResponse>(StatusCodes.Status201Created);
        endpoints.MapPatch("/api/v1/helpdesk/option-values/{optionId}", (Func<string, HttpContext, OptionService, Task<IResult>>)UpdateOptionAsync)
            .RequirePermission("Helpdesk.Options.Manage")
            .EolentOperation(Module, "helpdeskOptionsUpdate", Tenancy.TenantScoped, "Option", "Change the names, the position or the active flag of a value; a value in use is deactivated, never removed. A status keeps its place and stays on: only its names change.")
            .Accepts<UpdateOptionBody>("application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<OptionResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/support-addresses", (Func<HttpContext, ChannelService, Task<IResult>>)ListSupportAddressesAsync)
            .RequirePermission("Helpdesk.Teams.Manage")
            .EolentOperation(Module, "helpdeskSupportAddressesList", Tenancy.TenantScoped, "SupportAddress", "The addresses at which the helpdesk receives mail.")
            .Produces<SupportAddressListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/support-addresses", (Func<HttpContext, ChannelService, Task<IResult>>)AddSupportAddressAsync)
            .RequirePermission("Helpdesk.Teams.Manage")
            .EolentOperation(Module, "helpdeskSupportAddressesCreate", Tenancy.TenantScoped, "SupportAddress", "Add an address at which the helpdesk receives mail; mail to it opens tickets. An address already there is refused with 409.")
            .Idempotent()
            .Accepts<AddSupportAddress>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces<SupportAddressResponse>(StatusCodes.Status201Created);
        endpoints.MapDelete("/api/v1/helpdesk/support-addresses/{addressId}", (Func<string, HttpContext, ChannelService, Task<IResult>>)RemoveSupportAddressAsync)
            .RequirePermission("Helpdesk.Teams.Manage")
            .EolentOperation(Module, "helpdeskSupportAddressesDelete", Tenancy.TenantScoped, "SupportAddress", "Remove a support address; mail to it opens no more tickets, and answers to tickets that carry a token still arrive.")
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapGet("/api/v1/helpdesk/tickets/{ticketId}/time-entries", (Func<string, HttpContext, TicketService, TimeService, Task<IResult>>)ListTicketTimeAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskTicketsTimeList", Tenancy.TenantScoped, "TimeEntry", "The time logged on a ticket, newest day first, at most 500; every reader of tickets sees it, notes included; narrow it with the query parameters user (a user id), from and to (days, yyyy-MM-dd, inclusive).")
            .Produces<TimeEntryListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/tickets/{ticketId}/time-entries", (Func<string, HttpContext, TicketService, TimeService, Task<IResult>>)LogTimeAsync)
            .RequirePermission("Helpdesk.Tickets.Update")
            .EolentOperation(Module, "helpdeskTicketsTimeCreate", Tenancy.TenantScoped, "TimeEntry", "Log time on a ticket for the caller: minutes (1 to 1440), the day (yyyy-MM-dd), an optional note of up to 500 characters and a billable flag. Only users log time (422); a closed ticket is refused with 409.")
            .Idempotent()
            .Accepts<LogTime>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .EmitsETag()
            .Produces<TimeEntryResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/helpdesk/tickets/{ticketId}/rating", (Func<string, HttpContext, TicketService, SatisfactionService, Task<IResult>>)GetRatingAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskTicketsRatingGet", Tenancy.TenantScoped, "SatisfactionRating", "The request to rate a ticket and the rating: the score and comment are null until the requester rates; 404 when the ticket was never asked (ratings off, or never solved).")
            .Produces<RatingResponse>(StatusCodes.Status200OK);
        endpoints.MapPut("/api/v1/helpdesk/tickets/{ticketId}/rating", (Func<string, HttpContext, TicketService, SatisfactionService, Task<IResult>>)RateAsync)
            .RequirePermission("Helpdesk.Requester")
            .EolentOperation(Module, "helpdeskTicketsRatingPut", Tenancy.TenantScoped, "SatisfactionRating", "The requester of a ticket rates it: score good or bad and an optional comment of up to 2000 characters; sending it again changes the rating until the ticket is closed. Only the requester of the ticket (a user): any other caller gets 404; a ticket that was never asked, 409; a closed ticket, 409.")
            .Accepts<RateTicket>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces<RatingResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/time-entries", (Func<HttpContext, TimeService, Task<IResult>>)ListTimeAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskTimeList", Tenancy.TenantScoped, "TimeEntry", "The time logged in the tenant, newest day first, at most 500; every reader of tickets sees it, notes included; narrow it with the query parameters ticket, user (ids), from and to (days, yyyy-MM-dd, inclusive).")
            .Produces<TimeEntryListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/time-entries/{entryId}", (Func<string, HttpContext, TimeService, Task<IResult>>)GetTimeAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskTimeGet", Tenancy.TenantScoped, "TimeEntry", "One time entry.")
            .EmitsETag()
            .Produces<TimeEntryResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/helpdesk/time-entries/{entryId}", (Func<string, HttpContext, TimeService, Task<IResult>>)UpdateTimeAsync)
            .RequirePermission("Helpdesk.Tickets.Update")
            .EolentOperation(Module, "helpdeskTimeUpdate", Tenancy.TenantScoped, "TimeEntry", "Change an entry; its author or a holder of Helpdesk.Time.Manage may (403 otherwise); an empty note clears the note; the ticket must be open (409).")
            .Accepts<UpdateTime>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<TimeEntryResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/helpdesk/time-entries/{entryId}", (Func<string, HttpContext, TimeService, Task<IResult>>)DeleteTimeAsync)
            .RequirePermission("Helpdesk.Tickets.Update")
            .EolentOperation(Module, "helpdeskTimeDelete", Tenancy.TenantScoped, "TimeEntry", "Delete an entry; its author or a holder of Helpdesk.Time.Manage may (403 otherwise); the ticket must be open (409).")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapGet("/api/v1/helpdesk/tickets/{ticketId}/links", (Func<string, HttpContext, TicketService, LinkService, Task<IResult>>)ListLinksAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskTicketsLinks", Tenancy.TenantScoped, "TicketLink", "The links that start at a ticket (direction out) and those of other tickets that point at it (direction in): related and duplicateOf links between tickets and links to records of other modules.")
            .Produces<LinkListResponse>(StatusCodes.Status200OK);

        endpoints.MapGet("/api/v1/helpdesk/tickets/{ticketId}/tags", (Func<string, HttpContext, TicketService, TagService, Task<IResult>>)ListTagsAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskTicketsTags", Tenancy.TenantScoped, "TicketTag", "The tags of a ticket, oldest first.")
            .Produces<TagListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/tickets/{ticketId}/tags", (Func<string, HttpContext, TicketService, TagService, Task<IResult>>)AddTagAsync)
            .RequirePermission("Helpdesk.Tickets.Update")
            .EolentOperation(Module, "helpdeskTicketsTagsAdd", Tenancy.TenantScoped, "TicketTag", "Tag a ticket with a label of 1 to 50 characters (two labels that differ only in case are one tag; a tag the ticket has is left as it is). Up to twenty tags on a ticket (422 beyond that); a closed ticket is refused with 409. The answer is the tags.")
            .Accepts<AddTag>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .Produces<TagListResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/helpdesk/tickets/{ticketId}/tags/{label}", (Func<string, string, HttpContext, TicketService, TagService, Task<IResult>>)RemoveTagAsync)
            .RequirePermission("Helpdesk.Tickets.Update")
            .EolentOperation(Module, "helpdeskTicketsTagsRemove", Tenancy.TenantScoped, "TicketTag", "Remove a tag (the label, URL-encoded, without regard to case); a tag the ticket does not have is 404, a closed ticket 409.")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status204NoContent);

        endpoints.MapGet("/api/v1/helpdesk/article-categories", (Func<HttpContext, ArticleService, Task<IResult>>)ListArticleCategoriesAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "helpdeskArticleCategoriesList", Tenancy.TenantScoped, "ArticleCategory", "The knowledge base categories the caller may see, by place: a manager sees all, a reader those whose visibility they may read (public for everyone, signedIn for requesters and support users, internal for readers of tickets).")
            .Produces<ArticleCategoryListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/article-categories", (Func<HttpContext, ArticleService, Task<IResult>>)CreateArticleCategoryAsync)
            .RequirePermission("Helpdesk.Articles.Manage")
            .EolentOperation(Module, "helpdeskArticleCategoriesCreate", Tenancy.TenantScoped, "ArticleCategory", "Make a category: its names per language (one to ten), a place and the most open visibility its articles may have (public by default).")
            .Idempotent()
            .Accepts<CreateArticleCategory>("application/json")
            .EmitsETag()
            .Produces<ArticleCategoryResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/helpdesk/article-categories/{categoryId}", (Func<string, HttpContext, ArticleService, Task<IResult>>)GetArticleCategoryAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "helpdeskArticleCategoriesGet", Tenancy.TenantScoped, "ArticleCategory", "One category; 404 for one the caller may not see.")
            .EmitsETag()
            .Produces<ArticleCategoryResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/helpdesk/article-categories/{categoryId}", (Func<string, HttpContext, ArticleService, Task<IResult>>)UpdateArticleCategoryAsync)
            .RequirePermission("Helpdesk.Articles.Manage")
            .EolentOperation(Module, "helpdeskArticleCategoriesUpdate", Tenancy.TenantScoped, "ArticleCategory", "Change the names, the place or the visibility of a category; the visibility cannot become less open than an article of the category already is (422).")
            .Accepts<UpdateArticleCategory>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .EmitsETag()
            .Produces<ArticleCategoryResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/articles", (Func<HttpContext, ArticleService, Task<IResult>>)ListArticlesAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "helpdeskArticlesList", Tenancy.TenantScoped, "Article", "The articles the caller may read, at most 100, without their text. A reader sees published articles whose visibility they may read (public for everyone, signedIn for requesters and support users, internal for readers of tickets); a manager sees all, drafts included. q searches the published title and the start of the text (every word must match); language puts that language first; category and state (a manager) narrow the list.")
            .Produces<ArticleListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/articles", (Func<HttpContext, ArticleService, Task<IResult>>)CreateArticleAsync)
            .RequirePermission("Helpdesk.Articles.Manage")
            .EolentOperation(Module, "helpdeskArticlesCreate", Tenancy.TenantScoped, "Article", "Write a draft article: a category, a title, an optional text (plain text or Markdown, up to 100 000 characters; never HTML), a language (en by default), a visibility (the category's by default; never more open than the category, 422) and a slug (made from the title when absent; taken in the language: 409).")
            .Idempotent()
            .Accepts<CreateArticle>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .EmitsETag()
            .Produces<ArticleResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/helpdesk/articles/suggestions", (Func<HttpContext, ArticleService, Task<IResult>>)SuggestArticlesAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "helpdeskArticlesSuggest", Tenancy.TenantScoped, "Article", "Up to five articles the caller may read that fit a text, the best fit first, without their text (PRD KB3): subject and text hold what a requester writes when opening a ticket, language puts that language first. Nothing is stored.")
            .Produces<ArticleListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/tickets/{ticketId}/article-suggestions", (Func<string, HttpContext, TicketService, MessageService, ArticleService, Task<IResult>>)SuggestForTicketAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskTicketsArticleSuggestions", Tenancy.TenantScoped, "Article", "Up to five articles the caller may read that fit the subject and the first public message of a ticket, the best fit first, without their text (PRD KB3). language puts that language first. Nothing is stored.")
            .Produces<ArticleListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/articles/{articleId}", (Func<string, HttpContext, ArticleService, Task<IResult>>)GetArticleAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "helpdeskArticlesGet", Tenancy.TenantScoped, "Article", "One article with its text; 404 for one the caller may not read. A reader sees the published version; a manager the working copy, or the published version with view=published.")
            .EmitsETag()
            .Produces<ArticleResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/articles/by-slug/{language}/{slug}", (Func<string, string, HttpContext, ArticleService, Task<IResult>>)GetArticleBySlugAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "helpdeskArticlesGetBySlug", Tenancy.TenantScoped, "Article", "One article by its language and slug, as helpdeskArticlesGet shows it.")
            .EmitsETag()
            .Produces<ArticleResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/helpdesk/articles/{articleId}", (Func<string, HttpContext, ArticleService, Task<IResult>>)UpdateArticleAsync)
            .RequirePermission("Helpdesk.Articles.Manage")
            .EolentOperation(Module, "helpdeskArticlesUpdate", Tenancy.TenantScoped, "Article", "Change the working copy: category, title, text, language, visibility or slug. A published article keeps showing its published version until it is published again.")
            .Accepts<UpdateArticle>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .EmitsETag()
            .Produces<ArticleResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/articles/{articleId}/actions/publish", (Func<string, HttpContext, ArticleService, Task<IResult>>)PublishArticleAsync)
            .RequirePermission("Helpdesk.Articles.Manage")
            .EolentOperation(Module, "helpdeskArticlesPublish", Tenancy.TenantScoped, "Article", "Publish the working copy as a new version, kept with who published it and when; an article without a text is refused (422), and one whose working copy has not changed since its last version gets no new version.")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .EmitsETag()
            .Produces<ArticleResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/articles/{articleId}/actions/unpublish", (Func<string, HttpContext, ArticleService, Task<IResult>>)UnpublishArticleAsync)
            .RequirePermission("Helpdesk.Articles.Manage")
            .EolentOperation(Module, "helpdeskArticlesUnpublish", Tenancy.TenantScoped, "Article", "Take an article back to a draft; its versions stay.")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<ArticleResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/articles/{articleId}/actions/opened", (Func<string, HttpContext, ArticleService, Task<IResult>>)ArticleOpenedAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "helpdeskArticlesOpened", Tenancy.TenantScoped, "Article", "Count that the caller opened a published article (PRD KB4); 404 for a draft or an article the caller may not read. It changes no other property, so it needs no If-Match and never conflicts with an editor.")
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapPost("/api/v1/helpdesk/articles/{articleId}/actions/rate", (Func<string, HttpContext, ArticleService, Task<IResult>>)RateArticleAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "helpdeskArticlesRate", Tenancy.TenantScoped, "Article", "Count the caller's answer to \"was this helpful?\" (helpful: true or false) on a published article (PRD KB4); 404 for a draft or an article the caller may not read. An answer is a signal, not a vote: a caller who answers twice counts twice.")
            .Accepts<RateArticle>("application/json")
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapGet("/api/v1/helpdesk/articles/{articleId}/versions", (Func<string, HttpContext, ArticleService, Task<IResult>>)ListArticleVersionsAsync)
            .RequirePermission("Helpdesk.Articles.Manage")
            .EolentOperation(Module, "helpdeskArticlesVersions", Tenancy.TenantScoped, "Article", "The published versions of an article, newest first, with who published each and when.")
            .Produces<ArticleVersionListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/articles/{articleId}/versions/{versionId}", (Func<string, string, HttpContext, ArticleService, Task<IResult>>)GetArticleVersionAsync)
            .RequirePermission("Helpdesk.Articles.Manage")
            .EolentOperation(Module, "helpdeskArticlesVersionGet", Tenancy.TenantScoped, "Article", "One published version with its text.")
            .Produces<ArticleVersionResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/tickets/{ticketId}/links", (Func<string, HttpContext, TicketService, LinkService, Task<IResult>>)AddLinkAsync)
            .RequirePermission("Helpdesk.Tickets.Update")
            .EolentOperation(Module, "helpdeskTicketsLinksCreate", Tenancy.TenantScoped, "TicketLink", "Link a ticket to another ticket (related or duplicateOf, with ticketId) or to a record of another module (record, with module, entityType and entityId as text). Up to twenty links start at a ticket (422 beyond that); a link that exists is refused with 409; a closed ticket is refused with 409.")
            .Idempotent()
            .Accepts<AddLink>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .Produces<LinkResponse>(StatusCodes.Status201Created);
        endpoints.MapDelete("/api/v1/helpdesk/tickets/{ticketId}/links/{linkId}", (Func<string, string, HttpContext, TicketService, LinkService, Task<IResult>>)RemoveLinkAsync)
            .RequirePermission("Helpdesk.Tickets.Update")
            .EolentOperation(Module, "helpdeskTicketsLinksDelete", Tenancy.TenantScoped, "TicketLink", "Remove a link that starts at the ticket (direction out); a link that points at the ticket (direction in) is removed from the ticket it starts at, here it is 404. A closed ticket is refused with 409.")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapGet("/api/v1/helpdesk/triggers", (Func<HttpContext, TriggerService, Task<IResult>>)ListTriggersAsync)
            .RequirePermission("Helpdesk.Rules.Manage")
            .EolentOperation(Module, "helpdeskTriggersList", Tenancy.TenantScoped, "Trigger", "The triggers in the order they run, with their conditions and actions.")
            .Produces<TriggerListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/triggers", (Func<HttpContext, TriggerService, Task<IResult>>)CreateTriggerAsync)
            .RequirePermission("Helpdesk.Rules.Manage")
            .EolentOperation(Module, "helpdeskTriggersCreate", Tenancy.TenantScoped, "Trigger", "Make a trigger: a name (unique without regard to case, 409 when taken), an event (created, changed, requesterMessage, supportMessage or time), a condition (every property present must hold: status, priority, category, channel, teamId and tag are lists that hold when the ticket has any of the values; assigned is true or false; subjectContains is text; a rule of the time event has a time part and no other does: {kind: beforeDue, due: firstResponse or resolution, hours: 1 to 10000 business hours}, {kind: waiting, days: 1 to 365} or {kind: solved, days: 1 to 365}, and it fires once per ticket) and one to ten actions (setStatus, setPriority, setCategory, setTeam, setAssignee, setDue, addTag, removeTag, addNote, sendSavedReply, notify). Teams, users and saved replies must exist; a misspelled property is refused. The trigger is checked here, not when it runs.")
            .Idempotent()
            .Accepts<CreateTrigger>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<TriggerResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/helpdesk/triggers/{triggerId}", (Func<string, HttpContext, TriggerService, Task<IResult>>)GetTriggerAsync)
            .RequirePermission("Helpdesk.Rules.Manage")
            .EolentOperation(Module, "helpdeskTriggersGet", Tenancy.TenantScoped, "Trigger", "One trigger.")
            .EmitsETag()
            .Produces<TriggerResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/helpdesk/triggers/{triggerId}", (Func<string, HttpContext, TriggerService, Task<IResult>>)UpdateTriggerAsync)
            .RequirePermission("Helpdesk.Rules.Manage")
            .EolentOperation(Module, "helpdeskTriggersUpdate", Tenancy.TenantScoped, "Trigger", "Change a trigger: its name, event, place, condition or actions (a condition or actions replace the old ones), or switch it on or off with enabled. Switching it on clears the reason it was switched off. Every change is audited; switching is audited as such.")
            .Accepts<UpdateTrigger>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<TriggerResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/reports/backlog", (Func<HttpContext, ReportService, Task<IResult>>)ReportBacklogAsync)
            .RequirePermission("Helpdesk.Reports.Read")
            .EolentOperation(Module, "helpdeskReportsBacklog", Tenancy.TenantScoped, "Ticket", "Open tickets per status, team and age band at the end of each day of the range (at most 92 days) and now (PRD Q3), rebuilt from the history of status and team changes. The filters apply to the ticket's values now. Query: from and to (yyyy-MM-dd), optional team, assignee, category, channel, company.")
            .Produces<BacklogReport>(StatusCodes.Status200OK)
            .WithReportQuery();
        endpoints.MapGet("/api/v1/helpdesk/reports/volume", (Func<HttpContext, ReportService, Task<IResult>>)ReportVolumeAsync)
            .RequirePermission("Helpdesk.Reports.Read")
            .EolentOperation(Module, "helpdeskReportsVolume", Tenancy.TenantScoped, "Ticket", "Tickets created and solved per day (UTC) and channel (PRD Q2). Query: from and to (yyyy-MM-dd, at most 366 days), optional team, assignee, category, channel, company. Spam, merged-away and erased tickets are not counted. A report that reached its row limit says truncated.")
            .Produces<VolumeReport>(StatusCodes.Status200OK)
            .WithReportQuery();
        endpoints.MapGet("/api/v1/helpdesk/reports/times", (Func<HttpContext, ReportService, Task<IResult>>)ReportTimesAsync)
            .RequirePermission("Helpdesk.Reports.Read")
            .EolentOperation(Module, "helpdeskReportsTimes", Tenancy.TenantScoped, "Ticket", "First response and resolution time, median and 90th percentile, in seconds, calendar and business hours (PRD Q4). Query: from and to (yyyy-MM-dd, at most 366 days), optional team, assignee, category, channel, company. Spam, merged-away and erased tickets are not counted. A report that reached its row limit says truncated.")
            .Produces<TimesReport>(StatusCodes.Status200OK)
            .WithReportQuery();
        endpoints.MapGet("/api/v1/helpdesk/reports/due", (Func<HttpContext, ReportService, Task<IResult>>)ReportDueAsync)
            .RequirePermission("Helpdesk.Reports.Read")
            .EolentOperation(Module, "helpdeskReportsDue", Tenancy.TenantScoped, "Ticket", "Due times in the range that were met, missed or are still waiting, and the tickets overdue now (PRD Q5). Query: from and to (yyyy-MM-dd, at most 366 days), optional team, assignee, category, channel, company. Spam, merged-away and erased tickets are not counted. A report that reached its row limit says truncated.")
            .Produces<DueReport>(StatusCodes.Status200OK)
            .WithReportQuery();
        endpoints.MapGet("/api/v1/helpdesk/reports/satisfaction", (Func<HttpContext, ReportService, Task<IResult>>)ReportSatisfactionAsync)
            .RequirePermission("Helpdesk.Reports.Read")
            .EolentOperation(Module, "helpdeskReportsSatisfaction", Tenancy.TenantScoped, "Ticket", "Good and bad ratings given in the range, the good share and the comments (PRD Q6). Query: from and to (yyyy-MM-dd, at most 366 days), optional team, assignee, category, channel, company. Spam, merged-away and erased tickets are not counted. A report that reached its row limit says truncated.")
            .Produces<SatisfactionReport>(StatusCodes.Status200OK)
            .WithReportQuery();
        endpoints.MapGet("/api/v1/helpdesk/reports/time", (Func<HttpContext, ReportService, Task<IResult>>)ReportTimeAsync)
            .RequirePermission("Helpdesk.Reports.Read")
            .EolentOperation(Module, "helpdeskReportsTime", Tenancy.TenantScoped, "Ticket", "Logged minutes per person, team and company, and the billable minutes (PRD Q7). Query: from and to (yyyy-MM-dd, at most 366 days), optional team, assignee, category, channel, company. Spam, merged-away and erased tickets are not counted. A report that reached its row limit says truncated.")
            .Produces<TimeReport>(StatusCodes.Status200OK)
            .WithReportQuery();
        endpoints.MapGet("/api/v1/helpdesk/views", (Func<HttpContext, ViewService, Task<IResult>>)ListViewsAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskViewsList", Tenancy.TenantScoped, "TicketView", "The views: the five built-in ones (mine, my-teams-unassigned, all-open, overdue, waiting; the id is the code) and the ones the tenant defined, by name. active=true leaves out the inactive defined views.")
            .Produces<ViewListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/views", (Func<HttpContext, ViewService, Task<IResult>>)CreateViewAsync)
            .RequirePermission("Helpdesk.Views.Manage")
            .EolentOperation(Module, "helpdeskViewsCreate", Tenancy.TenantScoped, "TicketView", "Define a view: a name (unique without regard to case; 409 when taken) and a filter, every property of which must hold: status, priority, category and teamId (lists: any of), myTeams (true: a team the caller belongs to), assignee (me, none or a user id), tag, overdue (true) and dueBefore (a time: not solved or closed with an unmet due time before it). A misspelled property is refused.")
            .Idempotent()
            .Accepts<CreateView>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<ViewResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/helpdesk/views/{viewId}", (Func<string, HttpContext, ViewService, Task<IResult>>)GetViewAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskViewsGet", Tenancy.TenantScoped, "TicketView", "One view, by built-in code or id.")
            .EmitsETag()
            .Produces<ViewResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/helpdesk/views/{viewId}", (Func<string, HttpContext, ViewService, Task<IResult>>)UpdateViewAsync)
            .RequirePermission("Helpdesk.Views.Manage")
            .EolentOperation(Module, "helpdeskViewsUpdate", Tenancy.TenantScoped, "TicketView", "Change the name, the filter (it replaces the old one) or the active flag of a defined view. A view is deactivated, never deleted; the built-in views cannot be changed (404).")
            .Accepts<UpdateView>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<ViewResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/views/{viewId}/tickets", (Func<string, HttpContext, ViewService, TicketService, ListCursorCodec, TimeProvider, Task<IResult>>)ListViewTicketsAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskViewsTickets", Tenancy.TenantScoped, "Ticket", "The tickets of a view for the caller, newest first, paged like the ticket list (limit, cursor, include total). The filter of the view is the only filter; spam never shows; a deactivated view is 404 here.")
            .Produces<TicketListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/saved-replies", (Func<HttpContext, SavedReplyService, Task<IResult>>)ListSavedRepliesAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskSavedRepliesList", Tenancy.TenantScoped, "SavedReply", "The saved replies, those for everyone first, then by team and name. active=true leaves out the inactive ones; team shows those for everyone and those of one team.")
            .Produces<SavedReplyListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/saved-replies", (Func<HttpContext, SavedReplyService, Task<IResult>>)CreateSavedReplyAsync)
            .RequirePermission("Helpdesk.Replies.Manage")
            .EolentOperation(Module, "helpdeskSavedRepliesCreate", Tenancy.TenantScoped, "SavedReply", "Make a saved reply: a name (unique within the team, or among the replies for everyone, without regard to case; a taken name is refused with 409), the CRM e-mail template that holds its subject and body (crmTemplateId), and optionally the team it belongs to (teamId, which cannot be changed later).")
            .Idempotent()
            .Accepts<CreateSavedReply>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<SavedReplyResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/helpdesk/saved-replies/{replyId}", (Func<string, HttpContext, SavedReplyService, Task<IResult>>)GetSavedReplyAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskSavedRepliesGet", Tenancy.TenantScoped, "SavedReply", "One saved reply.")
            .EmitsETag()
            .Produces<SavedReplyResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/helpdesk/saved-replies/{replyId}", (Func<string, HttpContext, SavedReplyService, Task<IResult>>)UpdateSavedReplyAsync)
            .RequirePermission("Helpdesk.Replies.Manage")
            .EolentOperation(Module, "helpdeskSavedRepliesUpdate", Tenancy.TenantScoped, "SavedReply", "Change the name, the template or the active flag of a saved reply. A reply is deactivated, never deleted.")
            .Accepts<UpdateSavedReply>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<SavedReplyResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/teams", (Func<HttpContext, TeamService, Task<IResult>>)ListTeamsAsync)
            .RequirePermission("Helpdesk.Teams")
            .EolentOperation(Module, "helpdeskTeamsList", Tenancy.TenantScoped, "Team", "The teams of the tenant with their members, by name.")
            .Produces<TeamListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/teams", (Func<HttpContext, TeamService, Task<IResult>>)CreateTeamAsync)
            .RequirePermission("Helpdesk.Teams.Manage")
            .EolentOperation(Module, "helpdeskTeamsCreate", Tenancy.TenantScoped, "Team", "Create a team: a name (unique, without regard to case; a taken name is refused with 409), an optional default priority for the tickets opened for it, and its business hours: a calendar (a kernel working-day calendar such as workingDays:CZ), an IANA timeZone and openingHours per weekday (mon to sun, a list of HH:mm-HH:mm).")
            .Idempotent()
            .Accepts<CreateTeam>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<TeamResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/helpdesk/teams/{teamId}", (Func<string, HttpContext, TeamService, Task<IResult>>)GetTeamAsync)
            .RequirePermission("Helpdesk.Teams")
            .EolentOperation(Module, "helpdeskTeamsGet", Tenancy.TenantScoped, "Team", "One team with its members.")
            .EmitsETag()
            .Produces<TeamResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/helpdesk/teams/{teamId}", (Func<string, HttpContext, TeamService, Task<IResult>>)UpdateTeamAsync)
            .RequirePermission("Helpdesk.Teams.Manage")
            .EolentOperation(Module, "helpdeskTeamsUpdate", Tenancy.TenantScoped, "Team", "Change the name, the default priority or the active flag of a team. A team in use is deactivated, never deleted; an inactive team stays on its tickets but cannot be given to more.")
            .Accepts<UpdateTeam>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<TeamResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/teams/{teamId}/members", (Func<string, HttpContext, TeamService, Task<IResult>>)AddTeamMemberAsync)
            .RequirePermission("Helpdesk.Teams.Manage")
            .EolentOperation(Module, "helpdeskTeamsAddMember", Tenancy.TenantScoped, "TeamMember", "Add an active user to a team. A user may be in several teams; one already in the team is refused with 409.")
            .Idempotent()
            .Accepts<AddTeamMemberBody>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces<TeamMemberResponse>(StatusCodes.Status201Created);
        endpoints.MapDelete("/api/v1/helpdesk/teams/{teamId}/members/{userId}", (Func<string, string, HttpContext, TeamService, Task<IResult>>)RemoveTeamMemberAsync)
            .RequirePermission("Helpdesk.Teams.Manage")
            .EolentOperation(Module, "helpdeskTeamsRemoveMember", Tenancy.TenantScoped, "TeamMember", "Remove a user from a team. Tickets that name the user as assignee keep them.")
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapPost("/api/v1/helpdesk/teams/{teamId}/members/{userId}/actions/set-away", (Func<string, string, HttpContext, TeamService, Task<IResult>>)SetAwayAsync)
            .RequirePermission("Helpdesk.Teams.Manage")
            .EolentOperation(Module, "helpdeskTeamsSetAway", Tenancy.TenantScoped, "TeamMember", "Mark a member as away or back; assignment skips members who are away.")
            .Accepts<SetAwayBody>("application/json")
            .Produces<TeamMemberResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/teams/{teamId}/actions/set-my-away", (Func<string, HttpContext, TeamService, Task<IResult>>)SetOwnAwayAsync)
            .RequirePermission("Helpdesk.Tickets.Update")
            .EolentOperation(Module, "helpdeskTeamsSetMyAway", Tenancy.TenantScoped, "TeamMember", "Mark yourself as away or back in a team you belong to; assignment skips members who are away. Another person's switch is set by a team manager.")
            .Accepts<SetAwayBody>("application/json")
            .Produces<TeamMemberResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/helpdesk/blocked-senders", (Func<HttpContext, ChannelService, Task<IResult>>)ListBlockedAsync)
            .RequirePermission("Helpdesk.Tickets.Read")
            .EolentOperation(Module, "helpdeskBlockedSendersList", Tenancy.TenantScoped, "BlockedSender", "The senders from whom no ticket is opened.")
            .Produces<BlockedSenderListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/helpdesk/blocked-senders", (Func<HttpContext, ChannelService, Task<IResult>>)BlockSenderAsync)
            .RequirePermission("Helpdesk.Tickets.Update")
            .EolentOperation(Module, "helpdeskBlockedSendersCreate", Tenancy.TenantScoped, "BlockedSender", "Block a sender: mail from the address is dropped and counted, never stored. An address already blocked is refused with 409.")
            .Idempotent()
            .Accepts<AddBlockedSender>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces<BlockedSenderResponse>(StatusCodes.Status201Created);
        endpoints.MapDelete("/api/v1/helpdesk/blocked-senders/{senderId}", (Func<string, HttpContext, ChannelService, Task<IResult>>)UnblockSenderAsync)
            .RequirePermission("Helpdesk.Tickets.Update")
            .EolentOperation(Module, "helpdeskBlockedSendersDelete", Tenancy.TenantScoped, "BlockedSender", "Lift the block of a sender.")
            .Produces(StatusCodes.Status204NoContent);
        MailboxEndpoints.Map(endpoints);
        return endpoints;
    }

    /// <summary>
    /// Maps <c>POST /hooks/helpdesk/mail/{registration}</c> (PRD CH1): the mail provider's inbound parse calls it, the message goes through <paramref name="adapter"/> to the neutral message and to the module's
    /// handler. The tenant comes from the registration segment, which the application resolves with an <c>IIncomingWebhookRegistrations</c>; the call is verified with the secret setting
    /// <c>Helpdesk.Mail.InboundSecret</c> (HTTP Basic with <paramref name="basicUser"/> when the provider cannot sign, over TLS). An application that does not receive mail does not call this.
    /// </summary>
    public static IEndpointConventionBuilder MapEolentHelpdeskInboundMail(this IEndpointRouteBuilder endpoints, IInboundMailAdapter adapter, string? basicUser = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return EolentInboundMail.MapEolentInboundMail(endpoints, "/hooks/helpdesk/mail/{registration}", "helpdesk-inbound-mail", adapter, o =>
        {
            o.TenantRouteParameter = "registration";
            o.SecretSetting = HelpdeskMailSettings.InboundSecret;
            o.ProcessingErrorCode = "Helpdesk.Mail.Processing";
            o.BasicUser = basicUser;
        });
    }

    private static SupportAddressResponse Show(SupportAddress a) => new(a.Id, a.Address, a.CreatedAt, a.TeamId);

    private static BlockedSenderResponse Show(BlockedSender b) => new(b.Id, b.AddressKey, b.AddedAt, b.AddedBy, b.DroppedCount);

    private static async Task<IResult> ListSupportAddressesAsync(HttpContext context, ChannelService service)
        => Results.Json(new SupportAddressListResponse([.. (await service.ListSupportAddressesAsync(context.RequestAborted).ConfigureAwait(false)).Select(Show)]));

    private static async Task<IResult> AddSupportAddressAsync(HttpContext context, ChannelService service)
    {
        var request = await context.Request.ReadFromJsonAsync<AddSupportAddress>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var row = await service.AddSupportAddressAsync(request, context.RequestAborted).ConfigureAwait(false);
        return Results.Created($"/api/v1/helpdesk/support-addresses/{row.Id}", Show(row));
    }

    private static async Task<IResult> RemoveSupportAddressAsync(string addressId, HttpContext context, ChannelService service)
    {
        await service.RemoveSupportAddressAsync(ParseId(addressId), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static LinkResponse Show(LinkView v) => new(v.Link.Id, v.Link.Kind, v.Direction, v.Direction == "out" ? v.Link.TargetTicketId : v.Link.TicketId, v.Link.Module, v.Link.EntityType, v.Link.EntityId, v.Link.CreatedAt, v.Link.CreatedBy);

    private static async Task<IResult> ListTagsAsync(string ticketId, HttpContext context, TicketService tickets, TagService tags)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new TagListResponse([.. (await tags.ListAsync(ticket.Id, context.RequestAborted).ConfigureAwait(false)).Select(static t => t.Label)]));
    }

    private static async Task<IResult> AddTagAsync(string ticketId, HttpContext context, TicketService tickets, TagService tags)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        await tags.AddAsync(ticket, await ReadBodyAsync<AddTag>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new TagListResponse([.. (await tags.ListAsync(ticket.Id, context.RequestAborted).ConfigureAwait(false)).Select(static t => t.Label)]));
    }

    private static async Task<IResult> RemoveTagAsync(string ticketId, string label, HttpContext context, TicketService tickets, TagService tags)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        await tags.RemoveAsync(ticket, label, context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> ListLinksAsync(string ticketId, HttpContext context, TicketService tickets, LinkService links)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new LinkListResponse([.. (await links.ListAsync(ticket.Id, context.RequestAborted).ConfigureAwait(false)).Select(Show)]));
    }

    private static async Task<IResult> AddLinkAsync(string ticketId, HttpContext context, TicketService tickets, LinkService links)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        var request = await context.Request.ReadFromJsonAsync<AddLink>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var link = await links.AddAsync(ticket, request, context.RequestAborted).ConfigureAwait(false);
        return Results.Created($"/api/v1/helpdesk/tickets/{ticket.Id}/links/{link.Id}", Show(new LinkView(link, "out")));
    }

    private static async Task<IResult> RemoveLinkAsync(string ticketId, string linkId, HttpContext context, TicketService tickets, LinkService links)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        await links.RemoveAsync(ticket, ParseId(linkId), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static readonly System.Text.Json.JsonSerializerOptions WebJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    private static TimeEntryResponse Show(TimeEntry e) => new(e.Id, e.TicketId, e.UserId, e.Minutes, e.WorkDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), e.Note, e.Billable, e.Version, e.CreatedAt);

    private static TimeEntryListResponse Show(IReadOnlyList<TimeEntry> entries) => new([.. entries.Select(static e => Show(e))]);

    private static TimeFilter ReadTimeFilter(HttpContext context, Guid? ticketId)
    {
        var query = context.Request.Query;
        Guid? Id(string name) => query.TryGetValue(name, out var v) && v.Count > 0 ? (Guid.TryParse(v[0], out var g) ? g : throw new EolentValidationException([ValidationItem.InvalidParameter(name)])) : null;
        DateOnly? Day(string name) => query.TryGetValue(name, out var v) && v.Count > 0 ? (DateOnly.TryParseExact(v[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : throw new EolentValidationException([ValidationItem.InvalidParameter(name)])) : null;
        return new TimeFilter(ticketId ?? Id("ticket"), Id("user"), Day("from"), Day("to"));
    }

    private static async Task<IResult> ListTicketTimeAsync(string ticketId, HttpContext context, TicketService tickets, TimeService service)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        return Results.Json(Show(await service.ListAsync(ReadTimeFilter(context, ticket.Id), context.RequestAborted).ConfigureAwait(false)));
    }

    private static RatingResponse Show(SatisfactionRating r) => new(r.TicketId, r.Score, r.Comment, r.RatedAt, r.RequestSentAt);

    private static async Task<IResult> GetRatingAsync(string ticketId, HttpContext context, TicketService tickets, SatisfactionService service)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        return Results.Ok(Show(await service.GetRequiredAsync(ticket.Id, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> RateAsync(string ticketId, HttpContext context, TicketService tickets, SatisfactionService service)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        var body = await context.Request.ReadFromJsonAsync<RateTicket>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        return Results.Ok(Show(await service.RateAsync(ticket, body, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> ListTimeAsync(HttpContext context, TimeService service)
        => Results.Json(Show(await service.ListAsync(ReadTimeFilter(context, null), context.RequestAborted).ConfigureAwait(false)));

    private static async Task<IResult> LogTimeAsync(string ticketId, HttpContext context, TicketService tickets, TimeService service)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        var body = await context.Request.ReadFromJsonAsync<LogTime>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var entry = await service.LogAsync(ticket, body, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(entry);
        return Results.Created($"/api/v1/helpdesk/time-entries/{entry.Id}", Show(entry));
    }

    private static async Task<IResult> GetTimeAsync(string entryId, HttpContext context, TimeService service)
    {
        var entry = await service.GetRequiredAsync(ParseId(entryId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(entry);
        return Results.Ok(Show(entry));
    }

    private static async Task<IResult> UpdateTimeAsync(string entryId, HttpContext context, TimeService service)
    {
        var entry = await service.GetRequiredAsync(ParseId(entryId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(entry);
        var body = await context.Request.ReadFromJsonAsync<UpdateTime>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        await service.UpdateAsync(entry, body, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(entry);
        return Results.Ok(Show(entry));
    }

    private static async Task<IResult> DeleteTimeAsync(string entryId, HttpContext context, TimeService service)
    {
        var entry = await service.GetRequiredAsync(ParseId(entryId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(entry);
        await service.DeleteAsync(entry, context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static ArticleCategoryResponse Show(ArticleCategory c) => new(c.Id, ArticleService.ShowNames(c.Names), c.SortOrder, c.Visibility, c.Version, c.CreatedAt);

    private static ArticleResponse Show(ArticleView v) => new(v.Article.Id, v.Article.CategoryId, v.Article.Slug, v.Article.Language, v.Article.Visibility, v.Article.State, v.Title, v.Body, v.Article.PublishedAt, v.Article.PublishedBy, v.HasDraftChanges, v.Article.Views, v.Article.HelpfulYes, v.Article.HelpfulNo, v.Article.Version, v.Article.CreatedAt);

    private static bool PublishedView(HttpContext context) => context.Request.Query.TryGetValue("view", out var v) && v.Count > 0 && v[0] == "published";

    private static string? QueryText(HttpContext context, string name) => context.Request.Query.TryGetValue(name, out var v) && v.Count > 0 ? v[0] : null;

    private static async Task<T> ReadBodyAsync<T>(HttpContext context)
        where T : class
        => await context.Request.ReadFromJsonAsync<T>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);

    private static async Task<IResult> ListArticleCategoriesAsync(HttpContext context, ArticleService service)
        => Results.Json(new ArticleCategoryListResponse([.. (await service.ListCategoriesAsync(context.RequestAborted).ConfigureAwait(false)).Select(static c => Show(c))]));

    private static async Task<IResult> CreateArticleCategoryAsync(HttpContext context, ArticleService service)
    {
        var category = await service.CreateCategoryAsync(await ReadBodyAsync<CreateArticleCategory>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(category);
        return Results.Created($"/api/v1/helpdesk/article-categories/{category.Id}", Show(category));
    }

    private static async Task<IResult> GetArticleCategoryAsync(string categoryId, HttpContext context, ArticleService service)
    {
        var category = await service.GetCategoryAsync(ParseId(categoryId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(category);
        return Results.Ok(Show(category));
    }

    private static async Task<IResult> UpdateArticleCategoryAsync(string categoryId, HttpContext context, ArticleService service)
    {
        var category = await service.GetCategoryAsync(ParseId(categoryId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(category);
        await service.UpdateCategoryAsync(category, await ReadBodyAsync<UpdateArticleCategory>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(category);
        return Results.Ok(Show(category));
    }

    private static async Task<IResult> ListArticlesAsync(HttpContext context, ArticleService service)
    {
        Guid? category = null;
        if (QueryText(context, "category") is { } text)
        {
            category = Guid.TryParse(text, out var id) ? id : throw new EolentValidationException([ValidationItem.InvalidParameter("category")]);
        }

        var query = new ArticleQuery(QueryText(context, "q"), QueryText(context, "language"), category, QueryText(context, "state"));
        return Results.Json(new ArticleListResponse([.. (await service.ListAsync(query, context.RequestAborted).ConfigureAwait(false)).Select(static v => Show(v))]));
    }

    private static async Task<IResult> SuggestArticlesAsync(HttpContext context, ArticleService service)
    {
        var views = await service.SuggestAsync(QueryText(context, "subject"), QueryText(context, "text"), QueryText(context, "language"), context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new ArticleListResponse([.. views.Select(static v => Show(v))]));
    }

    private static async Task<IResult> SuggestForTicketAsync(string ticketId, HttpContext context, TicketService tickets, MessageService messages, ArticleService service)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        var first = await messages.ReadAsync(ticket.Id, includeNotes: false, limit: 1, after: null, context.RequestAborted).ConfigureAwait(false);
        var views = await service.SuggestAsync(ticket.Subject, first.Items.Count > 0 ? first.Items[0].Body : null, QueryText(context, "language"), context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new ArticleListResponse([.. views.Select(static v => Show(v))]));
    }

    private static async Task<IResult> ArticleOpenedAsync(string articleId, HttpContext context, ArticleService service)
    {
        var article = await service.GetRequiredAsync(ParseId(articleId), context.RequestAborted).ConfigureAwait(false);
        await service.CountOpenedAsync(article, context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> RateArticleAsync(string articleId, HttpContext context, ArticleService service)
    {
        var request = await ReadBodyAsync<RateArticle>(context).ConfigureAwait(false);
        var article = await service.GetRequiredAsync(ParseId(articleId), context.RequestAborted).ConfigureAwait(false);
        await service.RateAsync(article, request.Helpful ?? throw new EolentValidationException([ValidationItem.Invalid("helpful")]), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> CreateArticleAsync(HttpContext context, ArticleService service)
    {
        var view = await service.CreateAsync(await ReadBodyAsync<CreateArticle>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(view.Article);
        return Results.Created($"/api/v1/helpdesk/articles/{view.Article.Id}", Show(view));
    }

    private static async Task<IResult> GetArticleAsync(string articleId, HttpContext context, ArticleService service)
    {
        var view = await service.GetAsync(ParseId(articleId), PublishedView(context), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(view.Article);
        return Results.Ok(Show(view));
    }

    private static async Task<IResult> GetArticleBySlugAsync(string language, string slug, HttpContext context, ArticleService service)
    {
        var view = await service.GetBySlugAsync(language.ToLowerInvariant(), slug, PublishedView(context), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(view.Article);
        return Results.Ok(Show(view));
    }

    private static async Task<IResult> UpdateArticleAsync(string articleId, HttpContext context, ArticleService service)
    {
        var article = await service.GetRequiredAsync(ParseId(articleId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(article);
        var view = await service.UpdateAsync(article, await ReadBodyAsync<UpdateArticle>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(article);
        return Results.Ok(Show(view));
    }

    private static async Task<IResult> PublishArticleAsync(string articleId, HttpContext context, ArticleService service)
    {
        var article = await service.GetRequiredAsync(ParseId(articleId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(article);
        await service.PublishAsync(article, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(article);
        return Results.Ok(Show(await service.GetAsync(article.Id, false, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> UnpublishArticleAsync(string articleId, HttpContext context, ArticleService service)
    {
        var article = await service.GetRequiredAsync(ParseId(articleId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(article);
        await service.UnpublishAsync(article, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(article);
        return Results.Ok(Show(await service.GetAsync(article.Id, false, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> ListArticleVersionsAsync(string articleId, HttpContext context, ArticleService service)
    {
        var article = await service.GetRequiredAsync(ParseId(articleId), context.RequestAborted).ConfigureAwait(false);
        var versions = await service.ListVersionsAsync(article, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new ArticleVersionListResponse([.. versions.Select(static v => new ArticleVersionResponse(v.Id, v.Title, null, v.PublishedAt, v.PublishedBy))]));
    }

    private static async Task<IResult> GetArticleVersionAsync(string articleId, string versionId, HttpContext context, ArticleService service)
    {
        var article = await service.GetRequiredAsync(ParseId(articleId), context.RequestAborted).ConfigureAwait(false);
        var (version, body) = await service.GetVersionAsync(article, ParseId(versionId), context.RequestAborted).ConfigureAwait(false);
        return Results.Ok(new ArticleVersionResponse(version.Id, version.Title, body, version.PublishedAt, version.PublishedBy));
    }

    private static TeamMemberResponse Show(TeamMember m) => new(m.UserId, m.Away, m.AddedAt);

    private static TeamResponse Show(TeamView v) => new(v.Team.Id, v.Team.Name, v.Team.DefaultPriority, v.Team.Calendar, v.Team.TimeZone, OpeningHours.Show(v.Team.OpeningHours), v.Team.Active, v.Team.Version, v.Team.CreatedAt, [.. v.Members.Select(Show)]);

    private static SavedReplyResponse Show(SavedReply r) => new(r.Id, r.Name, r.TeamId, r.CrmTemplateId, r.Active, r.Version, r.CreatedAt);

    private static TriggerResponse Show(TriggerView v) => new(v.Trigger.Id, v.Trigger.Name, v.Trigger.Event, v.Trigger.SortOrder, v.Trigger.Enabled, v.Trigger.DisabledReason, v.Condition, v.Actions, v.Trigger.Version, v.Trigger.CreatedAt);

    private static async Task<IResult> ListTriggersAsync(HttpContext context, TriggerService service)
        => Results.Json(new TriggerListResponse([.. (await service.ListAsync(context.RequestAborted).ConfigureAwait(false)).Select(static v => Show(v))]));

    private static async Task<IResult> CreateTriggerAsync(HttpContext context, TriggerService service)
    {
        var trigger = await service.CreateAsync(await ReadBodyAsync<CreateTrigger>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(trigger);
        return Results.Created($"/api/v1/helpdesk/triggers/{trigger.Id}", Show(TriggerService.Read(trigger)));
    }

    private static async Task<IResult> GetTriggerAsync(string triggerId, HttpContext context, TriggerService service)
    {
        var trigger = await service.GetRequiredAsync(ParseId(triggerId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(trigger);
        return Results.Ok(Show(TriggerService.Read(trigger)));
    }

    private static async Task<IResult> UpdateTriggerAsync(string triggerId, HttpContext context, TriggerService service)
    {
        var trigger = await service.GetRequiredAsync(ParseId(triggerId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(trigger);
        await service.UpdateAsync(trigger, await ReadBodyAsync<UpdateTrigger>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(trigger);
        return Results.Ok(Show(TriggerService.Read(trigger)));
    }

    private static ViewResponse Show(ViewInfo v) => new(v.Id, v.Name, v.BuiltIn, v.Filter, v.Row?.Active ?? true, v.Row?.Version);

    private static RouteHandlerBuilder WithReportQuery(this RouteHandlerBuilder builder)
        => builder
            .WithQueryParameter("from", "string", "First day of the range, yyyy-MM-dd (UTC).", required: true, format: "date")
            .WithQueryParameter("to", "string", "Last day of the range, yyyy-MM-dd (UTC), not before from.", required: true, format: "date")
            .WithQueryParameter("team", "string", "Only tickets of this team (id).", format: "uuid")
            .WithQueryParameter("assignee", "string", "Only tickets of this assignee (user id).", format: "uuid")
            .WithQueryParameter("category", "string", "Only tickets of this category code.")
            .WithQueryParameter("channel", "string", "Only tickets that came through this channel.")
            .WithQueryParameter("company", "string", "Only tickets of this company (id).", format: "uuid");

    private static ReportQuery ReportQueryOf(HttpContext context)
        => ReportService.Parse(QueryText(context, "from"), QueryText(context, "to"), QueryText(context, "team"), QueryText(context, "assignee"), QueryText(context, "category"), QueryText(context, "channel"), QueryText(context, "company"));

    private static async Task<IResult> ReportBacklogAsync(HttpContext context, ReportService service)
        => Results.Json(await service.BacklogAsync(ReportQueryOf(context), context.RequestAborted).ConfigureAwait(false));

    private static async Task<IResult> ReportVolumeAsync(HttpContext context, ReportService service)
        => Results.Json(await service.VolumeAsync(ReportQueryOf(context), context.RequestAborted).ConfigureAwait(false));

    private static async Task<IResult> ReportTimesAsync(HttpContext context, ReportService service)
        => Results.Json(await service.TimesAsync(ReportQueryOf(context), context.RequestAborted).ConfigureAwait(false));

    private static async Task<IResult> ReportDueAsync(HttpContext context, ReportService service)
        => Results.Json(await service.DueAsync(ReportQueryOf(context), context.RequestAborted).ConfigureAwait(false));

    private static async Task<IResult> ReportSatisfactionAsync(HttpContext context, ReportService service)
        => Results.Json(await service.SatisfactionAsync(ReportQueryOf(context), context.RequestAborted).ConfigureAwait(false));

    private static async Task<IResult> ReportTimeAsync(HttpContext context, ReportService service)
        => Results.Json(await service.TimeAsync(ReportQueryOf(context), context.RequestAborted).ConfigureAwait(false));

    private static async Task<IResult> ListViewsAsync(HttpContext context, ViewService service)
    {
        var activeOnly = context.Request.Query.TryGetValue("active", out var a) && a.Count > 0 && (a[0] is "true" or "false" ? a[0] == "true" : throw new EolentValidationException([ValidationItem.InvalidParameter("active")]));
        return Results.Json(new ViewListResponse([.. (await service.ListAsync(activeOnly, context.RequestAborted).ConfigureAwait(false)).Select(static v => Show(v))]));
    }

    private static async Task<IResult> CreateViewAsync(HttpContext context, ViewService service)
    {
        var view = await service.CreateAsync(await ReadBodyAsync<CreateView>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(view);
        return Results.Created($"/api/v1/helpdesk/views/{view.Id}", Show(await service.GetRequiredAsync(view.Id.ToString(), context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> GetViewAsync(string viewId, HttpContext context, ViewService service)
    {
        var view = await service.GetRequiredAsync(viewId, context.RequestAborted).ConfigureAwait(false);
        if (view.Row is not null)
        {
            context.Response.SetETag(view.Row);
        }

        return Results.Ok(Show(view));
    }

    private static async Task<IResult> UpdateViewAsync(string viewId, HttpContext context, ViewService service)
    {
        var row = await service.GetRowRequiredAsync(ParseId(viewId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(row);
        await service.UpdateAsync(row, await ReadBodyAsync<UpdateView>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(row);
        return Results.Ok(Show(await service.GetRequiredAsync(row.Id.ToString(), context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> ListViewTicketsAsync(string viewId, HttpContext context, ViewService views, TicketService service, ListCursorCodec codec, TimeProvider time)
    {
        var view = await views.GetRequiredAsync(viewId, context.RequestAborted).ConfigureAwait(false);
        if (view.Row is { Active: false })
        {
            // A deactivated view is gone for those who read through it; GET of the view itself still shows it, so that a manager can switch it on again.
            throw EolentException.NotFound();
        }

        var request = ListQueryParser.Parse(context.Request, TicketSpec);
        if (request.Sort.Count != 1 || request.Sort[0].Property != "createdAt" || !request.Sort[0].Descending || request.Equal.Count > 0)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        var filter = await views.ToTicketFilterAsync(view.Filter, time.GetUtcNow(), context.RequestAborted).ConfigureAwait(false);
        return await PageTicketsAsync(context, request, filter, service, codec).ConfigureAwait(false);
    }

    private static async Task<IResult> ListSavedRepliesAsync(HttpContext context, SavedReplyService service)
    {
        Guid? team = null;
        if (QueryText(context, "team") is { } text)
        {
            team = Guid.TryParse(text, out var id) ? id : throw new EolentValidationException([ValidationItem.InvalidParameter("team")]);
        }

        var activeOnly = QueryText(context, "active") == "true";
        return Results.Json(new SavedReplyListResponse([.. (await service.ListAsync(activeOnly, team, context.RequestAborted).ConfigureAwait(false)).Select(static r => Show(r))]));
    }

    private static async Task<IResult> CreateSavedReplyAsync(HttpContext context, SavedReplyService service)
    {
        var reply = await service.CreateAsync(await ReadBodyAsync<CreateSavedReply>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(reply);
        return Results.Created($"/api/v1/helpdesk/saved-replies/{reply.Id}", Show(reply));
    }

    private static async Task<IResult> GetSavedReplyAsync(string replyId, HttpContext context, SavedReplyService service)
    {
        var reply = await service.GetRequiredAsync(ParseId(replyId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(reply);
        return Results.Ok(Show(reply));
    }

    private static async Task<IResult> UpdateSavedReplyAsync(string replyId, HttpContext context, SavedReplyService service)
    {
        var reply = await service.GetRequiredAsync(ParseId(replyId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(reply);
        await service.UpdateAsync(reply, await ReadBodyAsync<UpdateSavedReply>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(reply);
        return Results.Ok(Show(reply));
    }

    private static async Task<IResult> ListTeamsAsync(HttpContext context, TeamService service)
        => Results.Json(new TeamListResponse([.. (await service.ListAsync(context.RequestAborted).ConfigureAwait(false)).Select(Show)]));

    private static async Task<IResult> CreateTeamAsync(HttpContext context, TeamService service)
    {
        var request = await context.Request.ReadFromJsonAsync<CreateTeam>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var team = await service.CreateAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(team);
        return Results.Created($"/api/v1/helpdesk/teams/{team.Id}", Show(new TeamView(team, [])));
    }

    private static async Task<IResult> GetTeamAsync(string teamId, HttpContext context, TeamService service)
    {
        var view = await service.GetViewAsync(ParseId(teamId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(view.Team);
        return Results.Ok(Show(view));
    }

    private static async Task<IResult> UpdateTeamAsync(string teamId, HttpContext context, TeamService service)
    {
        var team = await service.GetRequiredAsync(ParseId(teamId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(team);
        var raw = await context.Request.ReadFromJsonAsync<System.Text.Json.JsonElement>(context.RequestAborted).ConfigureAwait(false);
        if (raw.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        var body = raw.Deserialize<UpdateTeam>(WebJson) ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var clear = raw.TryGetProperty("defaultPriority", out var dp) && dp.ValueKind == System.Text.Json.JsonValueKind.Null;
        await service.UpdateAsync(team, body, clear, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(team);
        return Results.Ok(Show(await service.GetViewAsync(team.Id, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> AddTeamMemberAsync(string teamId, HttpContext context, TeamService service)
    {
        var team = await service.GetRequiredAsync(ParseId(teamId), context.RequestAborted).ConfigureAwait(false);
        var body = await context.Request.ReadFromJsonAsync<AddTeamMemberBody>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var member = await service.AddMemberAsync(team, body.UserId, context.RequestAborted).ConfigureAwait(false);
        return Results.Created($"/api/v1/helpdesk/teams/{team.Id}/members/{member.UserId}", Show(member));
    }

    private static async Task<IResult> RemoveTeamMemberAsync(string teamId, string userId, HttpContext context, TeamService service)
    {
        var team = await service.GetRequiredAsync(ParseId(teamId), context.RequestAborted).ConfigureAwait(false);
        await service.RemoveMemberAsync(team, ParseId(userId), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> SetAwayAsync(string teamId, string userId, HttpContext context, TeamService service)
    {
        var team = await service.GetRequiredAsync(ParseId(teamId), context.RequestAborted).ConfigureAwait(false);
        var body = await context.Request.ReadFromJsonAsync<SetAwayBody>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        return Results.Ok(Show(await service.SetAwayAsync(team, ParseId(userId), body.Away, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> SetOwnAwayAsync(string teamId, HttpContext context, TeamService service)
    {
        var team = await service.GetRequiredAsync(ParseId(teamId), context.RequestAborted).ConfigureAwait(false);
        var body = await context.Request.ReadFromJsonAsync<SetAwayBody>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        return Results.Ok(Show(await service.SetOwnAwayAsync(team, body.Away, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> ListBlockedAsync(HttpContext context, ChannelService service)
        => Results.Json(new BlockedSenderListResponse([.. (await service.ListBlockedAsync(context.RequestAborted).ConfigureAwait(false)).Select(Show)]));

    private static async Task<IResult> BlockSenderAsync(HttpContext context, ChannelService service)
    {
        var request = await context.Request.ReadFromJsonAsync<AddBlockedSender>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var row = await service.BlockAsync(request, context.RequestAborted).ConfigureAwait(false);
        return Results.Created($"/api/v1/helpdesk/blocked-senders/{row.Id}", Show(row));
    }

    private static async Task<IResult> UnblockSenderAsync(string senderId, HttpContext context, ChannelService service)
    {
        await service.UnblockAsync(ParseId(senderId), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static TicketResponse Show(Ticket t) => new(t.Id, t.Number, t.Subject, t.RequesterKind, t.RequesterId, t.CompanyId, t.Status, t.Priority, t.Category, t.TeamId, t.AssigneeId, t.Channel, t.FollowUpOfId, t.LastMessageAt, t.SolvedAt, t.ClosedAt, t.Version, t.CreatedAt, t.UpdatedAt, t.FirstResponseDueAt, t.ResolutionDueAt, t.FirstRespondedAt, t.FirstResponseSeconds, t.ResolutionSeconds, t.FirstResponseBusinessSeconds, t.ResolutionBusinessSeconds, t.ErasedAt);

    private static OptionResponse Show(OptionValue o) => new(o.Id, o.Kind, o.Code, OptionService.NamesOf(o), o.Position, o.Active, o.Version);

    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();

    private static async Task<byte[]> ReadBodyAsync(HttpContext context)
    {
        using var buffer = new MemoryStream();
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private static async Task<IResult> CreateTicketAsync(HttpContext context, TicketService service)
    {
        var request = await context.Request.ReadFromJsonAsync<CreateTicket>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var ticket = await service.CreateAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(ticket);
        return Results.Created($"/api/v1/helpdesk/tickets/{ticket.Id}", Show(ticket));
    }

    private static async Task<IResult> GetTicketAsync(string ticketId, HttpContext context, TicketService service)
    {
        var ticket = await service.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(ticket);
        return Results.Ok(Show(ticket));
    }

    private static async Task<IResult> UpdateTicketAsync(string ticketId, HttpContext context, TicketService service)
    {
        var ticket = await service.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);

        // The precondition comes before the body is looked at: a stale or missing If-Match is 412 or 428 whatever the body says.
        context.Request.CheckIfMatch(ticket);
        var body = JsonSerializer.Deserialize<JsonElement>(await ReadBodyAsync(context).ConfigureAwait(false));

        // A property that cannot be patched (the requester, the channel, the number, the status) is refused by name, never silently ignored.
        var unknown = body.ValueKind == JsonValueKind.Object ? body.EnumerateObject().Select(static p => p.Name).Where(static n => !TicketService.PatchNames.Contains(n)).ToList() : [];
        if (unknown.Count > 0)
        {
            throw new EolentValidationException([.. unknown.Select(static n => ValidationItem.Invalid(n))]);
        }

        await service.UpdateAsync(ticket, MergePatch.Read(body, TicketService.PatchNames), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(ticket);
        return Results.Ok(Show(ticket));
    }

    private static async Task<IResult> SetStatusAsync(string ticketId, HttpContext context, TicketService service)
    {
        var ticket = await service.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(ticket);
        var body = await context.Request.ReadFromJsonAsync<SetTicketStatusBody>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        await service.SetStatusAsync(ticket, body.Status, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(ticket);
        return Results.Ok(Show(ticket));
    }

    private static async Task<IResult> MergeAsync(string ticketId, HttpContext context, TicketService tickets, MergeService merge)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(ticket);
        var body = await context.Request.ReadFromJsonAsync<MergeTicket>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var survivor = await merge.MergeAsync(ticket, body, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(survivor);
        return Results.Ok(Show(survivor));
    }

    private static async Task<IResult> MarkSpamAsync(string ticketId, HttpContext context, TicketService tickets, SpamService spam)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(ticket);
        // The body is optional: without one the sender is not blocked.
        var body = context.Request.HasJsonContentType()
            ? await context.Request.ReadFromJsonAsync<MarkSpam>(context.RequestAborted).ConfigureAwait(false) ?? new MarkSpam()
            : new MarkSpam();
        var result = await spam.MarkAsync(ticket, body, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(ticket);
        return Results.Ok(new MarkSpamResponse(Show(ticket), result.SenderBlocked));
    }

    private static async Task<IResult> EraseAsync(string ticketId, HttpContext context, TicketService tickets, ErasureService erasure)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(ticket);
        await erasure.EraseAsync(ticket, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(ticket);
        return Results.Ok(Show(ticket));
    }

    private static async Task<IResult> HistoryAsync(string ticketId, HttpContext context, TicketService service)
    {
        var ticket = await service.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        var items = await service.HistoryAsync(ticket.Id, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new TicketHistoryResponse([.. items.Select(static c => new TicketChangeResponse(c.Field, c.FromValue, c.ToValue, c.ChangedAt, c.ChangedBy, c.Source, c.TriggerId))]));
    }

    private static async Task<IResult> ListTicketsAsync(HttpContext context, TicketService service, ListCursorCodec codec, TimeProvider time)
    {
        var request = ListQueryParser.Parse(context.Request, TicketSpec);
        if (request.Sort.Count != 1 || request.Sort[0].Property != "createdAt" || !request.Sort[0].Descending)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        string? One(string name) => request.Equal.TryGetValue(name, out var values) ? Convert.ToString(values[0], CultureInfo.InvariantCulture) : null;
        Guid? ReadGuid(string name, string? text) => text is null ? null : Guid.TryParse(text, out var parsed) ? parsed : throw new EolentValidationException([ValidationItem.InvalidParameter(name)]);
        var status = One("status");
        if (status is not null && !TicketStatuses.All.Contains(status))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("filter[status]")]);
        }

        var priority = One("priority");
        if (priority is not null && !TicketPriorities.All.Contains(priority))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("filter[priority]")]);
        }

        var overdue = One("overdue");
        if (overdue is not null && overdue is not ("true" or "false"))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("filter[overdue]")]);
        }

        DateTimeOffset? OverdueNow() => overdue == "true" ? time.GetUtcNow() : null;
        var assignee = One("assignee");
        var assigneeId = assignee is null or "none" ? null : ReadGuid("filter[assignee]", assignee);
        var filter = new TicketFilter(status, assigneeId, assignee == "none", priority, One("category"), ReadGuid("filter[requester]", One("requester")), OverdueNow(), ReadGuid("filter[team]", One("team")), TagService.KeyOf(One("tag")) is { } tagKey ? tagKey : (One("tag") is null ? null : throw new EolentValidationException([ValidationItem.InvalidParameter("filter[tag]")])));
        return await PageTicketsAsync(context, request, filter, service, codec).ConfigureAwait(false);
    }

    private static async Task<IResult> PageTicketsAsync(HttpContext context, ListRequest request, TicketFilter filter, TicketService service, ListCursorCodec codec)
    {
        TicketPosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(TicketCursor, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
                || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new TicketPosition(created, id);
        }

        int? total = request.IncludeTotal ? await service.CountAsync(filter, context.RequestAborted).ConfigureAwait(false) : null;
        var page = await service.ListAsync(filter, request.Limit, after, context.RequestAborted).ConfigureAwait(false);
        string? next = page.HasMore ? codec.Encode(TicketCursor, request, [MergePatch.Stamp(page.Items[^1].CreatedAt), page.Items[^1].Id.ToString()]) : null;
        return Results.Json(new TicketListResponse([.. page.Items.Select(Show)], next, total));
    }

    private static MessageResponse Show(TicketMessage m, string? body) => new(m.Id, m.Direction, m.Visibility, m.AuthorKind, m.AuthorId, m.SentAt, body);

    private static async Task<IResult> ListMessagesAsync(string ticketId, HttpContext context, TicketService tickets, MessageService messages, ListCursorCodec codec)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        var (page, next) = await ReadMessagePageAsync(context, ticket, messages, codec, includeNotes: true).ConfigureAwait(false);
        return Results.Json(new MessageListResponse([.. page.Items.Select(static v => Show(v.Message, v.Body))], next));
    }

    private static async Task<(MessagePage Page, string? Next)> ReadMessagePageAsync(HttpContext context, Ticket ticket, MessageService messages, ListCursorCodec codec, bool includeNotes, bool withStrangers = true)
    {
        var request = ListQueryParser.Parse(context.Request, MessageSpec);
        if (request.Sort.Count != 1 || request.Sort[0].Property != "sentAt" || request.Sort[0].Descending)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        MessagePosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(MessageCursor, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
                || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var sent))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new MessagePosition(sent, id);
        }

        var page = await messages.ReadAsync(ticket.Id, includeNotes, request.Limit, after, context.RequestAborted, withStrangers).ConfigureAwait(false);
        string? next = page.HasMore ? codec.Encode(MessageCursor, request, [MergePatch.Stamp(page.Items[^1].Message.SentAt), page.Items[^1].Message.Id.ToString()]) : null;
        return (page, next);
    }

    private static async Task<IResult> PortalListAsync(HttpContext context, PortalService portal)
    {
        var text = QueryText(context, "limit");
        var limit = text is null ? 50 : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var l) && l is >= 1 and <= PortalService.MaxList ? l : throw new EolentValidationException([ValidationItem.InvalidParameter("limit")]);
        return Results.Json(new PortalTicketListResponse([.. (await portal.ListAsync(limit, context.RequestAborted).ConfigureAwait(false)).Select(static t => ShowPortal(t))]));
    }

    private static async Task<IResult> PortalOpenAsync(HttpContext context, PortalService portal)
    {
        var request = await context.Request.ReadFromJsonAsync<OpenPortalTicket>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var ticket = await portal.OpenAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(ticket);
        return Results.Created($"/api/v1/helpdesk/portal/tickets/{ticket.Id}", ShowPortal(ticket));
    }

    private static async Task<IResult> PortalGetAsync(string ticketId, HttpContext context, PortalService portal)
    {
        var ticket = await portal.GetOwnAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(ticket);
        return Results.Ok(ShowPortal(ticket));
    }

    private static async Task<IResult> PortalMessagesAsync(string ticketId, HttpContext context, PortalService portal, MessageService messages, ListCursorCodec codec)
    {
        var ticket = await portal.GetOwnAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        var (page, next) = await ReadMessagePageAsync(context, ticket, messages, codec, includeNotes: false, withStrangers: false).ConfigureAwait(false);
        // A message from a stranger who knew the ticket's token is not the requester's conversation: the store leaves it out before any text is read.
        return Results.Json(new PortalMessageListResponse([.. page.Items.Select(static v => new PortalMessageResponse(v.Message.Id, v.Message.Direction, v.Message.AuthorKind, v.Message.SentAt, v.Body))], next));
    }

    private static async Task<IResult> PortalAnswerAsync(string ticketId, HttpContext context, PortalService portal)
    {
        var ticket = await portal.GetOwnAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        var request = await context.Request.ReadFromJsonAsync<PortalAnswer>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var message = await portal.AnswerAsync(ticket, request, context.RequestAborted).ConfigureAwait(false);
        return Results.Created($"/api/v1/helpdesk/portal/tickets/{ticket.Id}/messages", new PortalMessageResponse(message.Id, message.Direction, message.AuthorKind, message.SentAt, request.Body?.Trim()));
    }

    private static async Task<IResult> PortalSolveAsync(string ticketId, HttpContext context, PortalService portal)
    {
        var ticket = await portal.GetOwnAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(ticket);
        await portal.SolveAsync(ticket, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(ticket);
        return Results.Ok(ShowPortal(ticket));
    }

    private static PortalTicketResponse ShowPortal(Ticket t) => new(t.Id, t.Number, t.Subject, t.Status, t.Category, t.CreatedAt, t.LastMessageAt, t.SolvedAt, t.ClosedAt, t.Version);

    private static async Task<IResult> ReplyAsync(string ticketId, HttpContext context, TicketService tickets, MessageService messages)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        var request = await context.Request.ReadFromJsonAsync<AddMessage>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var message = await messages.ReplyAsync(ticket, request, context.RequestAborted).ConfigureAwait(false);
        return Results.Created($"/api/v1/helpdesk/tickets/{ticket.Id}/messages", Show(message, request.Body?.Trim()));
    }

    private static async Task<IResult> NoteAsync(string ticketId, HttpContext context, TicketService tickets, MessageService messages)
    {
        var ticket = await tickets.GetRequiredAsync(ParseId(ticketId), context.RequestAborted).ConfigureAwait(false);
        var request = await context.Request.ReadFromJsonAsync<AddNote>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var message = await messages.NoteAsync(ticket, request, context.RequestAborted).ConfigureAwait(false);
        return Results.Created($"/api/v1/helpdesk/tickets/{ticket.Id}/messages", Show(message, request.Body?.Trim()));
    }

    private static async Task<IResult> ListOptionsAsync(string kind, HttpContext context, OptionService service)
    {
        var all = string.Equals(context.Request.Query["includeInactive"], "true", StringComparison.OrdinalIgnoreCase);
        var values = await service.ListAsync(kind, all, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new OptionListResponse([.. values.Select(Show)]));
    }

    private static async Task<IResult> CreateOptionAsync(string kind, HttpContext context, OptionService service)
    {
        var request = await context.Request.ReadFromJsonAsync<CreateOption>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var value = await service.CreateAsync(kind, request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(value);
        return Results.Created($"/api/v1/helpdesk/option-values/{value.Id}", Show(value));
    }

    private static async Task<IResult> UpdateOptionAsync(string optionId, HttpContext context, OptionService service)
    {
        var value = await service.GetRequiredAsync(ParseId(optionId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(value);
        var body = await context.Request.ReadFromJsonAsync<UpdateOptionBody>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        await service.UpdateAsync(value, body.Names, body.Position, body.Active, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(value);
        return Results.Ok(Show(value));
    }
}
