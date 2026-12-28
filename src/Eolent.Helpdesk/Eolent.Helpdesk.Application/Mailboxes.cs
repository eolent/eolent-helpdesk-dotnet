using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Microsoft.Extensions.Logging;

namespace Eolent.Helpdesk.Application;

/// <summary>The data of <c>helpdesk.mailbox.failed</c>: the mailbox id only, never an address, a name or a credential (PRD CH1).</summary>
/// <param name="MailboxId">The mailbox that was marked failed.</param>
public sealed record MailboxFailedEventData(Guid MailboxId);

/// <summary>The secret column of the mailboxes (ADR 0026).</summary>
public static class MailboxSecrets
{
    /// <summary>The password of a mailbox.</summary>
    public static readonly SecretColumn Password = new("helpdesk", "Mailbox", nameof(Mailbox.ProtectedPassword), "helpdesk_mailboxes", "Id", TenantScoped: true);
}

/// <summary>What the reader needs to open a mailbox. It prints no password.</summary>
/// <param name="Host">The server.</param>
/// <param name="Port">The port.</param>
/// <param name="UserName">The login name.</param>
/// <param name="Password">The password; never log it.</param>
public sealed record MailboxConnection(string Host, int Port, string UserName, string Password)
{
    /// <summary>Does not print the password.</summary>
    public override string ToString() => $"MailboxConnection {{ Port = {Port} }}";
}

/// <summary>A message of a folder: its UID, and the neutral message, or null when it could not be read as one (no sender, say).</summary>
/// <param name="Uid">The UID in the folder.</param>
/// <param name="Message">The message, or null.</param>
public sealed record MailboxItem(long Uid, InboundMailMessage? Message);

/// <summary>What one read of a folder found.</summary>
/// <param name="UidValidity">The folder's UIDVALIDITY now.</param>
/// <param name="LastUid">When <paramref name="Reset"/>: the highest UID in the folder (the new position); otherwise the highest UID among <paramref name="Items"/>, or the position that was given.</param>
/// <param name="Reset">True when there was no position or the UIDVALIDITY changed: nothing was read, and <paramref name="LastUid"/> is where reading starts from now on.</param>
/// <param name="Items">The messages after the position, oldest first, at most the batch size.</param>
/// <param name="More">True when more messages wait after the last item.</param>
public sealed record MailboxRead(long UidValidity, long LastUid, bool Reset, IReadOnlyList<MailboxItem> Items, bool More);

/// <summary>
/// Reads a folder of a mailbox over IMAP (PRD CH1). An implementation opens the folder read-only, so it changes and deletes nothing on the server, uses TLS (STARTTLS is required, never a plain
/// connection) and puts no address, subject, body or credential into an exception message.
/// </summary>
public interface IMailboxReader
{
    /// <summary>
    /// Reads the messages of <paramref name="folder"/> after <paramref name="afterUid"/>. When <paramref name="knownUidValidity"/> or <paramref name="afterUid"/> is null, or the folder's UIDVALIDITY
    /// differs from <paramref name="knownUidValidity"/>, it reads nothing and answers a reset to the end of the folder.
    /// </summary>
    Task<MailboxRead> ReadAsync(MailboxConnection connection, string folder, long? knownUidValidity, long? afterUid, int max, CancellationToken cancellationToken);
}

/// <summary>Persistence of mailboxes and their folders (PRD CH1). Reads are tracked: the caller changes the rows and commits.</summary>
public interface IMailboxStore
{
    /// <summary>One mailbox, or null.</summary>
    Task<Mailbox?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The tenant's mailboxes by name.</summary>
    Task<IReadOnlyList<Mailbox>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Up to <paramref name="max"/> mailboxes that the job reads, the one polled longest ago first.</summary>
    Task<IReadOnlyList<Mailbox>> ListActiveAsync(int max, CancellationToken cancellationToken);

    /// <summary>The folders of a mailbox by name.</summary>
    Task<IReadOnlyList<MailboxFolder>> GetFoldersAsync(Guid mailboxId, CancellationToken cancellationToken);

    /// <summary>The names of the folders of all the given mailboxes, in one query.</summary>
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<string>>> GetFolderNamesAsync(IReadOnlyCollection<Guid> mailboxIds, CancellationToken cancellationToken);

    /// <summary>One folder, or null.</summary>
    Task<MailboxFolder?> GetFolderAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Adds a mailbox.</summary>
    void Add(Mailbox mailbox);

    /// <summary>Adds a folder.</summary>
    void Add(MailboxFolder folder);

    /// <summary>Removes a mailbox.</summary>
    void Remove(Mailbox mailbox);

    /// <summary>Removes a folder.</summary>
    void Remove(MailboxFolder folder);
}

/// <summary>A mailbox to register (PRD CH1).</summary>
/// <param name="Name">A name for people.</param>
/// <param name="Host">The IMAP server.</param>
/// <param name="Port">The port; 993 is TLS from the start, any other port starts TLS with STARTTLS.</param>
/// <param name="UserName">The login name.</param>
/// <param name="Password">The password: a secret of the record, never returned.</param>
/// <param name="Folders">The folders to read; INBOX when none are named.</param>
public sealed record NewMailbox(string? Name, string? Host, int? Port, string? UserName, string? Password, IReadOnlyList<string>? Folders);

/// <summary>A change of a mailbox: a property that is null stays as it is.</summary>
/// <param name="Name">A new name.</param>
/// <param name="Host">A new server.</param>
/// <param name="Port">A new port.</param>
/// <param name="UserName">A new login name.</param>
/// <param name="Password">A new password.</param>
/// <param name="Folders">The whole list of folders to read after the change.</param>
/// <param name="Active">True turns a paused or failed mailbox on again; false pauses it.</param>
public sealed record MailboxChange(string? Name, string? Host, int? Port, string? UserName, string? Password, IReadOnlyList<string>? Folders, bool? Active);

/// <summary>Registers, changes and removes mailboxes (PRD CH1).</summary>
public sealed class MailboxService(
    IMailboxStore store,
    RecordSecret secrets,
    IUnitOfWork unit,
    IAuditTrail audit,
    IIdGenerator ids,
    TimeProvider time)
{
    private const string Module = "helpdesk";
    private const int MaxFolders = 20;
    private const int RemoveBatch = 200;

    /// <summary>The tenant's mailboxes.</summary>
    public Task<IReadOnlyList<Mailbox>> ListAsync(CancellationToken cancellationToken) => store.ListAsync(cancellationToken);

    /// <summary>One mailbox, or a not found error.</summary>
    public async Task<Mailbox> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await store.GetAsync(id, cancellationToken).ConfigureAwait(false) is { } mailbox ? mailbox : throw EolentException.NotFound();

    /// <summary>The folder names of each of the given mailboxes (one query for all of them).</summary>
    public Task<IReadOnlyDictionary<Guid, IReadOnlyList<string>>> FolderNamesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => store.GetFolderNamesAsync(ids, cancellationToken);

    /// <summary>Registers a mailbox.</summary>
    public async Task<Mailbox> CreateAsync(NewMailbox request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var problems = new List<ValidationItem>();
        var mailbox = new Mailbox { Id = ids.NewId(), CreatedAt = time.GetUtcNow(), Status = MailboxStatuses.Active };
        mailbox.UpdatedAt = mailbox.CreatedAt;
        Apply(mailbox, request.Name, request.Host, request.Port, request.UserName, problems);
        var password = CheckPassword(request.Password, required: true, problems);
        var folders = CheckFolders(request.Folders is { Count: > 0 } named ? named : ["INBOX"], problems);
        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }

        mailbox.ProtectedPassword = secrets.Protect(MailboxSecrets.Password, mailbox.Id, password!);
        mailbox.PasswordSetAt = mailbox.CreatedAt;
        store.Add(mailbox);
        foreach (var name in folders)
        {
            store.Add(new MailboxFolder { Id = ids.NewId(), MailboxId = mailbox.Id, Name = name });
        }

        audit.RecordAction(Module, "Mailbox", mailbox.Id.ToString(), "create");
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return mailbox;
    }

    /// <summary>
    /// Changes a mailbox. <paramref name="precondition"/> checks the caller's version inside the write transaction. A new server, login name or password takes the folders' positions away, so the next
    /// run starts from the end of each folder again.
    /// </summary>
    public Task<Mailbox> UpdateAsync(Guid id, MailboxChange change, Action<IVersioned> precondition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(precondition);
        return HelpdeskTransactions.RunAsync(unit, async token =>
        {
            var mailbox = await GetRequiredAsync(id, token).ConfigureAwait(false);
            precondition(mailbox);
            var problems = new List<ValidationItem>();
            var (host, port, user) = (mailbox.Host, mailbox.Port, mailbox.UserName);
            Apply(mailbox, change.Name ?? mailbox.Name, change.Host ?? mailbox.Host, change.Port ?? mailbox.Port, change.UserName ?? mailbox.UserName, problems);
            var reset = host != mailbox.Host || port != mailbox.Port || user != mailbox.UserName;
            var password = CheckPassword(change.Password, required: false, problems);
            var folders = change.Folders is null ? null : CheckFolders(change.Folders, problems);
            if (problems.Count > 0)
            {
                throw new EolentValidationException(problems);
            }

            if (password is not null)
            {
                mailbox.ProtectedPassword = secrets.Protect(MailboxSecrets.Password, mailbox.Id, password);
                mailbox.PasswordSetAt = time.GetUtcNow();
                reset = true;
            }

            var current = await store.GetFoldersAsync(id, token).ConfigureAwait(false);
            if (folders is not null)
            {
                foreach (var gone in current.Where(f => !folders.Contains(f.Name, StringComparer.Ordinal)))
                {
                    store.Remove(gone);
                }

                foreach (var name in folders.Where(n => !current.Any(f => f.Name == n)))
                {
                    store.Add(new MailboxFolder { Id = ids.NewId(), MailboxId = id, Name = name });
                }
            }

            if (reset)
            {
                foreach (var folder in current)
                {
                    folder.UidValidity = null;
                    folder.LastUid = null;
                }
            }

            if (change.Active is { } active)
            {
                if (active)
                {
                    mailbox.Status = MailboxStatuses.Active;
                    mailbox.FailureCount = 0;
                    mailbox.FailedAt = null;
                }
                else
                {
                    mailbox.Status = MailboxStatuses.Paused;
                }
            }
            else if (password is not null || reset)
            {
                // New connection details are a new chance: a failed mailbox is tried again.
                if (mailbox.Status == MailboxStatuses.Failed)
                {
                    mailbox.Status = MailboxStatuses.Active;
                }

                mailbox.FailureCount = 0;
                mailbox.FailedAt = null;
            }

            mailbox.UpdatedAt = time.GetUtcNow();
            audit.RecordAction(Module, "Mailbox", mailbox.Id.ToString(), "update");
            await unit.CommitAsync(token).ConfigureAwait(false);
            return mailbox;
        }, cancellationToken);
    }

    /// <summary>Removes a mailbox and its folders' positions. The tickets that came from it stay: they are tickets, not copies of mail.</summary>
    public async Task RemoveAsync(Guid id, CancellationToken cancellationToken)
    {
        var mailbox = await store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        foreach (var folder in await store.GetFoldersAsync(id, cancellationToken).ConfigureAwait(false))
        {
            store.Remove(folder);
        }

        store.Remove(mailbox);
        audit.RecordAction(Module, "Mailbox", id.ToString(), "remove");
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void Apply(Mailbox mailbox, string? name, string? host, int? port, string? userName, List<ValidationItem> problems)
    {
        var cleanName = HelpdeskText.Clean(name);
        if (cleanName is null || cleanName.Length > 100)
        {
            problems.Add(ValidationItem.Invalid("name"));
        }

        var cleanHost = HelpdeskText.Clean(host)?.ToLowerInvariant();
        if (cleanHost is null || cleanHost.Length > 255 || cleanHost.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '@' or '\\') || Uri.CheckHostName(cleanHost) == UriHostNameType.Unknown)
        {
            problems.Add(ValidationItem.Invalid("host"));
        }

        if (port is null or < 1 or > 65535)
        {
            problems.Add(ValidationItem.Invalid("port"));
        }

        var cleanUser = HelpdeskText.Clean(userName);
        if (cleanUser is null || cleanUser.Length > 255 || cleanUser.Any(static c => char.IsControl(c)))
        {
            problems.Add(ValidationItem.Invalid("userName"));
        }

        if (problems.Count == 0)
        {
            mailbox.Name = cleanName!;
            mailbox.Host = cleanHost!;
            mailbox.Port = port!.Value;
            mailbox.UserName = cleanUser!;
        }
    }

    private static string? CheckPassword(string? password, bool required, List<ValidationItem> problems)
    {
        if (password is null && !required)
        {
            return null;
        }

        if (string.IsNullOrEmpty(password) || password.Length > 500 || password.Any(static c => char.IsControl(c)))
        {
            problems.Add(ValidationItem.Invalid("password"));
            return null;
        }

        return password;
    }

    private static List<string> CheckFolders(IReadOnlyList<string> folders, List<ValidationItem> problems)
    {
        var clean = new List<string>();
        foreach (var folder in folders)
        {
            var name = HelpdeskText.Clean(folder);
            if (name is null || name.Length > 255 || name.Any(static c => char.IsControl(c)))
            {
                problems.Add(ValidationItem.Invalid("folders"));
                break;
            }

            // INBOX is case-insensitive in IMAP, so it is kept in one spelling: two folders with two positions would read its mail twice.
            if (name.Equals("INBOX", StringComparison.OrdinalIgnoreCase))
            {
                name = "INBOX";
            }

            if (!clean.Contains(name, StringComparer.Ordinal))
            {
                clean.Add(name);
            }
        }

        if (clean.Count is 0 or > MaxFolders)
        {
            problems.Add(ValidationItem.Invalid("folders"));
        }

        return clean;
    }
}

/// <summary>
/// Reads the tenant's mailboxes and logs what matches (PRD CH1): the job <c>Helpdesk.Mailboxes.Poll</c>. It reads, never writes to the server; the first run of a folder only takes the position at its end,
/// so mail that was there before is not read; after that the position moves with every logged message, in the same transaction, and a message it has seen (by its Message-Id) changes nothing. A
/// mailbox whose runs fail five times in a row is marked failed, with an audit entry and <c>helpdesk.mailbox.failed</c>; neither names a credential, an address or a server's answer.
/// </summary>
public sealed partial class MailboxPollService(
    IMailboxStore store,
    InboundMailHandler handler,
    IMailboxReader reader,
    RecordSecret secrets,
    IUnitOfWork unit,
    IAuditTrail audit,
    IOutbox outbox,
    TimeProvider time,
    ILogger<MailboxPollService> logger)
{
    /// <summary>The runs in a row that may fail before a mailbox is marked failed.</summary>
    public const int FailureLimit = 5;

    private const string Module = "helpdesk";
    private const int BatchSize = 50;
    private const int BatchesPerFolder = 4;

    // The job's own timeout is ten minutes; nothing new is started after this budget, so the run ends by itself and records what it did.
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(8);

    /// <summary>Reads up to <paramref name="maxMailboxes"/> mailboxes; returns how many messages were logged or skipped.</summary>
    public async Task<int> RunAsync(int maxMailboxes, CancellationToken cancellationToken)
    {
        var due = (await store.ListActiveAsync(maxMailboxes, cancellationToken).ConfigureAwait(false)).Select(static m => m.Id).ToList();
        var read = 0;
        var deadline = time.GetUtcNow() + Budget;
        foreach (var id in due)
        {
            if (time.GetUtcNow() >= deadline)
            {
                break;
            }

            read += await PollAsync(id, deadline, cancellationToken).ConfigureAwait(false);
        }

        return read;
    }

    private async Task<int> PollAsync(Guid id, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        var mailbox = await store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (mailbox is not { Status: MailboxStatuses.Active })
        {
            return 0;
        }

        var password = secrets.Reveal(MailboxSecrets.Password, id, mailbox.ProtectedPassword);
        var folders = (await store.GetFoldersAsync(id, cancellationToken).ConfigureAwait(false)).Select(static f => f.Id).ToList();
        var connection = password is null ? null : new MailboxConnection(mailbox.Host, mailbox.Port, mailbox.UserName, password);
        var count = 0;

        // One folder that cannot be read (renamed or removed on the server, say) is logged by type and skipped: the others are still read, and the mailbox counts as failed only when no folder could be read.
        var readable = 0;
        var attempted = 0;
        var handlingFailed = false;
#pragma warning disable CA1031 // A failure of one folder is counted and logged by type; the others are still read, and no server text is kept.
        foreach (var folderId in folders.Where(_ => connection is not null))
        {
            if (time.GetUtcNow() >= deadline)
            {
                break;
            }

            attempted++;
            try
            {
                count += await PollFolderAsync(connection!, id, folderId, deadline, cancellationToken).ConfigureAwait(false);
                readable++;
            }
            catch (ConcurrencyConflictException)
            {
                // The mailbox was changed or removed while it was read: this is no failure of the mailbox, and the next run starts from the saved position.
                return count;
            }
            catch (MessageFailedException exception)
            {
                // A message that fails to be handled stops its folder, and that counts against the mailbox even when another folder works: otherwise a stuck message would stall silently.
                handlingFailed = true;
                LogUnreadable(id, exception.InnerException?.GetType().Name ?? nameof(MessageFailedException));
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogUnreadable(id, exception.GetType().Name);
            }
        }
#pragma warning restore CA1031

        // Without a connection (the password cannot be revealed) or when every attempted folder failed, the run failed; a run the budget cut short counts as read, so it does not keep the first place.
        var ok = connection is not null && !handlingFailed && (attempted == 0 || readable > 0);

        if (attempted == 0 && folders.Count > 0 && connection is not null)
        {
            // The budget ran out before any folder was read: nothing was done, so the mailbox keeps its place in the queue.
            return count;
        }

        await RecordResultAsync(id, ok, cancellationToken).ConfigureAwait(false);
        return count;
    }

    private async Task<int> PollFolderAsync(MailboxConnection connection, Guid mailboxId, Guid folderId, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        var count = 0;
        for (var batch = 0; batch < BatchesPerFolder && time.GetUtcNow() < deadline; batch++)
        {
            var folder = await store.GetFolderAsync(folderId, cancellationToken).ConfigureAwait(false);
            if (folder is null)
            {
                return count;
            }

            var read = await reader.ReadAsync(connection, folder.Name, folder.UidValidity, folder.LastUid, BatchSize, cancellationToken).ConfigureAwait(false);
            if (read.Reset)
            {
                await Move(folderId, read.UidValidity, read.LastUid, null, mailboxId, cancellationToken).ConfigureAwait(false);
                return count;
            }

            var skipped = 0;
            foreach (var item in read.Items)
            {
                var message = item.Message is { } m && IsValid(m) ? m : null;
                skipped += message is null ? 1 : 0;
                bool moved;
                try
                {
                    moved = await Move(folderId, read.UidValidity, item.Uid, message, mailboxId, cancellationToken).ConfigureAwait(false);
                }
                catch (UniqueViolationException exception)
                {
                    // A race that the repeats of the unit of work did not settle: the folder stops here and the run counts as failed, as for any message that cannot be handled.
                    throw new MessageFailedException(exception);
                }

                if (!moved)
                {
                    // The mailbox was paused or removed while it was read: nothing was written, so asking again would read the same messages.
                    return count;
                }

                count++;
            }

            if (skipped > 0)
            {
                // Only a count: a message that has no sender or recipient, or is over the size limit, is not logged, and nothing of it is kept.
                LogSkipped(mailboxId, skipped);
            }

            if (!read.More)
            {
                break;
            }
        }

        return count;
    }

    // Logs the message (when there is one) and moves the folder's position in one transaction: a crash between the two cannot lose or repeat a message, and a repeat is harmless anyway.
    private Task<bool> Move(Guid folderId, long uidValidity, long lastUid, InboundMailMessage? message, Guid mailboxId, CancellationToken cancellationToken)
        => HelpdeskTransactions.RunAsync(unit, async token =>
        {
            // A mailbox that is being removed, or whose folder is gone, gets nothing more: the removal must not leave a message that belongs to a mailbox that no longer exists.
            var folder = await store.GetFolderAsync(folderId, token).ConfigureAwait(false);
            var mailbox = await store.GetAsync(mailboxId, token).ConfigureAwait(false);
            if (folder is null || mailbox is not { Status: MailboxStatuses.Active })
            {
                return false;
            }

            // The mailbox row is written too: its version is a concurrency token, so a removal that marks the mailbox at the same moment makes one of the two saves fail instead of both succeeding.
            mailbox.UpdatedAt = time.GetUtcNow();

            if (message is not null)
            {
                try
                {
                    await handler.HandleAsync(message, token).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // Anything but a race or a validation error is wrapped so that the poll can tell a stuck message from an unreadable folder; the type is logged, nothing of the message.
                catch (Exception exception) when (exception is not (EolentValidationException or ConcurrencyConflictException or UniqueViolationException or OperationCanceledException))
                {
                    throw new MessageFailedException(exception);
                }
#pragma warning restore CA1031
                catch (EolentValidationException)
                {
                    // A message the handler can never accept (a field that is too long, say) is skipped like one without a sender: the position moves past it, or it would stop every later message of the folder.
                    LogRejected(mailboxId);
                }
            }

            folder.UidValidity = uidValidity;
            folder.LastUid = lastUid;

            await unit.CommitAsync(token).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mailbox {MailboxId} could not be read ({Kind})")]
    private partial void LogUnreadable(Guid mailboxId, string kind);

    [LoggerMessage(Level = LogLevel.Information, Message = "Mailbox {MailboxId}: a message was rejected by the mail handler and skipped")]
    private partial void LogRejected(Guid mailboxId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Mailbox {MailboxId}: {Count} message(s) were skipped (no sender or recipient, or too large)")]
    private partial void LogSkipped(Guid mailboxId, int count);

    private static bool IsValid(InboundMailMessage message)
    {
        try
        {
            message.Validate();
            return true;
        }
        catch (EolentValidationException)
        {
            return false;
        }
    }

    private Task<int> RecordResultAsync(Guid id, bool ok, CancellationToken cancellationToken)
        => HelpdeskTransactions.RunAsync(unit, async token =>
        {
            var mailbox = await store.GetAsync(id, token).ConfigureAwait(false);
            if (mailbox is not { Status: MailboxStatuses.Active })
            {
                return 0;
            }

            var now = time.GetUtcNow();
            if (ok)
            {
                mailbox.FailureCount = 0;
                mailbox.LastPolledAt = now;
            }
            else
            {
                mailbox.FailureCount++;
                if (mailbox.FailureCount >= FailureLimit)
                {
                    mailbox.Status = MailboxStatuses.Failed;
                    mailbox.FailedAt = now;
                    audit.RecordAction(Module, "Mailbox", id.ToString(), "fail");
                    outbox.Publish(HelpdeskEvents.MailboxFailed, new MailboxFailedEventData(id), id.ToString());
                }
            }

            await unit.CommitAsync(token).ConfigureAwait(false);
            return 0;
        }, cancellationToken);
}

/// <summary>The job <c>Helpdesk.Mailboxes.Poll</c> (per tenant, every five minutes): reads the mailboxes and logs the mail that matches (PRD CH1).</summary>
public sealed class MailboxPollJob(MailboxPollService service) : Eolent.Kernel.Jobs.IJob
{
    /// <summary>The job's manifest name.</summary>
    public const string Name = "Helpdesk.Mailboxes.Poll";

    private const int MaxMailboxes = 20;

    /// <inheritdoc />
    public async Task RunAsync(Eolent.Kernel.Jobs.JobContext context, CancellationToken cancellationToken) => await service.RunAsync(MaxMailboxes, cancellationToken).ConfigureAwait(false);
}

/// <summary>A message could not be handled for a reason that may be transient (PRD CH1): its folder stops where it is and the run counts as failed. It carries the cause for the log by type only.</summary>
public sealed class MessageFailedException : Exception
{
    /// <summary>Wraps the cause.</summary>
    public MessageFailedException(Exception inner)
        : base("A message could not be handled.", inner)
    {
    }

    /// <summary>Not for use: the type needs the cause.</summary>
    public MessageFailedException()
        : base("A message could not be handled.")
    {
    }

    /// <summary>Not for use: the type needs the cause.</summary>
    public MessageFailedException(string message)
        : base(message)
    {
    }

    /// <summary>Not for use: the type needs the cause.</summary>
    public MessageFailedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
