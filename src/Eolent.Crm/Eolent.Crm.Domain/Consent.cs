using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Tenants;

namespace Eolent.Crm.Domain;

/// <summary>The lawful bases a consent record can name (PRD C1).</summary>
public static class ConsentBases
{
    /// <summary>The person consented.</summary>
    public const string Consent = "consent";

    /// <summary>A legitimate interest applies.</summary>
    public const string LegitimateInterest = "legitimateInterest";

    /// <summary>A contract applies.</summary>
    public const string Contract = "contract";

    /// <summary>Every basis.</summary>
    public static readonly string[] All = [Consent, LegitimateInterest, Contract];
}

/// <summary>The reasons an address is suppressed (PRD C2).</summary>
public static class SuppressionReasons
{
    /// <summary>The person unsubscribed.</summary>
    public const string Unsubscribed = "unsubscribed";

    /// <summary>The address bounced.</summary>
    public const string Bounced = "bounced";

    /// <summary>The person complained.</summary>
    public const string Complained = "complained";

    /// <summary>Someone added it by hand.</summary>
    public const string Manual = "manual";

    /// <summary>Every reason.</summary>
    public static readonly string[] All = [Unsubscribed, Bounced, Complained, Manual];
}

/// <summary>Whether, for one address and one purpose, the person consented or another lawful basis applies (PRD C1). Kept per address, so nothing moves when a lead is converted. A withdrawal sets <see cref="WithdrawnAt"/>; a new consent is a new row.</summary>
public sealed class ConsentRecord : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The normalised address.</summary>
    [AuditIgnore]
    public string AddressKey { get; set; } = string.Empty;

    /// <summary>The purpose, such as <c>newsletter</c>, <c>product-updates</c> or <c>sales</c>.</summary>
    public string Purpose { get; set; } = string.Empty;

    /// <summary>See <see cref="ConsentBases"/>.</summary>
    public string Basis { get; set; } = ConsentBases.Consent;

    /// <summary>When it was given.</summary>
    public DateTimeOffset GivenAt { get; set; }

    /// <summary>Where it came from, such as a form or a page.</summary>
    public string? Source { get; set; }

    /// <summary>When it was withdrawn, or null while it is in force.</summary>
    public DateTimeOffset? WithdrawnAt { get; set; }
}

/// <summary>An address that must not receive messages that are not one-to-one (PRD C2). Personal data: removed by erasure.</summary>
public sealed class Suppression : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The normalised address; unique within the tenant.</summary>
    [AuditIgnore]
    public string AddressKey { get; set; } = string.Empty;

    /// <summary>See <see cref="SuppressionReasons"/>.</summary>
    public string Reason { get; set; } = SuppressionReasons.Manual;

    /// <summary>When it was added.</summary>
    public DateTimeOffset AddedAt { get; set; }

    /// <summary>The user who added it, or null when the address did it itself.</summary>
    public Guid? AddedBy { get; set; }
}
