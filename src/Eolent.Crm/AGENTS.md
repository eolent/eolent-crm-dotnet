# AGENTS.md: the Crm module

Read the repository's [AGENTS.md](../../AGENTS.md) first. The specification is the hub's PRD `docs/prd/crm.md` and ERD `docs/erd/crm.md`; the plan is built in steps (CHANGELOG says what exists).

## What it does

Leads (a person, and as text a company, that the team does not yet know well), their status and history, five option lists a tenant keeps, and later profiles, opportunities, activities, mail, conversion into Parties, signals and rules, consent and erasure.

## Layers

| Project | Holds | References |
|---|---|---|
| `Eolent.Crm.Domain` | the tables' classes (`Lead`, `LeadStatusChange`, `OptionValue`, `Pipeline`, `PipelineStage`, `Opportunity` and its contacts, documents and stage changes), status and option-kind names, the status rules | the kernel |
| `Eolent.Crm.Contracts` | `ICrm` and what other modules may use | nothing |
| `Eolent.Crm.Application` | `LeadService`, `OptionService`, `PipelineService`, `OpportunityService`, `CrmTransactions`, the store interfaces, `MergePatch`, the error codes | Domain, Contracts |
| `Eolent.Crm.Infrastructure` | `CrmModel` (tables `crm_*`), the EF stores | Application, Domain, Contracts |
| `Eolent.Crm.Api` | `module.json`, `CrmModule`, `MapEolentCrm()`, `i18n/` (en, cs) | Application, Infrastructure, Contracts |
| `Eolent.Crm` | the package that references the layers | |

## Rules that are easy to break

1. **One open lead per address** is backed by the unique index on `Lead.OpenMarker` (the normalised address while the lead is open, null otherwise). Every change of status, address or erasure keeps the marker in step; never set it by hand elsewhere.
2. **Events carry ids only**, never an address, a name, a subject or a note (PRD AU2). Never log those either.
3. **A converted or merged lead is final** and refuses every change (`Crm.Leads.Final`); a lead is never deleted (L7).
4. **Option lists are installed on first read** with the defaults; a value in use is deactivated, never removed; a code never changes.
5. **Every change needs `If-Match`** and every creation takes an idempotency key (X1, X2).
6. After changing an endpoint run the tests with `EOLENT_UPDATE_MANIFESTS=1` and `EOLENT_UPDATE_OPENAPI=1` as the repository guide says, and commit both files.
7. **Opportunities check Parties through its Contracts** (`ICompanyLookup`, `IPersonLookup`, active and not erased) and keep only ids. A stage move is the one place that decides won, lost and reopening (O3); leaving a closed stage needs `Crm.Opportunities.Reopen`.
8. **Use cases that two requests may race on run in `CrmTransactions.RunAsync`** (a serialisable transaction repeated after a unique violation); a request that loads a record first installs the defaults it may need before loading it, because a repeat clears the change tracker.
