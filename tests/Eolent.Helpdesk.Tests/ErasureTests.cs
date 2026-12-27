using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Contracts;
using Eolent.Helpdesk.Application;
using Eolent.Helpdesk.Domain;
using Eolent.Kernel.Data;
using Eolent.Kernel.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Helpdesk.Tests;

/// <summary>Erasure of a ticket's personal data on a data-protection request (PRD D1).</summary>
public sealed class ErasureTests
{
    private const string Requester = "asker@example.test";
    private const string Colleague = "colleague@example.test";

    private static async Task<HelpdeskHost> HostAsync()
    {
        var host = new HelpdeskHost();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/helpdesk/support-addresses") { Content = HelpdeskHost.Json(new { address = HelpdeskHost.Support }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, (await host.Client(HelpdeskHost.Ann).SendAsync(request)).StatusCode);
        return host;
    }

    private static async Task<HttpResponseMessage> PostAsync(HelpdeskHost host, string url, object body, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = HelpdeskHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await host.Client(HelpdeskHost.Ann).SendAsync(request);
    }

    [Fact]
    [Trait("requirement", "D1")]
    public async Task Erasing_a_ticket_removes_its_personal_data_and_keeps_its_numbers_and_history()
    {
        await using var host = await HostAsync();
        await host.ReceiveAsync(new InboundMailMessage("<e1@x>", new InboundMailAddress(Requester), [new InboundMailAddress(HelpdeskHost.Support)], "Secret subject", DateTimeOffset.UtcNow, [], null, null, null, "My phone is 555-0100.", null));
        var ann = host.Client(HelpdeskHost.Ann);
        var id = (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets?filter[status]=new"))).GetProperty("items").EnumerateArray().Single().GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(host, $"/api/v1/helpdesk/tickets/{id}/messages", new { body = "Private answer.", cc = new[] { Colleague } })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(host, $"/api/v1/helpdesk/tickets/{id}/notes", new { body = "Internal remark." })).StatusCode);
        await host.InScopeAsync(async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            var now = DateTimeOffset.UtcNow;
            context.Set<SatisfactionRating>().Add(new SatisfactionRating { Id = Guid.NewGuid(), TicketId = Guid.Parse(id), Score = "bad", Comment = "Rude agent", RatedAt = now, RequestSentAt = now });
            context.Set<TimeEntry>().Add(new TimeEntry { Id = Guid.NewGuid(), TicketId = Guid.Parse(id), UserId = HelpdeskHost.Ann, Minutes = 5, WorkDate = DateOnly.FromDateTime(DateTime.UtcNow), Note = "Called the asker", Version = "v", CreatedAt = now, UpdatedAt = now });
            await context.SaveChangesAsync();
            return 0;
        });
        var before = await host.InScopeAsync(async sp =>
        {
            var messages = await sp.GetRequiredService<EolentDbContext>().Set<TicketMessage>().ToListAsync();
            var files = sp.GetRequiredService<IRecordFiles>();
            var count = 0;
            foreach (var m in messages)
            {
                count += await files.CountAsync(new FileOwner(MessageBodies.OwnerType, m.Id), CancellationToken.None);
            }

            return (messages.Count, count);
        });
        Assert.Equal((3, 3), before);

        // Only a holder of Helpdesk.Erase may erase, and the change needs If-Match.
        var etag = (await ann.GetAsync("/api/v1/helpdesk/tickets/" + id)).Headers.ETag!.ToString();
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client(HelpdeskHost.Dora).SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/api/v1/helpdesk/tickets/{id}/actions/erase"))).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await PostAsync(host, $"/api/v1/helpdesk/tickets/{id}/actions/erase", new { })).StatusCode);
        var erased = await PostAsync(host, $"/api/v1/helpdesk/tickets/{id}/actions/erase", new { }, etag);
        Assert.Equal(HttpStatusCode.OK, erased.StatusCode);
        var ticket = await HelpdeskHost.ReadAsync(erased);
        Assert.Equal((ErasureService.Placeholder, "closed"), (ticket.GetProperty("subject").GetString(), ticket.GetProperty("status").GetString()));
        Assert.NotEqual(JsonValueKind.Null, ticket.GetProperty("erasedAt").ValueKind);

        var after = await host.InScopeAsync(async sp =>
        {
            var context = sp.GetRequiredService<EolentDbContext>();
            var messages = await context.Set<TicketMessage>().ToListAsync();
            var files = sp.GetRequiredService<IRecordFiles>();
            var count = 0;
            foreach (var m in messages)
            {
                count += await files.CountAsync(new FileOwner(MessageBodies.OwnerType, m.Id), CancellationToken.None);
            }

            return (messages.Count(static m => m.BodyFileId is null && m.InReplyTo is null), count, await context.Set<MessageParticipant>().CountAsync(), (await context.Set<SatisfactionRating>().SingleAsync()).Comment, (await context.Set<TimeEntry>().SingleAsync()).Note);
        });
        Assert.Equal((3, 0, 0, null, null), after);

        // Numbers and history stay: the move to closed is in the history, from the system.
        var history = (await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{id}/history"))).GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(history, static h => h.GetProperty("field").GetString() == "status" && h.GetProperty("to").GetString() == "closed" && h.GetProperty("source").GetString() == "system");
        foreach (var message in (await HelpdeskHost.ReadAsync(await ann.GetAsync($"/api/v1/helpdesk/tickets/{id}/messages"))).GetProperty("items").EnumerateArray())
        {
            Assert.Equal(JsonValueKind.Null, message.GetProperty("body").ValueKind);
        }

        // The event carries the id only; erasing again changes nothing and sends no second event.
        var again = await PostAsync(host, $"/api/v1/helpdesk/tickets/{id}/actions/erase", new { }, erased.Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var events = (await host.OutboxAsync()).Where(static e => e.Type == "helpdesk.ticket.erased").ToList();
        Assert.Contains(id, Assert.Single(events).Json, StringComparison.Ordinal);
        Assert.DoesNotContain(await host.OutboxAsync(), static e => e.Json.Contains("Secret subject", StringComparison.Ordinal) || e.Json.Contains(Requester, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("requirement", "D2")]
    public async Task The_erasure_of_a_person_or_a_lead_erases_all_their_tickets_and_only_theirs_and_a_repeat_changes_nothing()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var person = Guid.NewGuid();
        var lead = Guid.NewGuid();
        var other = Guid.NewGuid();
        var ids = new System.Collections.Generic.List<string>();
        foreach (var (kind, who) in new[] { ("person", person), ("person", person), ("lead", lead), ("person", other) })
        {
            var created = await PostAsync(host, "/api/v1/helpdesk/tickets", new { requesterKind = kind, requesterId = who, subject = "Secret " + ids.Count });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            ids.Add((await HelpdeskHost.ReadAsync(created)).GetProperty("id").GetString()!);
        }

        foreach (var (type, who) in new[] { ("parties.person.erased", person), ("crm.lead.erased", lead), ("parties.person.erased", person) })
        {
            await host.InScopeAsync(async sp =>
            {
                var envelope = new Eolent.Kernel.Events.EventEnvelope { Id = Guid.NewGuid(), Source = "urn:eolent:module:test", Type = type, Time = DateTimeOffset.UtcNow, Data = JsonSerializer.SerializeToElement(new { id = who }), ActorType = Eolent.Kernel.Events.ActorType.System, TraceParent = "00-00000000000000000000000000000001-0000000000000001-00", TenantId = Eolent.Kernel.Testing.ConformanceFixture.TenantA };
                await sp.GetServices<Eolent.Kernel.Outbox.IEventSubscriber>().Single(x => x.EventTypes.Contains(type)).HandleAsync(envelope, CancellationToken.None);
                return 0;
            });
        }

        var subjects = new System.Collections.Generic.List<string?>();
        foreach (var id in ids)
        {
            subjects.Add((await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + id))).GetProperty("subject").GetString());
        }

        Assert.Equal([ErasureService.Placeholder, ErasureService.Placeholder, ErasureService.Placeholder, "Secret 3"], subjects);
    }

    [Fact]
    [Trait("requirement", "D2")]
    public async Task More_tickets_than_one_batch_are_all_erased_and_another_requesters_ticket_is_not()
    {
        await using var host = new HelpdeskHost();
        var ann = host.Client(HelpdeskHost.Ann);
        var person = Guid.NewGuid();
        var ids = new System.Collections.Generic.List<string>();
        for (var i = 0; i < 51; i++)
        {
            var created = await PostAsync(host, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = person, subject = "Secret " + i });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            ids.Add((await HelpdeskHost.ReadAsync(created)).GetProperty("id").GetString()!);
        }

        var spared = (await HelpdeskHost.ReadAsync(await PostAsync(host, "/api/v1/helpdesk/tickets", new { requesterKind = "person", requesterId = Guid.NewGuid(), subject = "Keep" }))).GetProperty("id").GetString()!;
        await host.InScopeAsync(async sp =>
        {
            var envelope = new Eolent.Kernel.Events.EventEnvelope { Id = Guid.NewGuid(), Source = "urn:eolent:module:test", Type = "parties.person.erased", Time = DateTimeOffset.UtcNow, Data = JsonSerializer.SerializeToElement(new { id = person }), ActorType = Eolent.Kernel.Events.ActorType.System, TraceParent = "00-00000000000000000000000000000001-0000000000000001-00", TenantId = Eolent.Kernel.Testing.ConformanceFixture.TenantA };
            await sp.GetServices<Eolent.Kernel.Outbox.IEventSubscriber>().Single(x => x.EventTypes.Contains("parties.person.erased")).HandleAsync(envelope, CancellationToken.None);
            return 0;
        });

        foreach (var id in ids)
        {
            Assert.Equal(ErasureService.Placeholder, (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + id))).GetProperty("subject").GetString());
        }

        Assert.Equal("Keep", (await HelpdeskHost.ReadAsync(await ann.GetAsync("/api/v1/helpdesk/tickets/" + spared))).GetProperty("subject").GetString());
    }
}
