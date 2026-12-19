using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Crm.Domain;

/// <summary>The kinds of rule (PRD RL1).</summary>
public static class RuleKinds
{
    /// <summary>Adds points to a lead or party (RL3).</summary>
    public const string Score = "score";

    /// <summary>Picks an owner for a lead (RL4).</summary>
    public const string Assign = "assign";

    /// <summary>Moves a lead's status (RL5).</summary>
    public const string Stage = "stage";

    /// <summary>Sends one template after a delay (RL6).</summary>
    public const string Nurture = "nurture";

    /// <summary>Every kind.</summary>
    public static readonly string[] All = [Score, Assign, Stage, Nurture];
}

/// <summary>What a rule reacts to (PRD RL2).</summary>
public static class RuleTriggers
{
    /// <summary>A lead was created.</summary>
    public const string LeadCreated = "leadCreated";

    /// <summary>A lead's status changed.</summary>
    public const string StatusChanged = "statusChanged";

    /// <summary>A signal was recorded.</summary>
    public const string Signal = "signal";

    /// <summary>Every trigger.</summary>
    public static readonly string[] All = [LeadCreated, StatusChanged, Signal];
}

/// <summary>A rule: data that a tenant administrator keeps, not code (PRD RL1).</summary>
public sealed class Rule : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>See <see cref="RuleKinds"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The name, unique within the tenant.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The order rules are evaluated in.</summary>
    public int SortOrder { get; set; }

    /// <summary>Whether the rule runs.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The condition, a JSON object (see the rule guide).</summary>
    public string Condition { get; set; } = "{}";

    /// <summary>The action, a JSON object whose shape depends on <see cref="Kind"/>.</summary>
    public string Action { get; set; } = "{}";

    /// <summary>Why the module switched the rule off (PRD RL7), or null.</summary>
    public string? DisabledReason { get; set; }

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Points a rule added to a lead or party, named by its rule and trigger so "why is this 60" has an answer (PRD RL3, P5). Written once.</summary>
public sealed class ScoreEntry : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary><c>lead:&lt;id&gt;</c>, <c>person:&lt;id&gt;</c> or <c>company:&lt;id&gt;</c>.</summary>
    public string TargetKey { get; set; } = string.Empty;

    /// <summary>The lead, or null for a party.</summary>
    public Guid? LeadId { get; set; }

    /// <summary>The rule that added the points.</summary>
    public Guid RuleId { get; set; }

    /// <summary>The points, positive or negative.</summary>
    public int Points { get; set; }

    /// <summary>The signal or event that fired it, such as <c>signal:&lt;id&gt;</c>.</summary>
    public string TriggerKey { get; set; } = string.Empty;

    /// <summary>When the entry was made.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When the points stop counting, or null when they do not decay.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>When the expiry of these points was taken out of the lead's score by the expiry job; null while it has not been.</summary>
    public DateTimeOffset? ExpiryAppliedAt { get; set; }
}

/// <summary>A rule fired once for a trigger and a target (PRD RL2): unique, so a repeat of the trigger does nothing more.</summary>
public sealed class RuleFiring : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The rule.</summary>
    public Guid RuleId { get; set; }

    /// <summary>The trigger.</summary>
    public string TriggerKey { get; set; } = string.Empty;

    /// <summary>The target, as on <see cref="ScoreEntry.TargetKey"/>.</summary>
    public string TargetKey { get; set; } = string.Empty;

    /// <summary>When it fired.</summary>
    public DateTimeOffset FiredAt { get; set; }
}

/// <summary>Who a round-robin rule assigned last (PRD RL4): one row per rule.</summary>
public sealed class AssignmentCursor : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The rule; unique.</summary>
    public Guid RuleId { get; set; }

    /// <summary>The user assigned last.</summary>
    public Guid LastAssignedUserId { get; set; }

    /// <summary>When.</summary>
    public DateTimeOffset LastAssignedAt { get; set; }
}
