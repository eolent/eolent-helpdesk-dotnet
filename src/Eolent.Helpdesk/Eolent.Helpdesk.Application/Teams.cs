using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.Helpdesk.Application;

/// <summary>What a client sends to create a team (PRD TM1).</summary>
/// <param name="Name">The name, 1 to 100 characters, unique within the tenant.</param>
/// <param name="DefaultPriority">The priority a ticket opened for the team starts with; optional.</param>
/// <param name="Calendar">A working-day calendar: a built-in one of the kernel (<c>workingDays</c>, <c>workingDays:CZ</c>, <c>workingDays:US</c>) or one the application registered; optional (DU2).</param>
/// <param name="TimeZone">An IANA time zone for the opening hours; optional, UTC without it.</param>
/// <param name="OpeningHours">Per weekday (<c>mon</c> to <c>sun</c>) a list of <c>HH:mm-HH:mm</c> intervals; optional.</param>
public sealed record CreateTeam(string? Name, string? DefaultPriority = null, string? Calendar = null, string? TimeZone = null, IReadOnlyDictionary<string, string[]>? OpeningHours = null);

/// <summary>What a client sends to change a team: every property is optional; an absent one is left alone.</summary>
/// <param name="Name">The new name.</param>
/// <param name="DefaultPriority">The new default priority.</param>
/// <param name="Active">Whether the team can be given tickets.</param>
/// <param name="Calendar">The new calendar; an empty text clears it.</param>
/// <param name="TimeZone">The new time zone; an empty text clears it.</param>
/// <param name="OpeningHours">The new opening hours; an empty object clears them.</param>
public sealed record UpdateTeam(string? Name, string? DefaultPriority, bool? Active, string? Calendar = null, string? TimeZone = null, IReadOnlyDictionary<string, string[]>? OpeningHours = null);

/// <summary>A team with its members.</summary>
/// <param name="Team">The team.</param>
/// <param name="Members">Its members, oldest first.</param>
public sealed record TeamView(Team Team, IReadOnlyList<TeamMember> Members);

/// <summary>The persistence the team use cases need.</summary>
public interface ITeamStore
{
    /// <summary>The teams, by name.</summary>
    Task<IReadOnlyList<Team>> ListAsync(CancellationToken cancellationToken);

    /// <summary>One tracked team, or null.</summary>
    Task<Team?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Whether a team has this name (compared without regard to case), other than <paramref name="exceptId"/>.</summary>
    Task<bool> NameTakenAsync(string name, Guid? exceptId, CancellationToken cancellationToken);

    /// <summary>The members of the teams, oldest first.</summary>
    Task<IReadOnlyList<TeamMember>> GetMembersAsync(IReadOnlyCollection<Guid> teamIds, CancellationToken cancellationToken);

    /// <summary>The ids of the teams a user belongs to.</summary>
    Task<IReadOnlyList<Guid>> TeamIdsOfAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>One tracked member of a team, or null.</summary>
    Task<TeamMember?> GetMemberAsync(Guid teamId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Starts tracking a team.</summary>
    void Add(Team team);

    /// <summary>Starts tracking a member.</summary>
    void Add(TeamMember member);

    /// <summary>Removes a member.</summary>
    void Remove(TeamMember member);
}

/// <summary>The team use cases (PRD TM1): a name, members who are active users, a default priority; a team in use is deactivated, never deleted.</summary>
public sealed class TeamService(ITeamStore store, BusinessHours businessHours, IPrincipalDirectory directory, ICallerAccessor callers, IUnitOfWork unit, IAuditTrail audit, IIdGenerator ids, TimeProvider time)
{
    private const string Module = "helpdesk";
    private const string Entity = "Team";
    private const int NameLength = 100;

    /// <summary>The teams with their members.</summary>
    public async Task<IReadOnlyList<TeamView>> ListAsync(CancellationToken cancellationToken)
    {
        var teams = await store.ListAsync(cancellationToken).ConfigureAwait(false);
        var members = await store.GetMembersAsync([.. teams.Select(static t => t.Id)], cancellationToken).ConfigureAwait(false);
        return [.. teams.Select(t => new TeamView(t, [.. members.Where(m => m.TeamId == t.Id)]))];
    }

    /// <summary>One team with its members, or a not found error.</summary>
    public async Task<TeamView> GetViewAsync(Guid id, CancellationToken cancellationToken)
    {
        var team = await GetRequiredAsync(id, cancellationToken).ConfigureAwait(false);
        return new TeamView(team, await store.GetMembersAsync([id], cancellationToken).ConfigureAwait(false));
    }

    /// <summary>One tracked team, or a not found error.</summary>
    public async Task<Team> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>Creates a team and commits; a name that is taken is a conflict.</summary>
    public async Task<Team> CreateAsync(CreateTeam request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = CheckName(request.Name);
        var priority = CheckPriority(request.DefaultPriority);
        if (await store.NameTakenAsync(name, null, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }

        var now = time.GetUtcNow();
        var team = new Team { Id = ids.NewId(), Name = name, NameKey = name.ToLowerInvariant(), DefaultPriority = priority, Calendar = CheckCalendar(request.Calendar), TimeZone = CheckZone(request.TimeZone), OpeningHours = OpeningHoursText(request.OpeningHours), CreatedAt = now, UpdatedAt = now };
        store.Add(team);
        audit.RecordAction(Module, Entity, team.Id.ToString(), "create");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
        return team;
    }

    /// <summary>Changes a team and commits.</summary>
    /// <param name="team">The tracked team.</param>
    /// <param name="request">The changes.</param>
    /// <param name="clearDefaultPriority">True when the body had <c>defaultPriority: null</c>: the team goes back to the module's default.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task UpdateAsync(Team team, UpdateTeam request, bool clearDefaultPriority, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(team);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Name is not null)
        {
            var name = CheckName(request.Name);
            if (await store.NameTakenAsync(name, team.Id, cancellationToken).ConfigureAwait(false))
            {
                throw EolentException.Of(HelpdeskErrors.Conflict, 409);
            }

            team.Name = name;
            team.NameKey = name.ToLowerInvariant();
        }

        if (request.DefaultPriority is not null)
        {
            team.DefaultPriority = CheckPriority(request.DefaultPriority);
        }
        else if (clearDefaultPriority)
        {
            team.DefaultPriority = null;
        }

        if (request.Calendar is not null)
        {
            team.Calendar = CheckCalendar(request.Calendar);
        }

        if (request.TimeZone is not null)
        {
            team.TimeZone = CheckZone(request.TimeZone);
        }

        if (request.OpeningHours is not null)
        {
            team.OpeningHours = OpeningHoursText(request.OpeningHours);
        }

        if (request.Active is { } active)
        {
            team.Active = active;
        }

        team.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, Entity, team.Id.ToString(), "update");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds an active user to a team and commits; a user already in it is a conflict.</summary>
    public async Task<TeamMember> AddMemberAsync(Team team, Guid? userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(team);
        if (userId is not { } user || user == Guid.Empty || (await directory.GetContactsAsync([user], cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            throw new EolentValidationException([ValidationItem.Invalid("userId")]);
        }

        if (await store.GetMemberAsync(team.Id, user, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }

        var member = new TeamMember { Id = ids.NewId(), TeamId = team.Id, UserId = user, AddedAt = time.GetUtcNow() };
        store.Add(member);
        audit.RecordAction(Module, nameof(TeamMember), member.Id.ToString(), "create");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
        return member;
    }

    /// <summary>Removes a member from a team and commits. Tickets that name the user as their assignee keep them.</summary>
    public async Task RemoveMemberAsync(Team team, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(team);
        var member = await store.GetMemberAsync(team.Id, userId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        store.Remove(member);
        audit.RecordAction(Module, nameof(TeamMember), member.Id.ToString(), "delete");
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Marks a member as away or back (PRD AS3) and commits.</summary>
    public async Task<TeamMember> SetAwayAsync(Team team, Guid userId, bool away, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(team);
        var member = await store.GetMemberAsync(team.Id, userId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        member.Away = away;
        audit.RecordAction(Module, nameof(TeamMember), member.Id.ToString(), "update");
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return member;
    }

    /// <summary>Marks the caller as away or back in <paramref name="team"/> (PRD AS3: a member is available unless they marked themselves away) and commits; a caller who is not a member of the team gets a not found error.</summary>
    public async Task<TeamMember> SetOwnAwayAsync(Team team, bool away, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(team);
        var caller = callers.Current;
        return caller is { Kind: PrincipalKind.User } ? await SetAwayAsync(team, caller.Id, away, cancellationToken).ConfigureAwait(false) : throw EolentException.NotFound();
    }

    /// <summary>The active team with this id, or a validation error on <paramref name="path"/>.</summary>
    public async Task<Team> RequireActiveAsync(Guid id, string path, CancellationToken cancellationToken)
        => await store.GetAsync(id, cancellationToken).ConfigureAwait(false) is { Active: true } team ? team : throw new EolentValidationException([ValidationItem.Invalid(path)]);

    private static string? OpeningHoursText(IReadOnlyDictionary<string, string[]>? hours) => OpeningHours.Normalise(hours);

    private string? CheckCalendar(string? calendar)
    {
        var clean = HelpdeskText.Clean(calendar);
        return clean is null ? null : clean.Length <= 50 && businessHours.KnowsCalendar(clean) ? clean : throw new EolentValidationException([ValidationItem.Invalid("calendar")]);
    }

    private static string? CheckZone(string? zone)
    {
        var clean = HelpdeskText.Clean(zone);
        return clean is null ? null : clean.Length <= 64 && BusinessHours.TryZone(clean) is not null ? clean : throw new EolentValidationException([ValidationItem.Invalid("timeZone")]);
    }

    private static string CheckName(string? name)
    {
        var clean = HelpdeskText.Clean(name);
        return clean is null || clean.Length > NameLength ? throw new EolentValidationException([ValidationItem.Invalid("name")]) : clean;
    }

    private static string? CheckPriority(string? priority)
    {
        var clean = HelpdeskText.Clean(priority);
        return clean is null ? null : TicketPriorities.All.Contains(clean) ? clean : throw new EolentValidationException([ValidationItem.Invalid("defaultPriority")]);
    }

    private async Task CommitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // Two requests used the same name or added the same member at once: the caller repeats the call (PRD X3).
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }
    }
}
