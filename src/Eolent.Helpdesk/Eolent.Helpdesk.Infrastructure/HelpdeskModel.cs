using System;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Helpdesk.Infrastructure;

/// <summary>The tables of the module. The application's migrations create them from the combined model (modules ship no migrations).</summary>
public sealed class HelpdeskModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<Mailbox>(e =>
        {
            e.ToTable("helpdesk_mailboxes");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(static x => x.Host).HasMaxLength(255).IsRequired();
            e.Property(static x => x.UserName).HasMaxLength(255).IsRequired();
            e.Property(static x => x.ProtectedPassword).HasMaxLength(2000).IsRequired();
            e.Property(static x => x.Status).HasMaxLength(10).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.Status });
        });
        modelBuilder.Entity<MailboxFolder>(e =>
        {
            e.ToTable("helpdesk_mailbox_folders");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Name).HasMaxLength(255).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.MailboxId, x.Name }).IsUnique();
        });
        modelBuilder.Entity<Ticket>(e =>
        {
            e.ToTable("helpdesk_tickets");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Subject).HasMaxLength(255).IsRequired();
            e.Property(static x => x.RequesterKind).HasMaxLength(10).IsRequired();
            e.Property(static x => x.Status).HasMaxLength(25).IsRequired();
            e.Property(static x => x.Priority).HasMaxLength(10).IsRequired();
            e.Property(static x => x.Category).HasMaxLength(50);
            e.Property(static x => x.Channel).HasMaxLength(10).IsRequired();
            e.Property(static x => x.Token).HasMaxLength(32).IsRequired();
            // One number and one reply token per ticket, even when two requests race (PRD T1, CH2, X3): the database refuses the second.
            e.HasIndex(static x => new { x.TenantId, x.Number }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.Token }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.Status, x.TeamId, x.AssigneeId });
            e.HasIndex(static x => new { x.TenantId, x.AssigneeId, x.Status });
            e.HasIndex(static x => new { x.TenantId, x.RequesterKind, x.RequesterId });
            e.HasIndex(static x => new { x.TenantId, x.CompanyId, x.Status });
            e.HasIndex(static x => new { x.TenantId, x.CreatedAt });
            e.HasIndex(static x => new { x.TenantId, x.FollowUpOfId });
        });
        modelBuilder.Entity<TicketChange>(e =>
        {
            e.ToTable("helpdesk_ticket_changes");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Field).HasMaxLength(20).IsRequired();
            e.Property(static x => x.FromValue).HasMaxLength(100);
            e.Property(static x => x.ToValue).HasMaxLength(100);
            e.Property(static x => x.Source).HasMaxLength(15).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.TicketId, x.ChangedAt });
            e.HasIndex(static x => new { x.TenantId, x.Field, x.ToValue, x.ChangedAt });
        });
        modelBuilder.Entity<TicketCounter>(e =>
        {
            e.ToTable("helpdesk_ticket_counters");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.HasIndex(static x => x.TenantId).IsUnique();
        });
        modelBuilder.Entity<TicketMessage>(e =>
        {
            e.ToTable("helpdesk_ticket_messages");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Direction).HasMaxLength(3).IsRequired();
            e.Property(static x => x.Visibility).HasMaxLength(10).IsRequired();
            e.Property(static x => x.AuthorKind).HasMaxLength(10).IsRequired();
            e.Property(static x => x.MessageId).HasMaxLength(255);
            e.Property(static x => x.InReplyTo).HasMaxLength(255);
            e.HasIndex(static x => new { x.TenantId, x.TicketId, x.SentAt });
            // One mail is stored once, even when the provider delivers it twice at the same moment (PRD X2).
            e.HasIndex(static x => new { x.TenantId, x.MessageId }).IsUnique();
        });
        modelBuilder.Entity<MessageParticipant>(e =>
        {
            e.ToTable("helpdesk_message_participants");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Role).HasMaxLength(4).IsRequired();
            e.Property(static x => x.Address).HasMaxLength(320).IsRequired();
            e.Property(static x => x.AddressKey).HasMaxLength(320).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.MessageId });
            e.HasIndex(static x => new { x.TenantId, x.AddressKey });
        });
        modelBuilder.Entity<SupportAddress>(e =>
        {
            e.ToTable("helpdesk_support_addresses");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Address).HasMaxLength(320).IsRequired();
            e.Property(static x => x.AddressKey).HasMaxLength(320).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.AddressKey }).IsUnique();
        });
        modelBuilder.Entity<BlockedSender>(e =>
        {
            e.ToTable("helpdesk_blocked_senders");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.AddressKey).HasMaxLength(320).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.AddressKey }).IsUnique();
        });
        modelBuilder.Entity<TicketView>(e =>
        {
            e.ToTable("helpdesk_views");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(static x => x.NameKey).HasMaxLength(100).IsRequired();
            e.Property(static x => x.Filter).HasMaxLength(2000).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.NameKey }).IsUnique();
        });
        modelBuilder.Entity<SatisfactionRating>(e =>
        {
            e.ToTable("helpdesk_satisfaction_ratings");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Score).HasMaxLength(10);
            e.Property(static x => x.Comment).HasMaxLength(2000);
            e.HasIndex(static x => new { x.TenantId, x.TicketId }).IsUnique();
        });
        modelBuilder.Entity<TimeEntry>(e =>
        {
            e.ToTable("helpdesk_time_entries");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Note).HasMaxLength(500);
            e.HasIndex(static x => new { x.TenantId, x.TicketId });
            e.HasIndex(static x => new { x.TenantId, x.UserId, x.WorkDate });
        });
        modelBuilder.Entity<ArticleCategory>(e =>
        {
            e.ToTable("helpdesk_article_categories");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Names).HasMaxLength(2000).IsRequired();
            e.Property(static x => x.Visibility).HasMaxLength(10).IsRequired();
        });
        modelBuilder.Entity<Article>(e =>
        {
            e.ToTable("helpdesk_articles");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Slug).HasMaxLength(150).IsRequired();
            e.Property(static x => x.Language).HasMaxLength(12).IsRequired();
            e.Property(static x => x.Visibility).HasMaxLength(10).IsRequired();
            e.Property(static x => x.State).HasMaxLength(10).IsRequired();
            e.Property(static x => x.Title).HasMaxLength(255).IsRequired();
            e.Property(static x => x.PublishedTitle).HasMaxLength(255);
            e.Property(static x => x.SearchText).HasMaxLength(4400);
            // One address per language, even when two requests race (PRD KB1, X3): the database refuses the second.
            e.HasIndex(static x => new { x.TenantId, x.Language, x.Slug }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.CategoryId });
        });
        modelBuilder.Entity<ArticleVersion>(e =>
        {
            e.ToTable("helpdesk_article_versions");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Title).HasMaxLength(255).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.ArticleId, x.PublishedAt });
        });
        modelBuilder.Entity<SavedReply>(e =>
        {
            e.ToTable("helpdesk_saved_replies");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(static x => x.NameKey).HasMaxLength(100).IsRequired();
            e.Property(static x => x.ScopeKey).HasMaxLength(32).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.ScopeKey, x.NameKey }).IsUnique();
        });
        modelBuilder.Entity<Team>(e =>
        {
            e.ToTable("helpdesk_teams");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(static x => x.NameKey).HasMaxLength(100).IsRequired();
            e.Property(static x => x.DefaultPriority).HasMaxLength(16);
            e.Property(static x => x.Calendar).HasMaxLength(50);
            e.Property(static x => x.TimeZone).HasMaxLength(64);
            e.Property(static x => x.OpeningHours).HasMaxLength(1000);
            e.HasIndex(static x => new { x.TenantId, x.NameKey }).IsUnique();
        });
        modelBuilder.Entity<TeamMember>(e =>
        {
            e.ToTable("helpdesk_team_members");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.HasIndex(static x => new { x.TenantId, x.TeamId, x.UserId }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.UserId });
        });
        modelBuilder.Entity<TicketLink>(e =>
        {
            e.ToTable("helpdesk_ticket_links");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Kind).HasMaxLength(32).IsRequired();
            e.Property(static x => x.Module).HasMaxLength(64);
            e.Property(static x => x.EntityType).HasMaxLength(128);
            e.Property(static x => x.EntityId).HasMaxLength(200);
            e.Property(static x => x.TargetKey).HasMaxLength(500).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.Kind, x.TargetKey }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.TargetTicketId });
        });
        modelBuilder.Entity<TicketTag>(e =>
        {
            e.ToTable("helpdesk_ticket_tags");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Label).HasMaxLength(50).IsRequired();
            e.Property(static x => x.LabelKey).HasMaxLength(50).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.TicketId, x.LabelKey }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.LabelKey });
        });
        modelBuilder.Entity<Trigger>(e =>
        {
            e.ToTable("helpdesk_triggers");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(static x => x.NameKey).HasMaxLength(100).IsRequired();
            e.Property(static x => x.Event).HasMaxLength(32).IsRequired();
            e.Property(static x => x.Condition).HasMaxLength(2000).IsRequired();
            e.Property(static x => x.Actions).HasMaxLength(4000).IsRequired();
            e.Property(static x => x.DisabledReason).HasMaxLength(200);
            e.HasIndex(static x => new { x.TenantId, x.NameKey }).IsUnique();
            e.HasIndex(static x => new { x.TenantId, x.Event, x.SortOrder });
        });
        modelBuilder.Entity<TriggerFiring>(e =>
        {
            e.ToTable("helpdesk_trigger_firings");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.FiringKey).HasMaxLength(150).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.TriggerId, x.TicketId, x.FiringKey }).IsUnique();
        });
        modelBuilder.Entity<LoopGuard>(e =>
        {
            e.ToTable("helpdesk_loop_guards");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.AddressKey).HasMaxLength(320).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.AddressKey }).IsUnique();
        });
        modelBuilder.Entity<OptionValue>(e =>
        {
            e.ToTable("helpdesk_options");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Kind).HasMaxLength(30).IsRequired();
            e.Property(static x => x.Code).HasMaxLength(50).IsRequired();
            e.Property(static x => x.Names).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.Kind, x.Code }).IsUnique();
        });
    }
}
