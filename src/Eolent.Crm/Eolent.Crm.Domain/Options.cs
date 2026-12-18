using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Crm.Domain;

/// <summary>The five lists a tenant keeps (PRD OL1); each value has a code and is deactivated, not deleted, when in use.</summary>
public static class OptionKinds
{
    /// <summary>Where a person or company stands with us.</summary>
    public const string LifecycleStage = "lifecycle-stage";

    /// <summary>Where a lead comes from.</summary>
    public const string LeadSource = "lead-source";

    /// <summary>Why a lead was disqualified.</summary>
    public const string DisqualifyReason = "disqualify-reason";

    /// <summary>Why an opportunity was lost.</summary>
    public const string LostReason = "lost-reason";

    /// <summary>The kinds of fact the customer's own product records.</summary>
    public const string SignalKind = "signal-kind";

    /// <summary>Every kind.</summary>
    public static readonly string[] All = [LifecycleStage, LeadSource, DisqualifyReason, LostReason, SignalKind];

    /// <summary>The values a tenant starts with (PRD OL1, S4): the module installs them the first time the list is read, so it works at once.</summary>
    public static string[] Defaults(string kind) => kind switch
    {
        LifecycleStage => ["lead", "active", "qualified", "customer", "former-customer"],
        LeadSource => ["web", "import", "referral", "event", "product", "other"],
        DisqualifyReason => ["not-a-fit", "no-budget", "no-response", "duplicate", "other"],
        LostReason => ["price", "competitor", "no-decision", "no-budget", "other"],
        SignalKind => ["signed-up", "first-deploy", "plan-changed", "production-requested", "left", "inactive"],
        _ => [],
    };
}

/// <summary>One value of an option list (PRD OL1). The names are kept per culture as a JSON object.</summary>
public sealed class OptionValue : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>See <see cref="OptionKinds"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The code, lower case with hyphens; unique within the tenant and the kind.</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>The display names by culture, a JSON object such as <c>{"en":"Referral"}</c>.</summary>
    public string Names { get; set; } = "{}";

    /// <summary>The position in the list.</summary>
    public int Position { get; set; }

    /// <summary>Whether the value can be chosen; an inactive value stays on the records that have it.</summary>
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
