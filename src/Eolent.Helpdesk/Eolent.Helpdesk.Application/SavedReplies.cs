using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.Helpdesk.Application;

/// <summary>What a client sends to make a saved reply (PRD SR1).</summary>
/// <param name="Name">The name, 1 to 100 characters, unique within the team (or among the replies for everyone).</param>
/// <param name="CrmTemplateId">The CRM e-mail template that holds the subject and the body.</param>
/// <param name="TeamId">The team the reply belongs to; absent for everyone. It cannot be changed later.</param>
public sealed record CreateSavedReply(string? Name, Guid? CrmTemplateId, Guid? TeamId = null);

/// <summary>What a client sends to change a saved reply; an absent property is left alone.</summary>
/// <param name="Name">The new name.</param>
/// <param name="CrmTemplateId">The new template.</param>
/// <param name="Active">Whether agents may choose it.</param>
public sealed record UpdateSavedReply(string? Name, Guid? CrmTemplateId, bool? Active);

/// <summary>The persistence the saved replies need.</summary>
public interface ISavedReplyStore
{
    /// <summary>The replies, for everyone first and then by team, by name; <paramref name="activeOnly"/> leaves out the inactive ones.</summary>
    Task<IReadOnlyList<SavedReply>> ListAsync(bool activeOnly, Guid? teamId, CancellationToken cancellationToken);

    /// <summary>One tracked reply, or null.</summary>
    Task<SavedReply?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Whether a reply of the scope has this name (without regard to case), other than <paramref name="exceptId"/>.</summary>
    Task<bool> NameTakenAsync(string scopeKey, string nameKey, Guid? exceptId, CancellationToken cancellationToken);

    /// <summary>Starts tracking a reply.</summary>
    void Add(SavedReply reply);
}

/// <summary>The saved reply use cases (PRD SR1): the module keeps the name, the team and the id of the CRM template; rendering comes with the CRM's contracts.</summary>
public sealed class SavedReplyService(ISavedReplyStore store, ITeamStore teams, IUnitOfWork unit, IAuditTrail audit, IIdGenerator ids, TimeProvider time)
{
    private const string Module = "helpdesk";
    private const string Entity = "SavedReply";
    private const int NameLength = 100;

    /// <summary>The replies; <paramref name="activeOnly"/> leaves out the inactive ones, <paramref name="teamId"/> shows those for everyone and those of the team.</summary>
    public Task<IReadOnlyList<SavedReply>> ListAsync(bool activeOnly, Guid? teamId, CancellationToken cancellationToken) => store.ListAsync(activeOnly, teamId, cancellationToken);

    /// <summary>One tracked reply, or a not found error.</summary>
    public async Task<SavedReply> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>Makes a reply and commits; a name taken in the scope is a conflict, an unknown team a validation error.</summary>
    public async Task<SavedReply> CreateAsync(CreateSavedReply request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = CheckName(request.Name);
        var template = CheckTemplate(request.CrmTemplateId);
        if (request.TeamId is { } team && (team == Guid.Empty || await teams.GetAsync(team, cancellationToken).ConfigureAwait(false) is null))
        {
            throw new EolentValidationException([ValidationItem.Invalid("teamId")]);
        }

        var scope = request.TeamId is { } t ? t.ToString("N", CultureInfo.InvariantCulture) : SavedReply.EveryoneScope;
        if (await store.NameTakenAsync(scope, name.ToLowerInvariant(), null, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }

        var now = time.GetUtcNow();
        var reply = new SavedReply { Id = ids.NewId(), Name = name, NameKey = name.ToLowerInvariant(), TeamId = request.TeamId, ScopeKey = scope, CrmTemplateId = template, CreatedAt = now, UpdatedAt = now };
        store.Add(reply);
        audit.RecordAction(Module, Entity, reply.Id.ToString(), "create");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
        return reply;
    }

    /// <summary>Changes a reply and commits. A reply in use is deactivated, never deleted.</summary>
    public async Task UpdateAsync(SavedReply reply, UpdateSavedReply request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reply);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Name is not null)
        {
            var name = CheckName(request.Name);
            if (await store.NameTakenAsync(reply.ScopeKey, name.ToLowerInvariant(), reply.Id, cancellationToken).ConfigureAwait(false))
            {
                throw EolentException.Of(HelpdeskErrors.Conflict, 409);
            }

            reply.Name = name;
            reply.NameKey = name.ToLowerInvariant();
        }

        if (request.CrmTemplateId is not null)
        {
            reply.CrmTemplateId = CheckTemplate(request.CrmTemplateId);
        }

        if (request.Active is { } active)
        {
            reply.Active = active;
        }

        reply.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, Entity, reply.Id.ToString(), "update");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string CheckName(string? name)
    {
        var clean = HelpdeskText.Clean(name);
        return clean is null || clean.Length > NameLength ? throw new EolentValidationException([ValidationItem.Invalid("name")]) : clean;
    }

    private static Guid CheckTemplate(Guid? id) => id is { } value && value != Guid.Empty ? value : throw new EolentValidationException([ValidationItem.Invalid("crmTemplateId")]);

    private async Task CommitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is UniqueViolationException or ConcurrencyConflictException)
        {
            // Two requests took the same name or changed the same row at once: the caller repeats the call (PRD X3).
            throw EolentException.Of(HelpdeskErrors.Conflict, 409);
        }
    }
}
