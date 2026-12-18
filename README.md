# Eolent.Crm

The **CRM** add-on module of [Eolent](https://github.com/eolent/eolent): leads, the lifecycle of people and companies (on top of Parties), opportunities, activities and e-mail, fed by other modules and by the customer's own product. Open source and complete for a sales team; the commercial `crm-pro` add-on comes later. The plan is the hub's [CRM plan](https://github.com/eolent/strategy), the specification its [PRD](https://github.com/eolent/eolent/blob/main/docs/prd/crm.md) and [ERD](https://github.com/eolent/eolent/blob/main/docs/erd/crm.md).

> **Status: under construction, not released.** This repository is private and builds the kernel from source until the kernel release that has the mail contract is on nuget.org. [docs/before-release.md](docs/before-release.md) says exactly what to change at the release. Built so far: leads, their status and the five option lists; the rest follows step by step (CHANGELOG).

## Use it in an application

```csharp
modules.AddModule(new CrmModule());   // inside AddEolent; needs the identity module, and optionally mail
app.MapEolentCrm();
```

Other modules and the customer's own product create leads through the Contracts:

```csharp
await crm.CreateLeadAsync(new NewLead("Ada Lovelace", "ada@example.com", Source: "product"), ct);
```

## Develop

```bash
build/kernel-from-source.sh <path to a checkout of eolent-dotnet>   # TEMPORARY, see docs/before-release.md
dotnet restore && dotnet build && dotnet test --filter "Category!=Database"
```

Apache-2.0. See [AGENTS.md](AGENTS.md) and [CONTRIBUTING.md](CONTRIBUTING.md).
