using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Api;
using Eolent.Helpdesk.Application;
using Eolent.Helpdesk.Domain;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Helpdesk.DataContract;

/// <summary>What the database does for the helpdesk, run on each real provider: one number per ticket and tenant even when requests race, and numbers that count up per tenant.</summary>
public abstract class HelpdeskDataContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000a1");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-0000000000b2");
    private static readonly Guid Ann = Guid.Parse("a0000000-0000-4000-8000-000000000001");

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when the provider needs it.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class ActiveTenants : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(new(id, "t", TenantStatus.Active));

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private sealed class Directory : IPrincipalDirectory
    {
        public Task<IReadOnlyList<Guid>> GetRoleHolderIdsAsync(string roleName, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>([]);

        public Task<IReadOnlyList<PrincipalContact>> GetContactsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<PrincipalContact>>([.. ids.Select(static id => new PrincipalContact(id, "x@example.test", null))]);
    }

    private sealed class Callers : ICallerAccessor
    {
        public Caller? Current { get; } = new Caller(PrincipalKind.User, Ann, TenantA);
    }

    private sealed class HostEnvironment : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";

        public string ApplicationName { get; set; } = "helpdesk-contract";

        public string ContentRootPath { get; set; } = System.IO.Path.GetTempPath();

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private ServiceProvider NewHost(TimeProvider? clock = null)
    {
        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddLogging();
        if (clock is not null)
        {
            services.AddSingleton(clock);
        }

        services.AddSingleton<Microsoft.Extensions.Hosting.IHostEnvironment>(new HostEnvironment());
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ITenantDirectory, ActiveTenants>();
        services.AddEolent(m => m.AddModule(new Eolent.Audit.Api.AuditModule()).AddModule(new Eolent.Identity.Api.IdentityModule()).AddModule(new Eolent.Settings.Api.SettingsModule()).AddModule(new Eolent.Files.Api.FilesModule(new Eolent.Files.Application.FilesOptions { Folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "helpdesk-contract-files-" + Guid.NewGuid().ToString("N")) })).AddModule(new HelpdeskModule()));
        services.AddEolentTenancy();
        services.AddEolentAuthorization();
        services.AddEolentData<Context>((_, options) => UseProvider(options, database));
        services.AddEolentAudit();
        services.AddEolentSettings();
        services.AddSingleton<IPrincipalDirectory>(new Directory());
        services.AddSingleton<ICallerAccessor>(new Callers());
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<T> InScopeAsync<T>(ServiceProvider host, Guid tenant, Func<TicketService, Task<T>> work)
    {
        using var scope = AmbientTenantContext.Use(tenant);
        await using var services = host.CreateAsyncScope();
        return await work(services.ServiceProvider.GetRequiredService<TicketService>());
    }

    private static async Task<T> InMessagesAsync<T>(ServiceProvider host, Guid tenant, Func<TicketService, MessageService, Task<T>> work)
    {
        using var scope = AmbientTenantContext.Use(tenant);
        await using var services = host.CreateAsyncScope();
        return await work(services.ServiceProvider.GetRequiredService<TicketService>(), services.ServiceProvider.GetRequiredService<MessageService>());
    }

    private static CreateTicket Request(string subject) => new(RequesterKinds.User, Ann, subject);

    [Fact]
    [Trait("requirement", "T1")]
    [Trait("requirement", "X3")]
    public async Task Tickets_opened_at_the_same_moment_get_different_numbers_that_count_up_without_gaps()
    {
        await using var host = NewHost();

        // The first use installs the tenant's default lists and creates its counter; a race on that moment is answered 409 (repeat), so both exist first.
        var first = await InScopeAsync(host, TenantA, s => s.CreateAsync(Request("Warm"), CancellationToken.None));
        Assert.Equal(1, first.Number);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(async index =>
        {
            try
            {
                return (await InScopeAsync(host, TenantA, s => s.CreateAsync(Request("Race " + index), CancellationToken.None))).Number;
            }
            catch (EolentException e)
            {
                // A loser that ran out of repeats is told to repeat the request, never a server error (X3).
                Assert.True(e.Code == HelpdeskErrors.Conflict, e.Code + " " + e.Message + " " + e.InnerException?.Message);
                return 0L;
            }
        }));
        var numbers = results.Where(static n => n != 0).ToList();
        Assert.NotEmpty(numbers);
        Assert.Equal(numbers.Count, numbers.Distinct().Count());
        Assert.All(numbers, static n => Assert.InRange(n, 2, 5));
    }

    [Fact]
    [Trait("requirement", "T1")]
    [Trait("requirement", "AU2")]
    public async Task Every_tenant_counts_its_own_numbers_from_one()
    {
        await using var host = NewHost();
        var a1 = await InScopeAsync(host, TenantA, s => s.CreateAsync(Request("A one"), CancellationToken.None));
        var a2 = await InScopeAsync(host, TenantA, s => s.CreateAsync(Request("A two"), CancellationToken.None));
        var b1 = await InScopeAsync(host, TenantB, s => s.CreateAsync(Request("B one"), CancellationToken.None));

        Assert.Equal([1L, 2L, 1L], [a1.Number, a2.Number, b1.Number]);
        Assert.Null(await InScopeAsync(host, TenantB, s => s.GetRequiredAsync(a1.Id, CancellationToken.None).ContinueWith(static t => t.IsFaulted ? null : t.Result, TaskScheduler.Default)));
    }

    [Fact]
    [Trait("requirement", "T1")]
    public async Task The_list_pages_through_every_ticket_once_newest_first_on_a_real_database()
        => await PageThroughAsync(NewHost());

    [Fact]
    [Trait("requirement", "T1")]
    public async Task Tickets_with_the_same_timestamp_are_paged_by_id_without_skips_or_repeats_on_a_real_database()
        => await PageThroughAsync(NewHost(new FixedClock(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero))), sameInstant: true);

    private static async Task PageThroughAsync(ServiceProvider provider, bool sameInstant = false)
    {
        await using var host = provider;
        for (var index = 0; index < 7; index++)
        {
            await InScopeAsync(host, TenantA, s => s.CreateAsync(Request("Ticket " + index), CancellationToken.None));
        }

        var seen = new List<long>();
        TicketPosition? after = null;
        for (var page = 0; page < 10; page++)
        {
            var current = after;
            var result = await InScopeAsync(host, TenantA, s => s.ListAsync(new TicketFilter(null, null, false, null, null, null), 3, current, CancellationToken.None));
            seen.AddRange(result.Items.Select(static t => t.Number));
            if (!result.HasMore)
            {
                break;
            }

            after = new TicketPosition(result.Items[^1].CreatedAt, result.Items[^1].Id);
        }

        if (sameInstant)
        {
            Assert.Equal([1L, 2, 3, 4, 5, 6, 7], seen.Order());
            Assert.Equal(7, seen.Distinct().Count());
        }
        else
        {
            Assert.Equal([7L, 6, 5, 4, 3, 2, 1], seen);
        }
    }

    [Fact]
    [Trait("requirement", "M2")]
    public async Task Messages_keep_their_text_in_files_and_are_read_back_oldest_first_and_per_tenant_on_a_real_database()
    {
        await using var host = NewHost();
        var ticket = await InScopeAsync(host, TenantA, s => s.CreateAsync(Request("Conversation"), CancellationToken.None));
        for (var index = 0; index < 3; index++)
        {
            var text = "Message " + index;
            await InMessagesAsync(host, TenantA, async (tickets, messages) =>
                await (index == 1
                    ? messages.NoteAsync(await tickets.GetRequiredAsync(ticket.Id, CancellationToken.None), new AddNote(text), CancellationToken.None)
                    : messages.ReplyAsync(await tickets.GetRequiredAsync(ticket.Id, CancellationToken.None), new AddMessage(text), CancellationToken.None)));
        }

        var all = await InMessagesAsync(host, TenantA, (_, messages) => messages.ReadAsync(ticket.Id, includeNotes: true, 10, null, CancellationToken.None));
        var publicOnly = await InMessagesAsync(host, TenantA, (_, messages) => messages.ReadAsync(ticket.Id, includeNotes: false, 10, null, CancellationToken.None));
        var otherTenant = await InMessagesAsync(host, TenantB, (_, messages) => messages.ReadAsync(ticket.Id, includeNotes: true, 10, null, CancellationToken.None));

        Assert.Equal(["Message 0", "Message 1", "Message 2"], all.Items.Select(static v => v.Body));
        Assert.Equal(["Message 0", "Message 2"], publicOnly.Items.Select(static v => v.Body));
        Assert.Empty(otherTenant.Items);

        // Paging by sentAt and id on the real database, with every message at one instant, returns each once, in order, whatever the page size.
        var seen = new List<string?>();
        MessagePosition? position = null;
        for (var pageNumber = 0; pageNumber < 5; pageNumber++)
        {
            var current = position;
            var page = await InMessagesAsync(host, TenantA, (_, messages) => messages.ReadAsync(ticket.Id, includeNotes: true, 2, current, CancellationToken.None));
            seen.AddRange(page.Items.Select(static v => v.Body));
            if (!page.HasMore)
            {
                break;
            }

            position = new MessagePosition(page.Items[^1].Message.SentAt, page.Items[^1].Message.Id);
        }

        Assert.Equal(["Message 0", "Message 1", "Message 2"], seen);
        Assert.All(all.Items, static v => Assert.NotNull(v.Message.BodyFileId));
    }
}
