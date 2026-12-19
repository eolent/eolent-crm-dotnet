using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Crm.Domain;

/// <summary>The CRM's facts about one Parties person or company (PRD P1): owner and lifecycle stage. Tags and score are kept apart and read with it. It is created the first time something is set.</summary>
public sealed class CrmProfile : ITenantScoped, IVersioned
{
    /// <summary>The identifier, a UUIDv7 from <c>IIdGenerator</c>.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary><c>person</c> or <c>company</c>.</summary>
    public string PartyKind { get; set; } = string.Empty;

    /// <summary>A Parties id (no foreign key).</summary>
    public Guid PartyId { get; set; }

    /// <summary>The owner, an active user (PRD P2).</summary>
    public Guid? OwnerId { get; set; }

    /// <summary>A code from the tenant's list of lifecycle stages (PRD P3).</summary>
    public string? LifecycleStage { get; set; }

    /// <summary>True while the party is deactivated (PRD D2): left out of lists unless asked for.</summary>
    public bool Hidden { get; set; }

    /// <summary>When the party's erasure cleared the profile.</summary>
    public DateTimeOffset? ErasedAt { get; set; }

    /// <summary>When the profile was created.</summary>
    [AuditIgnore]
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token and the version the API shows; the data layer sets it on every change.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One change of a profile's lifecycle stage, kept for ever (PRD P3).</summary>
public sealed class StageChange : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The profile.</summary>
    public Guid ProfileId { get; set; }

    /// <summary>The stage it left, null for the first.</summary>
    public string? FromStage { get; set; }

    /// <summary>The stage it entered.</summary>
    public string ToStage { get; set; } = string.Empty;

    /// <summary>When it moved.</summary>
    public DateTimeOffset ChangedAt { get; set; }

    /// <summary>The user; null when a rule did it.</summary>
    public Guid? ChangedBy { get; set; }

    /// <summary>The rule that did it.</summary>
    public Guid? RuleId { get; set; }

    /// <summary>The signal that fired the rule.</summary>
    public Guid? SignalId { get; set; }
}

/// <summary>A tag on a lead, an opportunity, a person or a company (PRD P4). Created by use; matched without regard to case and accents.</summary>
public sealed class Tag : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary><c>lead</c>, <c>opportunity</c>, <c>person</c> or <c>company</c>.</summary>
    public string RecordKind { get; set; } = string.Empty;

    /// <summary>The record.</summary>
    public Guid RecordId { get; set; }

    /// <summary>As typed.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>Lower case, without accents: what tags are compared by.</summary>
    public string LabelKey { get; set; } = string.Empty;
}
