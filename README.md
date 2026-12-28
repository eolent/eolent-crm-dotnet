# Eolent.Crm

The **CRM** add-on module of [Eolent](https://github.com/eolent/eolent): leads, the lifecycle of people and companies (on top of Parties), opportunities, activities and e-mail, fed by other modules and by the customer's own product. Open source and complete for a sales team; the commercial `crm-pro` add-on comes later. The plan is the hub's [CRM plan](https://github.com/eolent/strategy), the specification its [PRD](https://github.com/eolent/eolent/blob/main/docs/prd/crm.md) and [ERD](https://github.com/eolent/eolent/blob/main/docs/erd/crm.md).

> **Status: alpha.** First released from this repository as `0.2.0-alpha.14` (current: `0.2.0-alpha.19`), with the kernel's version (one version for all of Eolent, hub ADR 0024). While the version is `0.x` a breaking change is allowed but is recorded in the [CHANGELOG](CHANGELOG.md).

## Install

In an application made with `dotnet new eolent-saas` (or `eolent new`), with the kernel and Parties at the same version:

```xml
<!-- Directory.Packages.props -->
<PackageVersion Include="Eolent.Parties" Version="0.2.0-alpha.19" />
<PackageVersion Include="Eolent.Crm" Version="0.2.0-alpha.19" />

<!-- the host project -->
<PackageReference Include="Eolent.Parties" />
<PackageReference Include="Eolent.Crm" />
```

The module needs the `files` module (message bodies): add `FilesModule` before `CrmModule` and build the files tables (see the [CHANGELOG](CHANGELOG.md)).

| Version of `Eolent.Crm` | Kernel (`Eolent.Kernel*`) | Parties (`Eolent.Parties*`) |
|---|---|---|
| `0.2.0-alpha.19` | `>=0.2.0-alpha.19 <0.3.0` | `>=0.2.0-alpha.19 <0.3.0` |
| `0.2.0-alpha.18` | `>=0.2.0-alpha.18 <0.3.0` | `>=0.2.0-alpha.18 <0.3.0` |
| `0.2.0-alpha.17` | `>=0.2.0-alpha.17 <0.3.0` | `>=0.2.0-alpha.17 <0.3.0` |
| `0.2.0-alpha.15` | `>=0.2.0-alpha.15 <0.3.0` | `>=0.2.0-alpha.14 <0.3.0` |
| `0.2.0-alpha.14` | `>=0.2.0-alpha.14 <0.3.0` | `>=0.2.0-alpha.14 <0.3.0` |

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
dotnet restore && dotnet build && dotnet test --filter "Category!=Database"
```

Apache-2.0. See [AGENTS.md](AGENTS.md) and [CONTRIBUTING.md](CONTRIBUTING.md).
