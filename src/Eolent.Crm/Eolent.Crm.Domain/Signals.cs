using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Tenants;

namespace Eolent.Crm.Domain;

/// <summary>A fact the customer's own product (or another module) recorded about a lead, a person or a company (PRD S1, S2). Written once and never changed. The erasure steps (D1, D2) will clear <see cref="Data"/> and remove the signals of an erased lead or party when they are built; until then they stay.</summary>
public sealed class Signal : ITenantScoped
{
    /// <summary>The identifier, a UUIDv7 from <c>IIdGenerator</c>.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>A code from the tenant's list of signal kinds (S4).</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>When the fact happened.</summary>
    public DateTimeOffset OccurredAt { get; set; }

    /// <summary>The caller's own id of the fact: unique per kind, so a repeat is the same signal (S1).</summary>
    public string ExternalId { get; set; } = string.Empty;

    /// <summary>The lead it is about; exactly one of the three subjects is set.</summary>
    public Guid? LeadId { get; set; }

    /// <summary>The Parties person it is about.</summary>
    public Guid? PersonId { get; set; }

    /// <summary>The Parties company it is about.</summary>
    public Guid? CompanyId { get; set; }

    /// <summary>A small JSON object (at most 4 KiB) with what the caller sends; the module never copies it into events (S2).</summary>
    [AuditIgnore]
    public string? Data { get; set; }

    /// <summary>When the signal was stored.</summary>
    public DateTimeOffset RecordedAt { get; set; }

    /// <summary>The user or service that recorded it.</summary>
    public Guid? RecordedBy { get; set; }
}
