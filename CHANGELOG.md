# Changelog

Every released version of the `Eolent.Crm*` packages, newest first. Nothing is released yet.

## Unreleased

### Added

- The module skeleton on the kernel from source (docs/before-release.md).
- Leads (PRD L1, L2, L4, L6, L7): create, read, change with a merge patch, list with filters and search, status changes with their history, one open lead per address (backed by a unique index).
- The five option lists with their defaults (OL1).
- Pipelines and opportunities (PRD O1-O6): the `sales` pipeline installed on first use, pipelines and stages with their rules, opportunities for a company and/or a person (checked through the Parties Contracts), value and currency, further contacts, related documents, stage moves with their history, lost reasons and reopening with its own permission.
- Activities and the timeline (PRD A1-A3, A5, A6): calls, meetings (with attendees), tasks and notes linked to one to twenty records, tasks done and opened again, the job `Crm.Reminders.Run` (one reminder per due task, by e-mail when `mail` is installed), the timeline of a record (activities, lead status changes, opportunity stage changes; the timeline of a person or company holds their activities for now, and logged e-mail, signals, lifecycle stage changes and conversions (PRD A5) join it with the steps that build them) with exact cursor paging, deleting with the owner exemption. Needs the `jobs` module. Apps with their own migrations add the three activity tables.
- `ICrm.CreateLeadAsync` in the Contracts (K1, first operation).

### Not yet built

Profiles and lifecycle stages (P1-P5) come with the next steps, then the next-step flag (A4), mail, conversion, signals and rules, consent and erasure.
