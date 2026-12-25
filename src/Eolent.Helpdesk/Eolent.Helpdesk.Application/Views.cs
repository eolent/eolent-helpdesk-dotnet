using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.Helpdesk.Application;

/// <summary>
/// What a view filters by (PRD AS1); every property present must hold. A misspelled property is refused.
/// </summary>
/// <param name="Status">Any of these statuses; without it a view shows the tickets that are not closed.</param>
/// <param name="Priority">Any of these priorities.</param>
/// <param name="Category">Any of these category codes.</param>
/// <param name="TeamId">Any of these teams.</param>
/// <param name="MyTeams">True: in a team the caller belongs to.</param>
/// <param name="Assignee"><c>me</c> (the caller), <c>none</c> (unassigned) or a user id.</param>
/// <param name="Tag">The ticket has this tag (without regard to case).</param>
/// <param name="Overdue">True: not solved or closed and past a due time that is not met (PRD DU3), now.</param>
/// <param name="DueBefore">Not solved or closed and a due time that is not met falls before this moment.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ViewFilter(
    IReadOnlyList<string>? Status = null,
    IReadOnlyList<string>? Priority = null,
    IReadOnlyList<string>? Category = null,
    IReadOnlyList<Guid>? TeamId = null,
    bool? MyTeams = null,
    string? Assignee = null,
    string? Tag = null,
    bool? Overdue = null,
    DateTimeOffset? DueBefore = null);

/// <summary>What a client sends to define a view.</summary>
/// <param name="Name">The name, 1 to 100 characters, unique without regard to case.</param>
/// <param name="Filter">The filter; the default shows every ticket that is not closed.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateView(string? Name, ViewFilter? Filter = null);

/// <summary>What a client sends to change a view; an absent property is left alone, a filter replaces the old one.</summary>
/// <param name="Name">The new name.</param>
/// <param name="Filter">The new filter.</param>
/// <param name="Active">Whether agents see it.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateView(string? Name, ViewFilter? Filter, bool? Active);

/// <summary>A view as shown: the built-in ones have a code as id and no row.</summary>
/// <param name="Id">A built-in code (<see cref="ViewService.BuiltIns"/>) or the id of a defined view.</param>
/// <param name="Name">The name; a client localises the built-in ones by their code.</param>
/// <param name="BuiltIn">Whether the view is part of the module.</param>
/// <param name="Filter">The filter.</param>
/// <param name="Row">The row of a defined view, or null.</param>
public sealed record ViewInfo(string Id, string Name, bool BuiltIn, ViewFilter Filter, TicketView? Row);

/// <summary>The persistence the views need.</summary>
public interface IViewStore
{
    /// <summary>The defined views by name; <paramref name="activeOnly"/> leaves out the inactive ones.</summary>
    Task<IReadOnlyList<TicketView>> ListAsync(bool activeOnly, CancellationToken cancellationToken);

    /// <summary>One tracked view, or null.</summary>
    Task<TicketView?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Whether a view has this name key, other than <paramref name="exceptId"/>.</summary>
    Task<bool> NameTakenAsync(string nameKey, Guid? exceptId, CancellationToken cancellationToken);

    /// <summary>Starts tracking a view.</summary>
    void Add(TicketView view);
}

/// <summary>The view use cases (PRD AS1): five built-in views, and views a tenant defines as saved filters of the ticket list.</summary>
public sealed class ViewService(IViewStore store, ITeamStore teams, OptionService options, ICallerAccessor callers, IUnitOfWork unit, IAuditTrail audit, IIdGenerator ids, TimeProvider time)
{
    /// <summary>The caller's tickets that are still being worked.</summary>
    public const string Mine = "mine";

    /// <summary>The unassigned tickets of the caller's teams.</summary>
    public const string MyTeamsUnassigned = "my-teams-unassigned";

    /// <summary>Every ticket that is not solved or closed.</summary>
    public const string AllOpen = "all-open";

    /// <summary>The overdue tickets (PRD DU3).</summary>
    public const string Overdue = "overdue";

    /// <summary>The tickets that wait for the requester or a third party.</summary>
    public const string Waiting = "waiting";

    private const string Module = "helpdesk";
    private const string Entity = "TicketView";
    private const int NameLength = 100;
    private const int FilterColumn = 2000;
    private const int MaxItems = 20;
    private static readonly string[] Active = [TicketStatuses.New, TicketStatuses.Open, TicketStatuses.WaitingForRequester, TicketStatuses.WaitingForThirdParty];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The built-in views, in order.</summary>
    public static IReadOnlyList<ViewInfo> BuiltIns { get; } =
    [
        new(Mine, "Mine", true, new ViewFilter(Status: Active, Assignee: "me"), null),
        new(MyTeamsUnassigned, "My teams' unassigned", true, new ViewFilter(Status: Active, MyTeams: true, Assignee: "none"), null),
        new(AllOpen, "All open", true, new ViewFilter(Status: Active), null),
        new(Overdue, "Overdue", true, new ViewFilter(Overdue: true), null),
        new(Waiting, "Waiting", true, new ViewFilter(Status: [TicketStatuses.WaitingForRequester, TicketStatuses.WaitingForThirdParty]), null),
    ];

    /// <summary>The built-in views, then the defined ones by name.</summary>
    public async Task<IReadOnlyList<ViewInfo>> ListAsync(bool activeOnly, CancellationToken cancellationToken)
        => [.. BuiltIns, .. (await store.ListAsync(activeOnly, cancellationToken).ConfigureAwait(false)).Select(Show)];

    /// <summary>One view by built-in code or id, or a not found error.</summary>
    public async Task<ViewInfo> GetRequiredAsync(string id, CancellationToken cancellationToken)
    {
        var builtIn = BuiltIns.FirstOrDefault(v => v.Id == id);
        if (builtIn is not null)
        {
            return builtIn;
        }

        var row = Guid.TryParse(id, out var guid) ? await store.GetAsync(guid, cancellationToken).ConfigureAwait(false) : null;
        return row is null ? throw EolentException.NotFound() : Show(row);
    }

    /// <summary>The tracked row of a defined view, or a not found error (a built-in view has none).</summary>
    public async Task<TicketView> GetRowRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>Makes a view and commits; a taken name is a conflict.</summary>
    public async Task<TicketView> CreateAsync(CreateView request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = CheckName(request.Name);
        var filter = await CheckFilterAsync(request.Filter ?? new ViewFilter(), cancellationToken).ConfigureAwait(false);
        if (await store.NameTakenAsync(name.ToLowerInvariant(), null, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }

        var now = time.GetUtcNow();
        var view = new TicketView { Id = ids.NewId(), Name = name, NameKey = name.ToLowerInvariant(), Filter = filter, CreatedAt = now, UpdatedAt = now };
        store.Add(view);
        audit.RecordAction(Module, Entity, view.Id.ToString(), "create");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
        return view;
    }

    /// <summary>Changes a view and commits.</summary>
    public async Task UpdateAsync(TicketView view, UpdateView request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Name is not null)
        {
            var name = CheckName(request.Name);
            if (await store.NameTakenAsync(name.ToLowerInvariant(), view.Id, cancellationToken).ConfigureAwait(false))
            {
                throw EolentException.Of(HelpdeskErrors.Conflict, 409);
            }

            view.Name = name;
            view.NameKey = name.ToLowerInvariant();
        }

        if (request.Filter is not null)
        {
            view.Filter = await CheckFilterAsync(request.Filter, cancellationToken).ConfigureAwait(false);
        }

        if (request.Active is { } active)
        {
            view.Active = active;
        }

        view.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, Entity, view.Id.ToString(), "update");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The list filter of a view for the caller at <paramref name="now"/>: <c>me</c> becomes the caller, <c>myTeams</c> the teams the caller belongs to (none when they belong to none, so the view is empty), and
    /// "overdue" or "due before" the due-time test of the list.
    /// </summary>
    public async Task<TicketFilter> ToTicketFilterAsync(ViewFilter filter, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var caller = callers.Current is { Kind: PrincipalKind.User } user ? user.Id : (Guid?)null;
        Guid? assignee = null;
        var unassigned = false;
        switch (filter.Assignee)
        {
            case null:
                break;
            case "none":
                unassigned = true;
                break;
            case "me":
                // A caller who is not a user has no tickets of their own: an id nobody has.
                assignee = caller ?? Guid.Empty;
                break;
            default:
                assignee = Guid.Parse(filter.Assignee);
                break;
        }

        IReadOnlyCollection<Guid>? teamIds = filter.TeamId;
        if (filter.MyTeams == true)
        {
            var mine = caller is { } id ? await teams.TeamIdsOfAsync(id, cancellationToken).ConfigureAwait(false) : [];
            teamIds = teamIds is null ? mine : [.. mine.Intersect(teamIds)];
        }

        // Both conditions must hold: the earlier of the two moments.
        DateTimeOffset? dueAt = filter.Overdue == true ? (filter.DueBefore is { } before && before < now ? before : now) : filter.DueBefore;
        return new TicketFilter(null, assignee, unassigned, null, null, null, dueAt, null, filter.Tag is null ? null : TagService.KeyOf(filter.Tag), filter.Status, filter.Priority, filter.Category, teamIds);
    }

    private static ViewInfo Show(TicketView view) => new(view.Id.ToString(), view.Name, false, JsonSerializer.Deserialize<ViewFilter>(view.Filter, Json) ?? new ViewFilter(), view);

    private static string CheckName(string? name)
    {
        var clean = HelpdeskText.Clean(name);
        return clean is null || clean.Length > NameLength ? throw new EolentValidationException([ValidationItem.Invalid("name")]) : clean;
    }

    private static IReadOnlyList<string> Pick(IReadOnlyList<string> values, string name, IReadOnlyCollection<string> allowed)
        => values.Count is 0 or > MaxItems || values.Any(v => !allowed.Contains(v)) ? throw new EolentValidationException([ValidationItem.Invalid(name)]) : [.. values.Distinct()];

    private async Task<string> CheckFilterAsync(ViewFilter filter, CancellationToken cancellationToken)
    {
        var clean = filter with
        {
            Status = filter.Status is null ? null : Pick(filter.Status, "filter.status", TicketStatuses.All),
            Priority = filter.Priority is null ? null : Pick(filter.Priority, "filter.priority", TicketPriorities.All),
            TeamId = filter.TeamId is null ? null : [.. filter.TeamId.Distinct()],
            Tag = filter.Tag is null ? null : (TagService.KeyOf(filter.Tag) is null ? throw new EolentValidationException([ValidationItem.Invalid("filter.tag")]) : HelpdeskText.Clean(filter.Tag)),
        };
        if (clean.Assignee is { } assignee && assignee is not ("me" or "none") && !Guid.TryParse(assignee, out _))
        {
            throw new EolentValidationException([ValidationItem.Invalid("filter.assignee")]);
        }

        if (clean.TeamId is { } ts)
        {
            if (ts.Count is 0 or > MaxItems)
            {
                throw new EolentValidationException([ValidationItem.Invalid("filter.teamId")]);
            }

            foreach (var team in ts)
            {
                if (team == Guid.Empty || await teams.GetAsync(team, cancellationToken).ConfigureAwait(false) is null)
                {
                    throw new EolentValidationException([ValidationItem.Invalid("filter.teamId")]);
                }
            }
        }

        if (clean.Category is { } categories)
        {
            var known = (await options.ListAsync(OptionKinds.Category, includeInactive: true, cancellationToken).ConfigureAwait(false)).Select(static o => o.Code).ToHashSet(StringComparer.Ordinal);
            if (categories.Count is 0 or > MaxItems || categories.Any(c => !known.Contains(c)))
            {
                throw new EolentValidationException([ValidationItem.Invalid("filter.category")]);
            }
        }

        var json = JsonSerializer.Serialize(clean, Json);
        return json.Length > FilterColumn ? throw new EolentValidationException([ValidationItem.Invalid("filter")]) : json;
    }

    private async Task CommitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is UniqueViolationException or ConcurrencyConflictException)
        {
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }
    }
}
