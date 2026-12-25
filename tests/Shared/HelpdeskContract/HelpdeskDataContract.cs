using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Helpdesk.Api;
using Eolent.Helpdesk.Application;
using Eolent.Helpdesk.Domain;
using Eolent.Helpdesk.Infrastructure;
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

    private sealed class Requesters : IRequesterDirectory
    {
        public Task<RequesterRef?> FindOrCreateAsync(string address, string? name, CancellationToken cancellationToken) => Task.FromResult<RequesterRef?>(new RequesterRef(RequesterKinds.Lead, Guid.Parse("11111111-0000-4000-8000-0000000000aa")));

        public Task<string?> AddressOfAsync(string kind, Guid id, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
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
        services.AddSingleton<IRequesterDirectory>(new Requesters());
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

    private static async Task<T> InMailAsync<T>(ServiceProvider host, Guid tenant, Func<IServiceProvider, Task<T>> work)
    {
        using var scope = AmbientTenantContext.Use(tenant);
        await using var services = host.CreateAsyncScope();
        return await work(services.ServiceProvider);
    }

    private static Eolent.Kernel.Mail.InboundMailMessage Mail(string id, string to = "support@helpdesk.example.test")
        => new(id, new Eolent.Kernel.Mail.InboundMailAddress("who@example.test"), [new Eolent.Kernel.Mail.InboundMailAddress(to)], "Help", DateTimeOffset.UtcNow, [], null, null, null, "Please help", null);

    private static async Task DeliverAsync(ServiceProvider host, Guid tenant, Eolent.Kernel.Mail.InboundMailMessage message)
        => await InMailAsync(host, tenant, async sp =>
        {
            foreach (var handler in sp.GetServices<Eolent.Kernel.Mail.IInboundMailHandler>())
            {
                await handler.HandleAsync(message, CancellationToken.None);
            }

            await sp.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None);
            return 0;
        });

    [Fact]
    [Trait("requirement", "X2")]
    [Trait("requirement", "CH1")]
    public async Task A_mail_delivered_at_the_same_moment_more_than_once_is_stored_once_and_belongs_to_its_tenant()
    {
        await using var host = NewHost();
        await InMailAsync(host, TenantA, async sp => await sp.GetRequiredService<ChannelService>().AddSupportAddressAsync(new AddSupportAddress("support@helpdesk.example.test"), CancellationToken.None));
        await InMailAsync(host, TenantB, async sp => await sp.GetRequiredService<ChannelService>().AddSupportAddressAsync(new AddSupportAddress("support@helpdesk.example.test"), CancellationToken.None));
        // The first use installs the tenant's counter, as in the number race above.
        await DeliverAsync(host, TenantA, Mail("<warm@x>"));

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            try
            {
                await DeliverAsync(host, TenantA, Mail("<same@x>"));
                return true;
            }
            catch (Exception e) when (e is EolentException or Eolent.Kernel.Persistence.UniqueViolationException or DbUpdateException)
            {
                // The loser of the race hits the unique index on the message id (or on the ticket number) and is rolled back: the provider repeats the delivery.
                return false;
            }
        }));

        Assert.Contains(true, outcomes);
        var counts = await InMailAsync(host, TenantA, async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            return (Messages: await context.Set<TicketMessage>().CountAsync(m => m.MessageId == "<same@x>"), Tickets: await context.Set<Ticket>().CountAsync());
        });
        Assert.Equal(1, counts.Messages);
        Assert.Equal(2, counts.Tickets);

        // The same message id in another tenant is a different message, and a tenant sees nothing of the other's mail.
        await DeliverAsync(host, TenantB, Mail("<same@x>"));
        var other = await InMailAsync(host, TenantB, async sp => await sp.GetRequiredService<EolentDbContext>().Set<TicketMessage>().CountAsync());
        Assert.Equal(1, other);
    }

    [Fact]
    [Trait("requirement", "T5")]
    public async Task The_same_link_cannot_be_stored_twice_for_a_ticket_but_may_be_in_another_tenant()
    {
        await using var host = NewHost();
        var ticket = Guid.NewGuid();
        Task AddAsync(Guid tenant) => InMailAsync(host, tenant, async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            context.Set<TicketLink>().Add(new TicketLink { Id = Guid.NewGuid(), TicketId = ticket, Kind = LinkKinds.Record, Module = "crm", EntityType = "Deal", EntityId = "d-1", TargetKey = Eolent.Helpdesk.Application.LinkService.RecordKey(ticket, "crm", "Deal", "d-1"), CreatedAt = DateTimeOffset.UtcNow });
            await context.SaveChangesAsync();
            return 0;
        });

        await AddAsync(TenantA);
        await Assert.ThrowsAnyAsync<Eolent.Kernel.Persistence.UniqueViolationException>(() => AddAsync(TenantA));
        await AddAsync(TenantB);
    }

    [Fact]
    [Trait("requirement", "TM1")]
    public async Task A_team_name_is_unique_per_tenant_and_a_member_joins_a_team_once()
    {
        await using var host = NewHost();
        var team = Guid.NewGuid();
        var user = Guid.NewGuid();
        Task AddAsync(Guid tenant, Guid id, string key, bool member) => InMailAsync(host, tenant, async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            context.Set<Team>().Add(new Team { Id = id, Name = key, NameKey = key, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            if (member)
            {
                context.Set<TeamMember>().Add(new TeamMember { Id = Guid.NewGuid(), TeamId = id, UserId = user, AddedAt = DateTimeOffset.UtcNow });
                context.Set<TeamMember>().Add(new TeamMember { Id = Guid.NewGuid(), TeamId = id, UserId = user, AddedAt = DateTimeOffset.UtcNow });
            }

            await context.SaveChangesAsync();
            return 0;
        });

        await AddAsync(TenantA, team, "billing", false);
        await Assert.ThrowsAnyAsync<Eolent.Kernel.Persistence.UniqueViolationException>(() => AddAsync(TenantA, Guid.NewGuid(), "billing", false));
        await AddAsync(TenantB, Guid.NewGuid(), "billing", false);
        await Assert.ThrowsAnyAsync<Eolent.Kernel.Persistence.UniqueViolationException>(() => AddAsync(TenantA, Guid.NewGuid(), "support", true));
    }

    [Fact]
    [Trait("requirement", "KB1")]
    public async Task An_article_slug_is_unique_per_tenant_and_language()
    {
        await using var host = NewHost();
        Task AddAsync(Guid tenant, string language, string slug) => InMailAsync(host, tenant, async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            context.Set<Article>().Add(new Article { Id = Guid.NewGuid(), CategoryId = Guid.NewGuid(), Slug = slug, Language = language, Title = "T", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await context.SaveChangesAsync();
            return 0;
        });

        await AddAsync(TenantA, "en", "reset-password");
        await Assert.ThrowsAnyAsync<Eolent.Kernel.Persistence.UniqueViolationException>(() => AddAsync(TenantA, "en", "reset-password"));
        await AddAsync(TenantA, "cs", "reset-password");
        await AddAsync(TenantB, "en", "reset-password");
    }

    [Fact]
    [Trait("requirement", "KB4")]
    public async Task Article_counters_count_every_reader_and_leave_the_version_alone_and_candidates_match_any_word()
    {
        await using var host = NewHost();
        var id = Guid.NewGuid();
        await InMailAsync(host, TenantA, async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            context.Set<Article>().Add(new Article { Id = id, CategoryId = Guid.NewGuid(), Slug = "jams", Language = "en", State = ArticleStates.Published, Title = "Jams", PublishedTitle = "Jams", SearchText = "jams the printer paper jam", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            context.Set<Article>().Add(new Article { Id = Guid.NewGuid(), CategoryId = Guid.NewGuid(), Slug = "draft", Language = "en", State = ArticleStates.Draft, Title = "Draft", SearchText = null, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await context.SaveChangesAsync();
            return 0;
        });
        var before = await InMailAsync(host, TenantA, async sp => (await sp.GetRequiredService<EolentDbContext>().Set<Article>().AsNoTracking().SingleAsync(a => a.Id == id)).Version);

        await Task.WhenAll(Enumerable.Range(0, 6).Select(i => InMailAsync(host, TenantA, async sp =>
        {
            var store = new EfArticleStore(sp.GetRequiredService<EolentDbContext>());
            await store.CountAsync(id, i % 2 == 0 ? ArticleCounter.Views : ArticleCounter.HelpfulYes, CancellationToken.None);
            return 0;
        })));
        await InMailAsync(host, TenantA, async sp =>
        {
            await new EfArticleStore(sp.GetRequiredService<EolentDbContext>()).CountAsync(id, ArticleCounter.HelpfulNo, CancellationToken.None);
            return 0;
        });

        var article = await InMailAsync(host, TenantA, async sp => await sp.GetRequiredService<EolentDbContext>().Set<Article>().AsNoTracking().SingleAsync(a => a.Id == id));
        Assert.Equal((3, 3, 1), (article.Views, article.HelpfulYes, article.HelpfulNo));
        Assert.Equal(before, article.Version);

        var found = await InMailAsync(host, TenantA, async sp => await new EfArticleStore(sp.GetRequiredService<EolentDbContext>()).FindCandidatesAsync(null, ["banana", "paper"], 1, null, 10, CancellationToken.None));
        Assert.Equal(id, Assert.Single(found).Id);
        Assert.Empty(await InMailAsync(host, TenantA, async sp => await new EfArticleStore(sp.GetRequiredService<EolentDbContext>()).FindCandidatesAsync(null, ["banana", "paper"], 2, null, 10, CancellationToken.None)));
        Assert.Equal(id, Assert.Single(await InMailAsync(host, TenantA, async sp => await new EfArticleStore(sp.GetRequiredService<EolentDbContext>()).FindCandidatesAsync(null, ["jam", "paper"], 2, null, 1, CancellationToken.None))).Id);
        Assert.Empty(await InMailAsync(host, TenantB, async sp => await new EfArticleStore(sp.GetRequiredService<EolentDbContext>()).FindCandidatesAsync(null, ["paper"], 1, null, 10, CancellationToken.None)));
    }

    [Fact]
    [Trait("requirement", "SR1")]
    public async Task A_saved_reply_name_is_unique_within_its_scope_the_same_on_both_databases()
    {
        await using var host = NewHost();
        var team = Guid.NewGuid();
        Task AddAsync(Guid tenant, Guid? teamId, string name) => InMailAsync(host, tenant, async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            context.Set<SavedReply>().Add(new SavedReply { Id = Guid.NewGuid(), Name = name, NameKey = name.ToLowerInvariant(), TeamId = teamId, ScopeKey = teamId is { } t ? t.ToString("N") : SavedReply.EveryoneScope, CrmTemplateId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await context.SaveChangesAsync();
            return 0;
        });

        await AddAsync(TenantA, null, "thanks");
        await Assert.ThrowsAnyAsync<Eolent.Kernel.Persistence.UniqueViolationException>(() => AddAsync(TenantA, null, "thanks"));
        await AddAsync(TenantA, team, "thanks");
        await Assert.ThrowsAnyAsync<Eolent.Kernel.Persistence.UniqueViolationException>(() => AddAsync(TenantA, team, "thanks"));
        await AddAsync(TenantB, null, "thanks");
    }

    [Fact]
    [Trait("requirement", "T4")]
    public async Task A_tag_is_unique_per_ticket_and_tenant()
    {
        await using var host = NewHost();
        var ticket = Guid.NewGuid();
        Task AddAsync(Guid tenant, Guid ticketId, string key) => InMailAsync(host, tenant, async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            context.Set<TicketTag>().Add(new TicketTag { Id = Guid.NewGuid(), TicketId = ticketId, Label = key, LabelKey = key, CreatedAt = DateTimeOffset.UtcNow });
            await context.SaveChangesAsync();
            return 0;
        });

        await AddAsync(TenantA, ticket, "vip");
        await Assert.ThrowsAnyAsync<Eolent.Kernel.Persistence.UniqueViolationException>(() => AddAsync(TenantA, ticket, "vip"));
        await AddAsync(TenantA, ticket, "other");
        await AddAsync(TenantA, Guid.NewGuid(), "vip");
        await AddAsync(TenantB, ticket, "vip");
    }

    [Fact]
    [Trait("requirement", "TR1")]
    public async Task A_trigger_name_is_unique_per_tenant_and_the_longest_condition_and_actions_fit()
    {
        await using var host = NewHost();
        Task AddAsync(Guid tenant, string key) => InMailAsync(host, tenant, async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            context.Set<Trigger>().Add(new Trigger { Id = Guid.NewGuid(), Name = key, NameKey = key, Event = TriggerEvents.Created, Condition = new string('c', 2000), Actions = new string('a', 4000), CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await context.SaveChangesAsync();
            return 0;
        });

        await AddAsync(TenantA, "raise");
        await Assert.ThrowsAnyAsync<Eolent.Kernel.Persistence.UniqueViolationException>(() => AddAsync(TenantA, "raise"));
        await AddAsync(TenantB, "raise");
    }

    [Fact]
    [Trait("requirement", "TR3")]
    public async Task The_candidates_of_a_time_rule_are_found_in_the_database_without_those_it_fired_for()
    {
        await using var host = NewHost();
        var now = DateTimeOffset.UtcNow;
        var trigger = Guid.NewGuid();
        Ticket Make(long number, string status, Action<Ticket>? set = null)
        {
            var t = new Ticket { Id = Guid.NewGuid(), Number = number, Subject = "s", RequesterKind = "person", RequesterId = Guid.NewGuid(), Status = status, Token = "tok" + number, Channel = "api", CreatedAt = now, UpdatedAt = now, LastMessageAt = now };
            set?.Invoke(t);
            return t;
        }

        var waiting = Make(1, "waitingForRequester", static t => t.StatusChangedAt = DateTimeOffset.UtcNow.AddDays(-3));
        var waitingOldRow = Make(2, "waitingForRequester", static t => t.UpdatedAt = DateTimeOffset.UtcNow.AddDays(-3));
        var waitingNew = Make(3, "waitingForRequester", static t => t.StatusChangedAt = DateTimeOffset.UtcNow.AddHours(-1));
        var solved = Make(4, "solved", static t => t.SolvedAt = DateTimeOffset.UtcNow.AddDays(-3));
        var near = Make(5, "open", static t => t.ResolutionDueAt = DateTimeOffset.UtcNow.AddHours(2));
        var answered = Make(6, "open", static t =>
        {
            t.FirstResponseDueAt = DateTimeOffset.UtcNow.AddHours(2);
            t.FirstRespondedAt = DateTimeOffset.UtcNow;
        });
        var firstDue = Make(7, "new", static t => t.FirstResponseDueAt = DateTimeOffset.UtcNow.AddHours(2));
        var far = Make(9, "open", static t => t.ResolutionDueAt = DateTimeOffset.UtcNow.AddDays(90));
        var fired = Make(8, "waitingForRequester", static t => t.StatusChangedAt = DateTimeOffset.UtcNow.AddDays(-3));
        await InMailAsync(host, TenantA, async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            context.Set<Ticket>().AddRange(waiting, waitingOldRow, waitingNew, solved, near, answered, firstDue, fired, far);
            context.Set<TriggerFiring>().Add(new TriggerFiring { Id = Guid.NewGuid(), TriggerId = trigger, TicketId = fired.Id, FiringKey = "time", FiredAt = now });
            await context.SaveChangesAsync();
            return 0;
        });

        async Task<string> FindAsync(TriggerCondition condition) => await InMailAsync<string>(host, TenantA, async sp
            => string.Join(',', (await new EfTicketStore(sp.GetRequiredService<EolentDbContext>()).FindForTimeRuleAsync(trigger, new TimeRuleCandidates(condition, DateTimeOffset.UtcNow), null, 50, CancellationToken.None)).Select(static t => t.Number).Order()));

        Assert.Equal("1,2", await FindAsync(new TriggerCondition(Time: new TimeCondition(TimeKinds.Waiting, Days: 1))));
        Assert.Equal("4", await FindAsync(new TriggerCondition(Time: new TimeCondition(TimeKinds.Solved, Days: 1))));
        Assert.Equal("5,9", await FindAsync(new TriggerCondition(Time: new TimeCondition(TimeKinds.BeforeDue, "resolution", 4))));
        Assert.Equal("7", await FindAsync(new TriggerCondition(Time: new TimeCondition(TimeKinds.BeforeDue, "firstResponse", 4))));
        Assert.Equal("1,2", await FindAsync(new TriggerCondition(Priority: ["normal"], Channel: ["api"], Assigned: false, Time: new TimeCondition(TimeKinds.Waiting, Days: 1))));
        Assert.Equal(string.Empty, await FindAsync(new TriggerCondition(Priority: ["high"], Time: new TimeCondition(TimeKinds.Waiting, Days: 1))));
        Assert.Equal(string.Empty, await FindAsync(new TriggerCondition(Category: ["question"], Time: new TimeCondition(TimeKinds.Waiting, Days: 1))));
        Assert.Equal(string.Empty, await FindAsync(new TriggerCondition(TeamId: [Guid.NewGuid()], Time: new TimeCondition(TimeKinds.Waiting, Days: 1))));

        // T2: the solved tickets the close step finds (the solved time, else the status time, else the last change).
        Assert.Equal("4", await InMailAsync<string>(host, TenantA, async sp
            => string.Join(',', (await new EfTicketStore(sp.GetRequiredService<EolentDbContext>()).FindSolvedBeforeAsync(DateTimeOffset.UtcNow.AddDays(-1), null, 50, CancellationToken.None)).Select(static t => t.Number).Order())));
        Assert.Equal(string.Empty, await InMailAsync<string>(host, TenantA, async sp
            => string.Join(',', (await new EfTicketStore(sp.GetRequiredService<EolentDbContext>()).FindSolvedBeforeAsync(DateTimeOffset.UtcNow.AddDays(-5), null, 50, CancellationToken.None)).Select(static t => t.Number))));
    }

    [Fact]
    [Trait("requirement", "TR2")]
    public async Task A_trigger_fires_once_per_ticket_and_key()
    {
        await using var host = NewHost();
        var trigger = Guid.NewGuid();
        var ticket = Guid.NewGuid();
        Task AddAsync(Guid tenant, Guid triggerId, Guid ticketId, string key) => InMailAsync(host, tenant, async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            context.Set<TriggerFiring>().Add(new TriggerFiring { Id = Guid.NewGuid(), TriggerId = triggerId, TicketId = ticketId, FiringKey = key, FiredAt = DateTimeOffset.UtcNow });
            await context.SaveChangesAsync();
            return 0;
        });

        await AddAsync(TenantA, trigger, ticket, "created");
        await Assert.ThrowsAnyAsync<Eolent.Kernel.Persistence.UniqueViolationException>(() => AddAsync(TenantA, trigger, ticket, "created"));
        await AddAsync(TenantA, trigger, ticket, "created:1");
        await AddAsync(TenantA, Guid.NewGuid(), ticket, "created");
        await AddAsync(TenantB, trigger, ticket, "created");
        Assert.True(await InMailAsync(host, TenantA, async sp => await new EfTriggerStore(sp.GetRequiredService<EolentDbContext>()).FiringExistsAsync(trigger, ticket, "created", CancellationToken.None)));
        Assert.False(await InMailAsync(host, TenantA, async sp => await new EfTriggerStore(sp.GetRequiredService<EolentDbContext>()).FiringExistsAsync(trigger, ticket, "other", CancellationToken.None)));
    }

    [Fact]
    [Trait("requirement", "AS1")]
    public async Task A_view_name_is_unique_per_tenant_and_the_list_filters_of_a_view_run_in_the_database()
    {
        await using var host = NewHost();
        Task AddViewAsync(Guid tenant) => InMailAsync(host, tenant, async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            context.Set<TicketView>().Add(new TicketView { Id = Guid.NewGuid(), Name = "Urgent", NameKey = "urgent", Filter = "{}", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await context.SaveChangesAsync();
            return 0;
        });

        await AddViewAsync(TenantA);
        await Assert.ThrowsAnyAsync<Eolent.Kernel.Persistence.UniqueViolationException>(() => AddViewAsync(TenantA));
        await AddViewAsync(TenantB);

        var now = DateTimeOffset.UtcNow;
        var team = Guid.NewGuid();
        Ticket Make(long number, string status, string priority, string? category, Guid? teamId) => new() { Id = Guid.NewGuid(), Number = number, Subject = "s", RequesterKind = "person", RequesterId = Guid.NewGuid(), Status = status, Priority = priority, Category = category, TeamId = teamId, Token = "view" + number, Channel = "api", CreatedAt = now, UpdatedAt = now, LastMessageAt = now };
        await InMailAsync(host, TenantA, async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            context.Set<Ticket>().AddRange(Make(1, "open", "urgent", "problem", team), Make(2, "waitingForRequester", "normal", null, team), Make(3, "solved", "urgent", "problem", null), Make(4, "open", "high", "question", Guid.NewGuid()));
            await context.SaveChangesAsync();
            return 0;
        });

        async Task<string> FindAsync(TicketFilter filter) => await InMailAsync<string>(host, TenantA, async sp
            => string.Join(',', (await new EfTicketStore(sp.GetRequiredService<EolentDbContext>()).ListAsync(filter, 50, null, CancellationToken.None)).Items.Select(static t => t.Number).Order()));

        var none = new TicketFilter(null, null, false, null, null, null);
        Assert.Equal("1,2,3,4", await FindAsync(none));
        Assert.Equal("1,3", await FindAsync(none with { Statuses = ["open", "solved"], Priorities = ["urgent"] }));
        Assert.Equal("1,2", await FindAsync(none with { TeamIds = [team] }));
        Assert.Equal(string.Empty, await FindAsync(none with { TeamIds = [] }));
        Assert.Equal("1,3,4", await FindAsync(none with { Categories = ["problem", "question"] }));
    }

    [Fact]
    [Trait("requirement", "Q1")]
    [Trait("requirement", "Q2")]
    [Trait("requirement", "Q3")]
    [Trait("requirement", "Q6")]
    [Trait("requirement", "Q7")]
    [Trait("requirement", "D1")]
    public async Task The_reports_filter_and_count_in_the_database_and_leave_out_spam_merged_and_other_tenants()
    {
        await using var host = NewHost();
        var team = Guid.NewGuid();
        var day = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
        var now = DateTimeOffset.UtcNow;
        Ticket Make(long number, string channel, Guid? teamId, DateTimeOffset? solved = null, bool spam = false, Guid? mergedInto = null, DateTimeOffset? resolutionDue = null)
            => new() { Id = Guid.NewGuid(), Number = number, Subject = "s", RequesterKind = "person", RequesterId = Guid.NewGuid(), Status = solved is null ? "open" : "solved", TeamId = teamId, Token = "rep" + number, Channel = channel, CreatedAt = day, SolvedAt = solved, Spam = spam, MergedIntoId = mergedInto, ResolutionDueAt = resolutionDue, UpdatedAt = now, LastMessageAt = now };
        var old = Make(6, "email", null);
        old.CreatedAt = day.AddDays(-30);
        old.Status = "closed";
        old.ClosedAt = day.AddDays(-25);
        var tickets = new[] { Make(1, "email", team, day.AddDays(1)), Make(2, "api", team, resolutionDue: day.AddDays(2)), Make(3, "email", null), Make(4, "email", team, spam: true), Make(5, "email", team, mergedInto: Guid.NewGuid()), old };
        await InMailAsync(host, TenantA, async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            context.Set<Ticket>().AddRange(tickets);
            TicketChange Change(Ticket ticket, string field, string? from, string? to, DateTimeOffset at) => new() { Id = Guid.NewGuid(), TicketId = ticket.Id, Field = field, FromValue = from, ToValue = to, ChangedAt = at };
            context.Set<TicketChange>().AddRange(
                Change(tickets[0], "status", "new", "open", day),
                Change(tickets[0], "status", "open", "solved", day.AddDays(1)),
                Change(tickets[0], "priority", "normal", "high", day),
                Change(old, "status", "open", "closed", day.AddDays(-25)));
            context.Set<SatisfactionRating>().AddRange(
                new SatisfactionRating { Id = Guid.NewGuid(), TicketId = tickets[0].Id, Score = "good", Comment = "Fast", RatedAt = day.AddDays(2), RequestSentAt = day },
                new SatisfactionRating { Id = Guid.NewGuid(), TicketId = tickets[1].Id, Score = null, RequestSentAt = day });
            context.Set<TimeEntry>().AddRange(
                new TimeEntry { Id = Guid.NewGuid(), TicketId = tickets[0].Id, UserId = Ann, Minutes = 30, WorkDate = new DateOnly(2026, 12, 2), Billable = true, Version = "v", CreatedAt = now, UpdatedAt = now },
                new TimeEntry { Id = Guid.NewGuid(), TicketId = tickets[2].Id, UserId = Ann, Minutes = 10, WorkDate = new DateOnly(2026, 12, 20), Version = "v", CreatedAt = now, UpdatedAt = now });
            await context.SaveChangesAsync();
            return 0;
        });
        await InMailAsync(host, TenantB, async sp =>
        {
            sp.GetRequiredService<EolentDbContext>().Set<Ticket>().Add(Make(1, "email", team, day.AddDays(1)));
            await sp.GetRequiredService<EolentDbContext>().SaveChangesAsync();
            return 0;
        });

        var all = new ReportQuery(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 10));
        async Task<T> ReadAsync<T>(Func<EfReportStore, Task<T>> work) => await InMailAsync(host, TenantA, sp => work(new EfReportStore(sp.GetRequiredService<EolentDbContext>())));
        Assert.Equal(3, (await ReadAsync(s => s.TicketsAsync(all, ReportDate.Created, 100, CancellationToken.None))).Count);
        Assert.Single(await ReadAsync(s => s.TicketsAsync(all, ReportDate.Solved, 100, CancellationToken.None)));
        Assert.Equal(2, (await ReadAsync(s => s.TicketsAsync(all with { TeamId = team }, ReportDate.Created, 100, CancellationToken.None))).Count);
        Assert.Single(await ReadAsync(s => s.TicketsAsync(all with { Channel = "api", TeamId = team }, ReportDate.Created, 100, CancellationToken.None)));
        Assert.Empty(await ReadAsync(s => s.TicketsAsync(all with { Channel = "form" }, ReportDate.Created, 100, CancellationToken.None)));
        Assert.Single(await ReadAsync(s => s.TicketsAsync(all, ReportDate.Due, 100, CancellationToken.None)));
        Assert.Equal((0, 1), await ReadAsync(s => s.OverdueAsync(all, day.AddDays(3), CancellationToken.None)));

        Assert.Equal(3, (await ReadAsync(s => s.BacklogTicketsAsync(all, all.ToInstant, 100, CancellationToken.None))).Count);
        Assert.Equal(["open", "solved"], (await ReadAsync(s => s.BacklogChangesAsync(all, all.ToInstant, 100, CancellationToken.None))).Select(static c => c.ToValue!));

        var ratings = await ReadAsync(s => s.RatingsAsync(all, 100, CancellationToken.None));
        Assert.Equal(("good", "Fast"), (ratings.Single().Score, ratings.Single().Comment));
        var minutes = await ReadAsync(s => s.TimeAsync(all, 100, CancellationToken.None));
        Assert.Equal(30, minutes.Single().Minutes);
        Assert.Equal(team, minutes.Single().TeamId);
        Assert.Equal(2, (await ReadAsync(s => s.TimeAsync(all with { To = new DateOnly(2026, 12, 31) }, 100, CancellationToken.None))).Count);

        // The erasure store finds the participants of a list of messages and the rows of one ticket.
        var message = Guid.NewGuid();
        await InMailAsync(host, TenantA, async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            context.Set<MessageParticipant>().AddRange(
                new MessageParticipant { Id = Guid.NewGuid(), MessageId = message, Role = "from", Address = "a@example.test", AddressKey = "a@example.test" },
                new MessageParticipant { Id = Guid.NewGuid(), MessageId = Guid.NewGuid(), Role = "from", Address = "b@example.test", AddressKey = "b@example.test" });
            await context.SaveChangesAsync();
            return 0;
        });
        Assert.Single(await InMailAsync(host, TenantA, sp => new EfErasureStore(sp.GetRequiredService<EolentDbContext>()).GetParticipantsAsync([message], CancellationToken.None)));
        Assert.Single(await InMailAsync(host, TenantA, sp => new EfErasureStore(sp.GetRequiredService<EolentDbContext>()).GetTimeEntriesAsync(tickets[0].Id, CancellationToken.None)));
    }

    [Fact]
    [Trait("requirement", "SA1")]
    [Trait("requirement", "X3")]
    public async Task A_ticket_has_one_rating_per_tenant()
    {
        await using var host = NewHost();
        var ticket = Guid.NewGuid();
        Task AddAsync(Guid tenant) => InMailAsync(host, tenant, async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            context.Set<SatisfactionRating>().Add(new SatisfactionRating { Id = Guid.NewGuid(), TicketId = ticket, RequestSentAt = DateTimeOffset.UtcNow });
            await context.SaveChangesAsync();
            return 0;
        });

        await AddAsync(TenantA);
        await Assert.ThrowsAnyAsync<Eolent.Kernel.Persistence.UniqueViolationException>(() => AddAsync(TenantA));
        await AddAsync(TenantB);
        Assert.NotNull(await InMailAsync(host, TenantA, async sp => await new EfSatisfactionStore(sp.GetRequiredService<EolentDbContext>()).GetForTicketAsync(ticket, CancellationToken.None)));
    }

    [Fact]
    [Trait("requirement", "TE1")]
    public async Task Time_entries_keep_their_day_and_are_read_per_tenant()
    {
        await using var host = NewHost();
        var ticket = Guid.NewGuid();
        Task AddAsync(Guid tenant) => InMailAsync(host, tenant, async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            context.Set<TimeEntry>().Add(new TimeEntry { Id = Guid.NewGuid(), TicketId = ticket, UserId = Guid.NewGuid(), Minutes = 25, WorkDate = new DateOnly(2026, 12, 31), Note = "n", Billable = true, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await context.SaveChangesAsync();
            return 0;
        });

        await AddAsync(TenantA);
        await AddAsync(TenantB);
        await AddAsync(TenantB);
        var found = await InMailAsync(host, TenantA, async sp => await sp.GetRequiredService<EolentDbContext>().Set<TimeEntry>().Where(e => e.WorkDate == new DateOnly(2026, 12, 31)).ToListAsync());
        var entry = Assert.Single(found);
        Assert.Equal(25, entry.Minutes);
        Assert.Equal(new DateOnly(2026, 12, 31), entry.WorkDate);
    }
}
