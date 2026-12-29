using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Contracts;
using Eolent.Helpdesk.Domain;
using Eolent.Helpdesk.Infrastructure;
using Eolent.Kernel.Errors;

namespace Eolent.Helpdesk.Tests;

/// <summary>The adapters of the CRM's contracts: the requester directory (CH2) and the timeline (M4).</summary>
public sealed class CrmAdapterTests
{
    [Fact]
    [Trait("requirement", "CH2")]
    public async Task The_directory_gives_the_contact_of_an_address_and_the_same_one_again()
    {
        var directory = new CrmRequesterDirectory(new FakeCrmModuleClient("helpdesk"));
        var first = await directory.FindOrCreateAsync("ada@example.test", "Ada", default);
        var second = await directory.FindOrCreateAsync("ADA@example.test", null, default);
        Assert.NotNull(first);
        Assert.Equal("lead", first.Kind);
        Assert.Equal(first, second);
        Assert.Null(await directory.AddressOfAsync(first.Kind, first.Id, default));
    }

    [Fact]
    [Trait("requirement", "M4")]
    public async Task A_public_message_is_one_timeline_entry_without_the_subject_or_the_text()
    {
        var crm = new FakeCrmModuleClient("helpdesk");
        var contact = await crm.FindOrCreateContactByEmailAsync("ada@example.test", "Ada", default);
        var ticket = new Ticket { Id = Guid.NewGuid(), Number = 42, Subject = "Secret subject", RequesterKind = contact.Kind, RequesterId = contact.Id };
        var message = new TicketMessage { Id = Guid.NewGuid(), TicketId = ticket.Id, Direction = MessageDirections.In, Visibility = MessageVisibilities.Public, SentAt = DateTimeOffset.UtcNow };
        var timeline = new CrmMessageTimeline(crm);

        var id = await timeline.LogAsync(ticket, message, default);
        var again = await timeline.LogAsync(ticket, message, default);

        Assert.NotNull(id);
        Assert.Equal(id, again);
        var entry = Assert.Single(crm.TimelineOf(contact));
        Assert.Contains("#42", entry.Subject, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret", entry.Subject, StringComparison.Ordinal);
        Assert.Equal("/helpdesk/" + ticket.Id.ToString("D"), entry.Link);
    }

    [Fact]
    [Trait("requirement", "M1")]
    public async Task A_note_and_a_requester_who_is_a_user_are_not_logged()
    {
        var crm = new FakeCrmModuleClient("helpdesk");
        var contact = await crm.FindOrCreateContactByEmailAsync("ada@example.test", "Ada", default);
        var timeline = new CrmMessageTimeline(crm);
        var lead = new Ticket { Id = Guid.NewGuid(), Number = 1, RequesterKind = contact.Kind, RequesterId = contact.Id };
        var user = new Ticket { Id = Guid.NewGuid(), Number = 2, RequesterKind = RequesterKinds.User, RequesterId = Guid.NewGuid() };
        var note = new TicketMessage { Id = Guid.NewGuid(), Visibility = MessageVisibilities.Internal, SentAt = DateTimeOffset.UtcNow };
        var answer = new TicketMessage { Id = Guid.NewGuid(), Visibility = MessageVisibilities.Public, SentAt = DateTimeOffset.UtcNow };

        Assert.Null(await timeline.LogAsync(lead, note, default));
        Assert.Null(await timeline.LogAsync(user, answer, default));
        Assert.Empty(crm.TimelineOf(contact));
    }

    [Fact]
    [Trait("requirement", "M4")]
    public async Task A_refusal_of_the_crm_does_not_fail_the_answer()
    {
        var timeline = new CrmMessageTimeline(new Refusing());
        var ticket = new Ticket { Id = Guid.NewGuid(), Number = 3, RequesterKind = RequesterKinds.Lead, RequesterId = Guid.NewGuid() };
        var message = new TicketMessage { Id = Guid.NewGuid(), Visibility = MessageVisibilities.Public, SentAt = DateTimeOffset.UtcNow };
        Assert.Null(await timeline.LogAsync(ticket, message, default));
    }

    private sealed class Refusing : ICrmModuleClient
    {
        public string ModuleName => "helpdesk";

        public Task<Guid?> NextAssigneeAsync(string pool, IReadOnlyCollection<Guid> candidates, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CrmRenderedTemplate> RenderTemplateAsync(Guid templateId, CrmRecordRef recipient, IReadOnlyDictionary<string, string> fields, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CrmRecordRef> FindOrCreateContactByEmailAsync(string email, string? displayName, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CrmRecordRef> ResolveContactAsync(CrmRecordRef contact, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Guid> AppendTimelineEntryAsync(CrmRecordRef contact, CrmTimelineAppend entry, CancellationToken cancellationToken)
            => throw new EolentException("Crm.Test.Refused", 422);
    }

    [Fact]
    [Trait("requirement", "SR1")]
    public async Task The_renderer_fills_the_template_with_the_ticket_fields_and_renders_nothing_for_a_user()
    {
        var crm = new FakeCrmModuleClient("helpdesk");
        var contact = crm.AddContact("ada@example.test", "person");
        var template = Guid.NewGuid();
        crm.AddTemplate(template, "Re: {{helpdesk.ticketSubject}}", "Ticket {{helpdesk.ticketNumber}}: {{helpdesk.ticketSubject}}", "en");
        var settings = new BaseUrlSettings(null);
        var renderer = new CrmSavedReplyRenderer(crm, settings, new FixedTenant());
        var ticket = new Ticket { Number = 7, Subject = "Printer jam", RequesterKind = contact.Kind, RequesterId = contact.Id };
        var rendered = await renderer.RenderAsync(template, ticket, default);
        Assert.Equal("Ticket 7: Printer jam", rendered?.Body);
        Assert.Null(await renderer.RenderAsync(template, new Ticket { Number = 8, Subject = "x", RequesterKind = RequesterKinds.User, RequesterId = Guid.NewGuid() }, default));
    }

    [Fact]
    [Trait("requirement", "SR1")]
    public async Task The_portal_link_is_a_field_only_when_the_portal_address_is_set()
    {
        var crm = new FakeCrmModuleClient("helpdesk");
        var contact = crm.AddContact("ada@example.test", "person");
        var template = Guid.NewGuid();
        crm.AddTemplate(template, "Re: {{helpdesk.ticketSubject}}", "See {{helpdesk.portalLink}}", "en");
        var ticket = new Ticket { Number = 7, Subject = "Printer jam", RequesterKind = contact.Kind, RequesterId = contact.Id };

        var with = new CrmSavedReplyRenderer(crm, new BaseUrlSettings("https://support.example.test/"), new FixedTenant());
        Assert.Equal("See https://support.example.test/helpdesk/portal", (await with.RenderAsync(template, ticket, default))?.Body);

        // Without a usable address the field has no value, and the CRM refuses the template instead of sending a gap.
        foreach (var unusable in new[] { null, "", "not a url", "ftp://support.example.test", "https://support.example.test/?x=1" })
        {
            var without = new CrmSavedReplyRenderer(crm, new BaseUrlSettings(unusable), new FixedTenant());
            var refused = await Assert.ThrowsAsync<FakeCrmException>(() => without.RenderAsync(template, ticket, default));
            Assert.Equal("Eolent.Validation", refused.Code);
        }
    }

    [Theory]
    [Trait("requirement", "SR1")]
    [InlineData("https://support.example.test", "https://support.example.test/helpdesk/portal")]
    [InlineData("https://support.example.test/", "https://support.example.test/helpdesk/portal")]
    [InlineData("  https://support.example.test/  ", "https://support.example.test/helpdesk/portal")]
    [InlineData("https://example.test/desk/", "https://example.test/desk/helpdesk/portal")]
    [InlineData("http://localhost:3000", "http://localhost:3000/helpdesk/portal")]
    [InlineData("", null)]
    [InlineData("support.example.test", null)]
    [InlineData("https://support.example.test/#top", null)]
    public void The_portal_link_is_built_from_the_base_address(string baseUrl, string? expected)
        => Assert.Equal(expected, Eolent.Helpdesk.Application.HelpdeskSettings.PortalLink(baseUrl));

    private sealed class FixedTenant : Eolent.Kernel.Tenants.ITenantContext
    {
        public Guid? CurrentTenantId => Guid.Parse("00000000-0000-0000-0000-000000000001");

        public Guid RequireTenantId() => CurrentTenantId!.Value;
    }

    private sealed class BaseUrlSettings(string? baseUrl) : Eolent.Kernel.Settings.ISettings
    {
        public Task<T> GetAsync<T>(string name, Eolent.Kernel.Settings.SettingContext? context = null, CancellationToken cancellationToken = default)
            => Task.FromResult((T)(object)(baseUrl ?? string.Empty));

        public Task<T?> GetAtLevelAsync<T>(string name, Eolent.Kernel.Settings.SettingLevel level, Eolent.Kernel.Settings.SettingContext? context = null, CancellationToken cancellationToken = default)
            where T : struct => throw new NotSupportedException();

        public Task<string?> GetStringAtLevelAsync(string name, Eolent.Kernel.Settings.SettingLevel level, Eolent.Kernel.Settings.SettingContext? context = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task SetAsync(string name, Eolent.Kernel.Settings.SettingLevel level, object value, Eolent.Kernel.Settings.SettingContext? context = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task RemoveAsync(string name, Eolent.Kernel.Settings.SettingLevel level, Eolent.Kernel.Settings.SettingContext? context = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Eolent.Kernel.Settings.SettingState> GetStateAsync(string name, Eolent.Kernel.Settings.SettingLevel level, Eolent.Kernel.Settings.SettingContext? context = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
