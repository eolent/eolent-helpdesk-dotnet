using System;
using Eolent.Crm.Contracts;
using Eolent.Helpdesk.Application;
using Eolent.Helpdesk.Contracts;
using Eolent.Helpdesk.Infrastructure;
using Eolent.Kernel.Data;
using Eolent.Kernel.Http;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.Helpdesk.Api;

/// <summary>
/// The Helpdesk module: tickets, their history and the lists a tenant keeps (the steps of the plan add messages, channels, teams, rules, the knowledge base and the rest one by one). Add it with
/// <c>builder.AddModule(new HelpdeskModule())</c> after the identity, settings, files and jobs modules (the CRM, Parties and mail modules are optional); it registers its own model (<c>IModuleModel</c>). Map the
/// operations with <c>endpoints.MapEolentHelpdesk()</c> and call <c>AddEolentListQueries()</c> for their cursors.
/// </summary>
public sealed class HelpdeskModule : EolentModule
{
    private const string CrmModuleName = "helpdesk";

    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, HelpdeskModel>());
        services.TryAddScoped<IOptionStore, EfOptionStore>();
        services.TryAddScoped<OptionService>();
        services.TryAddScoped<ITicketStore, EfTicketStore>();
        services.TryAddScoped<ServiceLevels>();
        services.TryAddScoped<TicketService>();
        services.TryAddScoped<IMessageStore, EfMessageStore>();
        services.TryAddScoped<MessageBodies>();
        services.TryAddScoped<MailOut>();
        services.TryAddScoped<MessageService>();

        services.TryAddScoped<IMailStore, EfMailStore>();
        services.TryAddScoped<ChannelService>();
        services.TryAddScoped<SpamService>();
        services.TryAddScoped<ILinkStore, EfLinkStore>();
        services.TryAddScoped<LinkService>();
        services.TryAddScoped<ITagStore, EfTagStore>();
        services.TryAddScoped<TagService>();
        services.TryAddScoped<ITriggerStore, EfTriggerStore>();
        services.TryAddScoped<TriggerService>();
        services.TryAddScoped<ChangeOrigin>();
        services.TryAddScoped<TriggerEngine>();
        services.TryAddScoped<TimeRuleService>();
        services.AddEolentJob<RulesJob>(RulesJob.Name);
        services.TryAddScoped<ITriggerRunner>(static sp => sp.GetRequiredService<TriggerEngine>());
        services.TryAddScoped(static sp => new Lazy<ITriggerRunner>(() => sp.GetRequiredService<ITriggerRunner>()));
        services.TryAddScoped<ITeamStore, EfTeamStore>();
        services.TryAddScoped<ISavedReplyStore, EfSavedReplyStore>();
        services.TryAddScoped<SavedReplyService>();
        services.TryAddScoped<BusinessHours>();
        services.TryAddScoped<TeamService>();
        services.TryAddScoped<IViewStore, EfViewStore>();
        services.TryAddScoped<ViewService>();
        services.TryAddScoped<ISatisfactionStore, EfSatisfactionStore>();
        services.TryAddScoped<SatisfactionService>();
        services.TryAddScoped<ITimeStore, EfTimeStore>();
        services.TryAddScoped<IReportStore, EfReportStore>();
        services.TryAddScoped<ReportService>();
        services.TryAddScoped<TimeService>();
        services.TryAddScoped<IArticleStore, EfArticleStore>();
        services.TryAddScoped<ArticleBodies>();
        services.TryAddScoped<ArticleService>();
        services.TryAddScoped<IMergeStore, EfMergeStore>();
        services.TryAddScoped<MergeService>();
        services.TryAddScoped<PortalService>();
        services.TryAddScoped<IErasureStore, EfErasureStore>();
        services.TryAddScoped<ErasureService>();
        services.TryAddScoped<InboundMailHandler>();

        // Mailboxes (PRD CH1): the password of a mailbox is a secret of its record (ADR 0026); the IMAP server's address goes through the outgoing-address check.
        services.AddEolentSecretColumn(MailboxSecrets.Password);
        services.AddEolentOutgoingClient(ImapMailboxReader.ClientName);
        services.TryAddScoped<IMailboxStore, EfMailboxStore>();
        services.TryAddScoped<IMailboxReader, ImapMailboxReader>();
        services.TryAddScoped<MailboxService>();
        services.TryAddScoped<MailboxPollService>();
        services.AddEolentJob<MailboxPollJob>(MailboxPollJob.Name);
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Eolent.Kernel.Mail.IInboundMailHandler, InboundMailHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Eolent.Kernel.Outbox.IEventSubscriber, RequesterErasedSubscriber>());

        // The CRM adapter that finds or creates the requester of a mail replaces this one when the CRM is installed (PRD CH2).
        services.TryAddScoped<IRequesterDirectory>(static provider => provider.GetService<ICrm>() is { } crm ? new CrmRequesterDirectory(crm.ForModule(CrmModuleName)) : new NoRequesterDirectory());

        // The CRM adapter that chooses the next member of a team by turns replaces this one when the CRM is installed (PRD AS3).
        services.TryAddScoped<ITeamAssignment>(static provider => provider.GetService<ICrm>() is { } crm ? new CrmTeamAssignment(crm.ForModule(CrmModuleName)) : new NoTeamAssignment());

        // The CRM adapter that fills a saved reply's template replaces this one when the CRM is installed (PRD SR1).
        services.TryAddScoped<ISavedReplyRenderer>(static provider => provider.GetService<ICrm>() is { } crm ? new CrmSavedReplyRenderer(crm.ForModule(CrmModuleName), provider.GetRequiredService<ISettings>(), provider.GetRequiredService<ITenantContext>()) : new NoSavedReplyRenderer());

        // The CRM adapter that puts public messages on the timeline replaces this one when the CRM is installed (PRD M4).
        services.TryAddScoped<IMessageTimeline>(static provider => provider.GetService<ICrm>() is { } crm ? new CrmMessageTimeline(crm.ForModule(CrmModuleName)) : new NoMessageTimeline());

        // Other modules use this one only through its Contracts project (ADR 0009).
        services.TryAddScoped<IHelpdesk>(static provider => provider.GetRequiredService<TicketService>());
    }
}
