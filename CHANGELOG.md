# Changelog

Every released version of the `Eolent.Crm*` packages, newest first. Nothing is released yet.

## Unreleased

### Added

- The module skeleton on the kernel from source (docs/before-release.md).
- Leads (PRD L1, L2, L4, L6, L7): create, read, change with a merge patch, list with filters and search, status changes with their history, one open lead per address (backed by a unique index).
- The five option lists with their defaults (OL1).
- Pipelines and opportunities (PRD O1-O6): the `sales` pipeline installed on first use, pipelines and stages with their rules, opportunities for a company and/or a person (checked through the Parties Contracts), value and currency, further contacts, related documents, stage moves with their history, lost reasons and reopening with its own permission.
- `ICrm.CreateLeadAsync` in the Contracts (K1, first operation).

### Not yet built

Profiles and lifecycle stages (P1-P5) come with the next steps, then activities, mail, conversion, signals and rules, consent and erasure.
