# Changelog

Every released version of the `Eolent.Helpdesk*` packages, newest first. While the version is `0.x` a breaking change is allowed but must be recorded here (hub ADR 0004).

## Unreleased

- **HD2a: the module skeleton, tickets and the lists** (plan step HD2, PRD T1, T2, T3, T4, T7, OL1, X1-X3). Tickets with a number from the tenant's counter (unique, gapless in the normal case), a status of the six codes, a priority, a category, an assignee, a company and a requester (a Parties person, a CRM lead or a user, kept as ids), the history of every change of status, priority, assignee, category and company, and the events `helpdesk.ticket.created`, `.assigned`, `.status-changed`, `.priority-changed` and `.solved`. An agent moves a ticket between `open`, `waitingForRequester`, `waitingForThirdParty` and `solved`; `new` and `closed` are not set by hand and a closed ticket takes no change. The lists `category`, `closeReason` and `statusName` (the six codes are fixed and only their names change). `IHelpdesk` in the Contracts opens and reads a ticket. Messages, channels, teams, rules, due times, the knowledge base, the portal and reports follow in later steps.
