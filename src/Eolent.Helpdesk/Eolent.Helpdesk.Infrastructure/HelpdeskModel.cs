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
            e.HasIndex(static x => new { x.TenantId, x.TicketId, x.SentAt });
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
