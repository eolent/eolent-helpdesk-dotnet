# AGENTS.md: the Helpdesk module

Read the repository's [AGENTS.md](../../AGENTS.md) first. The specification is the hub's PRD `docs/prd/helpdesk.md` and ERD `docs/erd/helpdesk.md`; the plan is built in steps (CHANGELOG says what exists).

## What it does

Tickets (one question or problem of one requester): number, subject, status, priority, category, assignee, company, history, messages and internal notes; the lists a tenant keeps (categories, close reasons, the names of the six statuses). Later channels, teams, assignment, triggers and time-based rules, due times, the knowledge base, saved replies, time entries, ratings, the portal and reports.

## Layers

| Project | Holds | References |
|---|---|---|
| `Eolent.Helpdesk.Domain` | the tables' classes (`Ticket`, `TicketChange`, `TicketCounter`, `TicketLink`, `Team`, `TeamMember`, `SavedReply`, `TicketTag`, `Trigger`, `TimeEntry`, `ArticleCategory`, `Article`, `ArticleVersion`, `TicketMessage`, `MessageParticipant`, `SupportAddress`, `BlockedSender`, `LoopGuard`, `OptionValue`), status, priority and channel codes | the kernel |
| `Eolent.Helpdesk.Contracts` | `IHelpdesk` and what other modules may use | nothing |
| `Eolent.Helpdesk.Application` | `TicketService`, `MessageService`, `MessageBodies`, `IMessageTimeline`, `InboundMailHandler`, `MailOut`, `SpamService`, `LinkService`, `MergeService`, `ServiceLevels`, `TeamService`, `SavedReplyService`, `TagService`, `TriggerService`, `BusinessHours`, `TimeService`, `ArticleService`, `ArticleBodies`, `IServiceLevel`, `ChannelService`, `IRequesterDirectory`, `TicketMail`, `OptionService`, the store interfaces, `MergePatch`, `HelpdeskTransactions`, the error codes | Domain, Contracts |
| `Eolent.Helpdesk.Infrastructure` | `HelpdeskModel` (tables `helpdesk_*`), the EF stores | Application, Domain, Contracts |
| `Eolent.Helpdesk.Api` | `module.json`, `HelpdeskModule`, `MapEolentHelpdesk()`, `i18n/` (en, cs) | Application, Infrastructure, Contracts |
| `Eolent.Helpdesk` | the package that references the layers | |

## Rules that are easy to break

1. **A ticket number is taken from `TicketCounter` in the transaction that creates the ticket** (`HelpdeskTransactions.RunAsync`, serialisable, repeated after a unique violation); the unique indexes on `(tenantId, number)` and `(tenantId, token)` are the net. A violation that survives the repeats is `Helpdesk.Request.Conflict` (409), never a 500 (PRD X3). Everything that changes is rebuilt on every attempt.
2. **Events and logs carry ids and codes only**, never a subject, an address, a name or a message text (PRD M3). The subject is a sensitive property of the entity.
3. **A closed ticket takes no change** (`Helpdesk.Tickets.Closed`); an agent never sets `new` or `closed`. The lead-to-person change (T9) and erasure (D1) are the only changes a closed ticket takes, and arrive with their steps.
4. **A ticket is never deleted** (T7).
5. **The six status codes are fixed.** The `statusName` list only renames; it refuses a new code, a position and the active flag (T3). Other lists install their defaults on first read; a value in use is deactivated, never removed; a code never changes.
6. **Every change needs `If-Match`** and every creation an idempotency key (X1, X2).
7. After changing an endpoint run the tests with `EOLENT_UPDATE_MANIFESTS=1` and `EOLENT_UPDATE_OPENAPI=1` as the repository guide says, and commit both files.
8. **The text of a message is a file of the files module** (`MessageBodies`, owner type `Helpdesk.TicketMessage`), never a column, and never in a log, event, audit entry or exception message (PRD M2, M3). A note (`visibility` `internal`) is never shown to a requester, never sent and never passed to `IMessageTimeline` (M1). Adding a message joins one unit of work with the file, the ticket's last-message time, the status change and the event.
9. **Inbound mail runs inside the incoming-webhook helper's unit of work, which commits** (`InboundMailHandler`; ADR 0035): the handler never commits and never retries. A race on a ticket number or a `Message-ID` ends in a unique violation, the delivery fails and the provider repeats it; the unique index on `(tenantId, messageId)` is what makes a mail count once (PRD X2). Addresses of a message are only in `MessageParticipant` and never in a log, event or audit entry; the audit entries of the mail part carry ids and the words of `MailActions`, nothing else.
10. **A requester of a mail is named by `IRequesterDirectory`**, never by a copy of an address in a ticket. Until a CRM adapter is registered the default knows nobody and a mail that would open a ticket is dropped (an answer to an existing ticket still works).
11. **A public answer is queued as mail inside the answer's unit of work** (`MailOut`, ADR 0027): never send after the commit, never for a note, never to a support address of the tenant (PRD CH4). The mail key is built from the message id only; a copied address is stored as a `MessageParticipant`, never in an event, log or audit entry.
12. **The text of an article is a file of the files module** (`ArticleBodies`, owner type `Helpdesk.Article`), plain text or Markdown and never HTML (PRD KB1). A save adds a new file and never changes one; a file is removed only when it is neither the published text nor the text of a version. What a reader sees is the `Published*` columns and the published file, never the working copy; an article a caller may not read is 404, not 403 (PRD KB2). Search reads `SearchText`, which exists only for a published article.
13. **Article counters are counted by the store, never by changing the row** (`IArticleStore.CountAsync`, PRD KB4): in a relational database one `UPDATE ... SET n = n + 1`, so the version and the editors are untouched; never load, add and save. (The load-and-change branch of the store exists only for the in-memory provider of the tests; production uses a relational database.) A suggestion (KB3) reads published articles only and never stores the ticket's text; the text of a ticket reaches `ArticleService.SuggestAsync` as words and is never logged.
14. **Triggers run through `ITriggerRunner` in the caller's unit of work** (`TriggerEngine`, PRD TR2): the hook sits in the use case that makes the change (`TicketService`, `MessageService`, `TagService`, `InboundMailHandler`), after the change and before the commit, through `Lazy<ITriggerRunner>` (the engine uses those services, so a plain dependency would be a cycle). The engine changes tickets only through `ApplyPatchAsync` and `ApplyStatusChangeAsync`, which neither commit nor run triggers, under `ChangeOrigin.ByTrigger`, so that the history says `trigger`. Never run a trigger from the engine's own actions except through the depth-limited `changed` chain. A failing trigger is switched off with a code as reason and never stops the change; the reason and the audit entries carry no ticket text.

