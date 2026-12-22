# Eolent.Helpdesk

The **Helpdesk** add-on module of [Eolent](https://github.com/eolent/eolent): tickets for a support or service desk, on top of the CRM and Parties. Open source and complete for a department; the commercial `helpdesk-pro` (service contracts, service-level management, the AI support responder) is a separate product, see [ADR 0036](https://github.com/eolent/eolent/blob/main/docs/adr/0036-helpdesk-add-on-free-and-commercial-parts.md).

> **Status: under construction, not released.** This repository is private until the release. Built so far: tickets (number, status, priority, category, assignee, company), their history, the lists a tenant keeps and the statuses' names. Messages, channels, teams, rules, due times, the knowledge base, the portal and reports follow in the steps of the [plan](https://github.com/eolent/strategy/blob/main/HELPDESK-PLAN.md). [docs/before-release.md](docs/before-release.md) says what to change at the release.

## Use it in an application

```csharp
modules.AddModule(new HelpdeskModule());   // inside AddEolent; needs the identity module
app.MapEolentHelpdesk();
```

Other modules and the customer's own product open tickets through the Contracts:

```csharp
await helpdesk.OpenTicketAsync(new NewTicket("user", userId, "The printer is on fire"), ct);
```

## Develop

```bash
dotnet restore && dotnet build && dotnet test --filter "Category!=Database"
```

Apache-2.0. See [AGENTS.md](AGENTS.md) and [CONTRIBUTING.md](CONTRIBUTING.md).
