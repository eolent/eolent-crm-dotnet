using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Crm.Domain;

/// <summary>The kinds of a pipeline stage (PRD O1).</summary>
public static class StageKinds
{
    /// <summary>The deal is being worked.</summary>
    public const string Open = "open";

    /// <summary>The deal was won.</summary>
    public const string Won = "won";

    /// <summary>The deal was lost.</summary>
    public const string Lost = "lost";

    /// <summary>Every kind.</summary>
    public static readonly string[] All = [Open, Won, Lost];

    /// <summary>Whether the kind closes an opportunity.</summary>
    public static bool IsClosed(string kind) => kind is Won or Lost;
}

/// <summary>A sequence of stages that opportunities move through (PRD O1). Never deleted (O4): renamed or turned off.</summary>
public sealed class Pipeline : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The name, unique within the tenant.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Whether new opportunities may be put into the pipeline.</summary>
    public bool Active { get; set; } = true;

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One stage of a pipeline: a name, a kind and the probability a deal starts with (PRD O1).</summary>
public sealed class PipelineStage : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The pipeline.</summary>
    public Guid PipelineId { get; set; }

    /// <summary>The name, unique within the pipeline.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>See <see cref="StageKinds"/>.</summary>
    public string Kind { get; set; } = StageKinds.Open;

    /// <summary>The default probability, 0 to 100: 100 for a won stage and 0 for a lost one.</summary>
    public int Probability { get; set; }

    /// <summary>The position in the pipeline, unique within it.</summary>
    public int SortOrder { get; set; }

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A deal with a company and/or a person, in a stage of a pipeline (PRD O2). Never deleted (O4).</summary>
public sealed class Opportunity : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The lower-case name the list search looks in. Cleared by erasure.</summary>
    [AuditIgnore]
    public string? SearchKey { get; set; }

    /// <summary>The Parties company, or null.</summary>
    public Guid? CompanyId { get; set; }

    /// <summary>The Parties person who is the main contact, or null.</summary>
    public Guid? PersonId { get; set; }

    /// <summary>The pipeline.</summary>
    public Guid PipelineId { get; set; }

    /// <summary>The stage, which belongs to the pipeline.</summary>
    public Guid StageId { get; set; }

    /// <summary>The value, or null. It is never converted between currencies (PRD O6).</summary>
    public decimal? Value { get; set; }

    /// <summary>The currency, ISO 4217; set whenever the value is.</summary>
    public string? Currency { get; set; }

    /// <summary>The expected close date.</summary>
    public DateOnly? ExpectedClose { get; set; }

    /// <summary>The probability, 0 to 100: the stage's at first, changeable while the opportunity is open.</summary>
    public int Probability { get; set; }

    /// <summary>The active user who owns the opportunity, or null.</summary>
    public Guid? OwnerId { get; set; }

    /// <summary>The code of the source, from the lead-source list.</summary>
    public string Source { get; set; } = "other";

    /// <summary>The lost reason code, set while the stage is lost.</summary>
    public string? LostReason { get; set; }

    /// <summary>When the opportunity was erased on a data-protection request (PRD D1), or null.</summary>
    public DateTimeOffset? ErasedAt { get; set; }

    /// <summary>When the opportunity was won or lost; cleared by a reopening (PRD O3).</summary>
    public DateTimeOffset? ClosedAt { get; set; }

    /// <summary>Who created it.</summary>
    public Guid? CreatedBy { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A further contact of an opportunity: a Parties person and the role they play there.</summary>
public sealed class OpportunityContact : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The opportunity.</summary>
    public Guid OpportunityId { get; set; }

    /// <summary>The Parties person.</summary>
    public Guid PersonId { get; set; }

    /// <summary>The role, as text.</summary>
    public string? Role { get; set; }
}

/// <summary>A document of another module that the opportunity points at (PRD O5): the CRM keeps no quotes or prices.</summary>
public sealed class OpportunityDocument : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The opportunity.</summary>
    public Guid OpportunityId { get; set; }

    /// <summary>The module of the document.</summary>
    public string Module { get; set; } = string.Empty;

    /// <summary>The entity type.</summary>
    public string EntityType { get; set; } = string.Empty;

    /// <summary>The entity id, as text.</summary>
    public string EntityId { get; set; } = string.Empty;

    /// <summary>A title to show.</summary>
    public string Title { get; set; } = string.Empty;
}

/// <summary>One move of an opportunity between stages, kept with the value at that time (PRD O3, Q2 to Q4).</summary>
public sealed class OpportunityStageChange : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The opportunity.</summary>
    public Guid OpportunityId { get; set; }

    /// <summary>The stage before, or null for the first row.</summary>
    public Guid? FromStageId { get; set; }

    /// <summary>The stage after.</summary>
    public Guid ToStageId { get; set; }

    /// <summary>When it happened.</summary>
    public DateTimeOffset ChangedAt { get; set; }

    /// <summary>Who moved it.</summary>
    public Guid? ChangedBy { get; set; }

    /// <summary>The lost reason code when the stage after is lost.</summary>
    public string? LostReason { get; set; }

    /// <summary>The value at that time.</summary>
    public decimal? Value { get; set; }

    /// <summary>The currency at that time.</summary>
    public string? Currency { get; set; }
}
