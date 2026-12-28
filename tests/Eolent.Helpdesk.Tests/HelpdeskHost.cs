using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Api;
using Eolent.Identity.Contracts;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Eolent.Helpdesk.Tests;

/// <summary>
/// The Helpdesk module in a real pipeline (tenancy, authentication, permissions, errors, the data layer on the in-memory provider): what the endpoints do over HTTP. The in-memory provider enforces no unique
/// index and has no transactions, so what the database enforces is tested on PostgreSQL and SQL Server in the data contract. People and roles are a fake directory..
/// </summary>
public sealed class HelpdeskHost : IAsyncDisposable
{
    public static readonly Guid Ann = Guid.Parse("a0000000-0000-4000-8000-000000000001");
    public static readonly Guid Bob = Guid.Parse("b0000000-0000-4000-8000-000000000002");
    public static readonly Guid Carol = Guid.Parse("c0000000-0000-4000-8000-000000000003");
    public static readonly Guid Ghost = Guid.Parse("9d000000-0000-4000-8000-00000000000d");
    public static readonly Guid Dora = Guid.Parse("d0000000-0000-4000-8000-000000000007");
    public static readonly Guid Eve = Guid.Parse("e0000000-0000-4000-8000-000000000008");
    public static readonly Guid Robot = Guid.Parse("f0000000-0000-4000-8000-000000000006");

    public const string InboundUser = "sender";
    public const string InboundSecret = "inbound-secret-for-tests";
    public const string Support = "support@helpdesk.example.test";

    private readonly string _keys = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "helpdesk-test-keys-" + Guid.NewGuid().ToString("N"));
    private readonly string _files = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "helpdesk-test-files-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplication _app;
    private readonly TestTokenIssuer _issuer = new();

    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class Tenants : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken)
            => Task.FromResult<TenantInfo?>(id == ConformanceFixture.TenantA ? new(id, "alpha", TenantStatus.Active) : null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private sealed class Registrations : IIncomingWebhookRegistrations
    {
        public Task<Guid?> FindTenantAsync(string endpoint, string segment, CancellationToken cancellationToken)
            => Task.FromResult<Guid?>(segment == "alpha" ? ConformanceFixture.TenantA : null);
    }

    /// <summary>The requester of an address is a lead with an id taken from the address; an address that starts with <c>nobody</c> is unknown (the default directory knows nobody).</summary>
    private sealed class Requesters : Eolent.Helpdesk.Application.IRequesterDirectory
    {
        public Task<Eolent.Helpdesk.Application.RequesterRef?> FindOrCreateAsync(string address, string? name, CancellationToken cancellationToken)
            => Task.FromResult(address.StartsWith("nobody", StringComparison.OrdinalIgnoreCase) ? null : new Eolent.Helpdesk.Application.RequesterRef("lead", LeadOf(address)));

        public Task<string?> AddressOfAsync(string kind, Guid id, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }

    /// <summary>The id the test directory gives to the lead of an address.</summary>
    public static Guid LeadOf(string address) => new(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(address.Trim().ToLowerInvariant())).AsSpan(0, 16));

    /// <summary>The mail sender of the test host: it keeps what was queued (a rolled-back unit of work is not modelled; the module queues after its own checks).</summary>
    public sealed class Outbox : Eolent.Kernel.Mail.IMailSender
    {
        private readonly List<Eolent.Kernel.Mail.MailMessage> _sent = [];

        /// <summary>False models an application without the mail module: nothing is queued.</summary>
        public bool Available { get; set; } = true;

        /// <summary>What was queued, oldest first.</summary>
        public IReadOnlyList<Eolent.Kernel.Mail.MailMessage> Sent { get { lock (_sent) { return [.. _sent]; } } }

        public Task<Eolent.Kernel.Mail.MailQueueResult> QueueAsync(Eolent.Kernel.Mail.MailMessage message, CancellationToken cancellationToken)
        {
            message.Validate();
            if (!Available)
            {
                return Task.FromResult(Eolent.Kernel.Mail.MailQueueResult.NotAvailable);
            }

            lock (_sent)
            {
                if (_sent.Any(m => m.Key == message.Key))
                {
                    return Task.FromResult(Eolent.Kernel.Mail.MailQueueResult.AlreadyQueued);
                }

                _sent.Add(message);
            }

            return Task.FromResult(Eolent.Kernel.Mail.MailQueueResult.Queued);
        }
    }

    /// <summary>A service-level provider for the tests: it answers with what <see cref="Answer"/> returns, and remembers what it was asked.</summary>
    public sealed class Level : Eolent.Helpdesk.Application.IServiceLevel
    {
        /// <summary>What to answer, or null for nothing.</summary>
        public Func<Eolent.Helpdesk.Domain.Ticket, string, Eolent.Helpdesk.Application.DueTimes?>? Answer { get; set; }

        /// <summary>The changes the provider was asked about, in order.</summary>
        public List<string> Asked { get; } = [];

        public Task<Eolent.Helpdesk.Application.DueTimes?> EvaluateAsync(Eolent.Helpdesk.Domain.Ticket ticket, string change, CancellationToken cancellationToken)
        {
            Asked.Add(change);
            return Task.FromResult(Answer?.Invoke(ticket, change));
        }
    }

    /// <summary>The provider registered in the host.</summary>
    public Level ServiceLevel { get; } = new();

    /// <summary>What the module queued as e-mail.</summary>
    public Outbox Mailed { get; } = new();

    /// <summary>The IMAP server of the tests: a folder of messages the mailbox job reads.</summary>
    public FakeImap Imap { get; } = new();

    /// <summary>The renderer the rules use for saved replies; set its Text to change what a template comes out as.</summary>
    public StubRenderer Renderer { get; } = new();

    private sealed class Directory : IPrincipalDirectory
    {
        public Task<IReadOnlyList<Guid>> GetRoleHolderIdsAsync(string roleName, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Guid>>([]);

        public Task<IReadOnlyList<PrincipalContact>> GetContactsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<PrincipalContact>>([.. ids.Where(static id => id != Ghost).Select(static id => new PrincipalContact(id, id.ToString("N")[..8] + "@example.test", null))]);
    }

    private sealed class NoTransformation : Microsoft.AspNetCore.Authentication.IClaimsTransformation
    {
        public Task<System.Security.Claims.ClaimsPrincipal> TransformAsync(System.Security.Claims.ClaimsPrincipal principal) => Task.FromResult(principal);
    }

    public HelpdeskHost()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddEolent(modules => modules
            .AddModule(new Eolent.Audit.Api.AuditModule())
            .AddModule(new Eolent.Identity.Api.IdentityModule())
            .AddModule(new Eolent.Settings.Api.SettingsModule())
            .AddModule(new Eolent.Files.Api.FilesModule(new Eolent.Files.Application.FilesOptions { Folder = _files }))
            .AddModule(new HelpdeskModule()));
        builder.Services.AddEolentTenancy();
        builder.Services.AddSingleton<ITenantDirectory>(new Tenants());
        builder.Services.AddEolentAuthorization();
        var grants = new InMemoryGrantStore();
        grants.Set(Ann, ConformanceFixture.TenantA, false, "Helpdesk.Tickets", "Helpdesk.Tickets.Read", "Helpdesk.Tickets.Create", "Helpdesk.Tickets.Update", "Helpdesk.Tickets.Reply", "Helpdesk.Tickets.Merge", "Helpdesk.Options", "Helpdesk.Options.Manage", "Helpdesk.Teams", "Helpdesk.Teams.Manage", "Helpdesk.Time.Manage", "Helpdesk.Articles", "Helpdesk.Articles.Manage", "Helpdesk.Replies.Manage", "Helpdesk.Rules.Manage", "Helpdesk.Views.Manage", "Helpdesk.Reports.Read", "Helpdesk.Erase", "Helpdesk.Mailboxes", "Helpdesk.Mailboxes.Manage");
        grants.Set(Bob, ConformanceFixture.TenantA, false, "Helpdesk.Tickets", "Helpdesk.Tickets.Read");
        grants.Set(Carol, ConformanceFixture.TenantA, false);
        grants.Set(Dora, ConformanceFixture.TenantA, false, "Helpdesk.Tickets", "Helpdesk.Tickets.Read", "Helpdesk.Tickets.Update");
        grants.Set(Eve, ConformanceFixture.TenantA, false, "Helpdesk.Requester");
        grants.Set(Robot, ConformanceFixture.TenantA, false, "Helpdesk.Tickets", "Helpdesk.Tickets.Create", "Helpdesk.Tickets.Update");
        builder.Services.AddSingleton<IGrantStore>(grants);
        builder.Services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
        builder.Services.AddEolentSettings();
        builder.Services.AddEolentDataProtection(new EolentDataProtectionOptions { ApplicationName = "helpdesk-tests", KeysPath = _keys });
        builder.Services.AddSingleton<IIncomingWebhookRegistrations>(new Registrations());
        builder.Services.AddSingleton<Eolent.Helpdesk.Application.IRequesterDirectory>(new Requesters());
        builder.Services.AddSingleton<Eolent.Helpdesk.Application.ITeamAssignment>(new Eolent.Helpdesk.Infrastructure.CrmTeamAssignment(new Eolent.Crm.Contracts.FakeCrmModuleClient("helpdesk")));
        builder.Services.AddSingleton<Eolent.Helpdesk.Application.ISavedReplyRenderer>(Renderer);
        builder.Services.AddSingleton<Eolent.Kernel.Mail.IMailSender>(Mailed);
        builder.Services.AddSingleton<Eolent.Helpdesk.Application.IMailboxReader>(Imap);
        builder.Services.AddSingleton<Eolent.Helpdesk.Application.IServiceLevel>(ServiceLevel);
        builder.Services.AddEolentListQueries();
        var database = Guid.NewGuid().ToString();
        builder.Services.AddEolentData<Context>((_, options) => options.UseInMemoryDatabase(database));
        builder.Services.AddEolentAudit();
        builder.Services.AddSingleton<IPrincipalDirectory>(new Directory());
        builder.Services.AddEolentTestAuthentication(_issuer);
        // The identity module maps tokens to principals in its database; here the principals are the test tokens themselves.
        builder.Services.Replace(ServiceDescriptor.Transient<Microsoft.AspNetCore.Authentication.IClaimsTransformation, NoTransformation>());
        _app = builder.Build();
        _app.UseEolentProblemDetails();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.UseEolentAuthenticationCheck();
        _app.UseEolentTenancy();
        _app.UseEolentAuthorization();
        _app.MapEolentHelpdesk();
        _app.MapEolentHelpdeskInboundMail(new NeutralInboundMailAdapter(), InboundUser);
        // Only the operations of this module are described: the other modules are hosted for their services, not their endpoints.
        _app.MapEolentOpenApi(options =>
        {
            options.Title = "Eolent Helpdesk";
            options.CheckManifests = false;
        });
        _app.StartAsync().GetAwaiter().GetResult();
    }

    /// <summary>Runs work with the services of the host in the test tenant.</summary>
    public async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        await using var scope = _app.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    /// <summary>A client with no credentials: the mail provider's.</summary>
    public HttpClient Anonymous() => _app.GetTestClient();

    /// <summary>Sets the inbound endpoint's secret for the tenant, as an administrator would.</summary>
    public Task SetInboundSecretAsync() => InScopeAsync(async sp =>
    {
        await sp.GetRequiredService<Eolent.Kernel.Settings.ISettings>().SetAsync(Eolent.Helpdesk.Application.HelpdeskMailSettings.InboundSecret, Eolent.Kernel.Settings.SettingLevel.Tenant, InboundSecret, new Eolent.Kernel.Settings.SettingContext(ConformanceFixture.TenantA));
        return 0;
    });

    /// <summary>Hands a message to the module's handler and commits, as the incoming-webhook helper does.</summary>
    public Task ReceiveAsync(Eolent.Kernel.Mail.InboundMailMessage message) => InScopeAsync(async sp =>
    {
        foreach (var handler in sp.GetServices<Eolent.Kernel.Mail.IInboundMailHandler>())
        {
            await handler.HandleAsync(message, CancellationToken.None);
        }

        await sp.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None);
        return 0;
    });

    public Task<int> RunMailboxPollAsync() => InScopeAsync(sp => sp.GetRequiredService<Eolent.Helpdesk.Application.MailboxPollService>().RunAsync(20, CancellationToken.None));

    public Task<(string Status, int Failures, long? LastUid, long? Validity)> MailboxStateAsync(Guid id, string folder) => InScopeAsync(async sp =>
    {
        var store = sp.GetRequiredService<Eolent.Helpdesk.Application.IMailboxStore>();
        var mailbox = (await store.GetAsync(id, CancellationToken.None))!;
        var f = (await store.GetFoldersAsync(id, CancellationToken.None)).Single(x => x.Name == folder);
        return (mailbox.Status, mailbox.FailureCount, f.LastUid, f.UidValidity);
    });

    public Task<string> StoredPasswordAsync(Guid id) => InScopeAsync(async sp => (await sp.GetRequiredService<Eolent.Helpdesk.Application.IMailboxStore>().GetAsync(id, CancellationToken.None))!.ProtectedPassword);

    public Task<int> FolderCountAsync(Guid id) => InScopeAsync(async sp => (await sp.GetRequiredService<Eolent.Helpdesk.Application.IMailboxStore>().GetFoldersAsync(id, CancellationToken.None)).Count);

    /// <summary>Every message the outbox holds (events and audit entries) as JSON text.</summary>
    public Task<IReadOnlyList<(string Type, string Json)>> OutboxAsync() => InScopeAsync(async sp =>
    {
        var due = await sp.GetRequiredService<Eolent.Kernel.Outbox.IOutboxStore>().GetDueAsync(5000, DateTimeOffset.UtcNow.AddDays(1), CancellationToken.None);
        return (IReadOnlyList<(string, string)>)[.. due.Select(static m => (m.Type, m.Json))];
    });

    public HttpClient Client(Guid subject, Guid? onBehalfOf = null)
    {
        var client = _app.GetTestClient();
        var principal = onBehalfOf is { } user
            ? new TestPrincipal("test", subject, ConformanceFixture.TenantA, user)
            : new TestPrincipal("test", subject, ConformanceFixture.TenantA);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.Issue(principal));
        return client;
    }

    public static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _issuer.Dispose();
        if (System.IO.Directory.Exists(_keys))
        {
            System.IO.Directory.Delete(_keys, recursive: true);
        }

        if (System.IO.Directory.Exists(_files))
        {
            System.IO.Directory.Delete(_files, recursive: true);
        }
    }
}

/// <summary>Fills any template with a fixed text that names the ticket's number, so a test can see what a rule sent.</summary>
public sealed class StubRenderer : Eolent.Helpdesk.Application.ISavedReplyRenderer
{
    /// <summary>The text every template comes out as; null gives "Thanks, we got ticket N".</summary>
    public string? Text { get; set; }

    public Task<Eolent.Helpdesk.Application.RenderedReply?> RenderAsync(Guid templateId, Eolent.Helpdesk.Domain.Ticket ticket, CancellationToken cancellationToken)
        => Task.FromResult<Eolent.Helpdesk.Application.RenderedReply?>(new Eolent.Helpdesk.Application.RenderedReply(Text ?? "Thanks, we got ticket " + ticket.Number));
}

/// <summary>An IMAP server of the tests (the port the mailbox job reads through): folders of numbered messages. It can only be read.</summary>
public sealed class FakeImap : Eolent.Helpdesk.Application.IMailboxReader
{
    private readonly Dictionary<string, (long Validity, List<(long Uid, Eolent.Kernel.Mail.InboundMailMessage? Message)> Messages)> _folders = [];
    private long _next = 1;

    /// <summary>When set, every read fails as a broken connection would.</summary>
    public bool Fail { get; set; }

    /// <summary>When set, reads of this folder fail (it was renamed or removed on the server), the others work.</summary>
    public string? BrokenFolder { get; set; }

    /// <summary>The password of the last read; the tests compare it with the one they registered.</summary>
    public string? LastPassword { get; private set; }

    /// <summary>The server and the folder of every read.</summary>
    public List<(string Host, int Port, string User, string Folder)> Reads { get; } = [];

    public void AddFolder(string name, long validity = 1) => _folders[name] = (validity, []);

    public long Add(string folder, Eolent.Kernel.Mail.InboundMailMessage? message)
    {
        var uid = _next++;
        _folders[folder].Messages.Add((uid, message));
        return uid;
    }

    public void ChangeValidity(string folder, long validity) => _folders[folder] = (validity, _folders[folder].Messages);

    public Task<Eolent.Helpdesk.Application.MailboxRead> ReadAsync(Eolent.Helpdesk.Application.MailboxConnection connection, string folder, long? knownUidValidity, long? afterUid, int max, CancellationToken cancellationToken)
    {
        Reads.Add((connection.Host, connection.Port, connection.UserName, folder));
        LastPassword = connection.Password;
        if (Fail || folder == BrokenFolder)
        {
            throw new System.IO.IOException("The server is down.");
        }

        var (validity, messages) = _folders[folder];
        var end = messages.Count == 0 ? 0 : messages.Max(static m => m.Uid);
        if (knownUidValidity != validity || afterUid is null)
        {
            return Task.FromResult(new Eolent.Helpdesk.Application.MailboxRead(validity, end, Reset: true, [], More: false));
        }

        var found = messages.Where(m => m.Uid > afterUid.Value).OrderBy(static m => m.Uid).ToList();
        var items = found.Take(max).Select(static m => new Eolent.Helpdesk.Application.MailboxItem(m.Uid, m.Message)).ToList();
        return Task.FromResult(new Eolent.Helpdesk.Application.MailboxRead(validity, items.Count > 0 ? items[^1].Uid : afterUid.Value, Reset: false, items, found.Count > max));
    }
}
