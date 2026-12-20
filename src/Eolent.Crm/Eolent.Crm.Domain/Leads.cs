using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Crm.Domain;

/// <summary>The status names stored in the tables and shown by the API (PRD L2).</summary>
public static class LeadStatuses
{
    /// <summary>Not yet worked.</summary>
    public const string New = "new";

    /// <summary>Being worked.</summary>
    public const string Working = "working";

    /// <summary>Kept warm, not worked now.</summary>
    public const string Nurture = "nurture";

    /// <summary>Qualified.</summary>
    public const string Qualified = "qualified";

    /// <summary>Not a fit; needs a reason.</summary>
    public const string Disqualified = "disqualified";

    /// <summary>Final: made a person and a company in Parties (set only by conversion).</summary>
    public const string Converted = "converted";

    /// <summary>Final: merged into another lead (set only by merge).</summary>
    public const string Merged = "merged";

    /// <summary>The statuses a user sets directly.</summary>
    public static readonly string[] Settable = [New, Working, Nurture, Qualified, Disqualified];

    /// <summary>Whether the status is final: a final lead never changes (PRD L2).</summary>
    public static bool IsFinal(string status) => status is Converted or Merged;

    /// <summary>Whether a lead in this status counts as open for the one-open-lead-per-address rule (PRD L4): not converted, merged or disqualified.</summary>
    public static bool IsOpen(string status) => status is New or Working or Nurture or Qualified;

    /// <summary>
    /// Whether a user may move a lead from one settable status to another (PRD L2): the first four move freely; a disqualified lead goes back to <c>working</c> only; a status that is final never changes.
    /// </summary>
    public static bool CanMove(string from, string to)
    {
        if (IsFinal(from) || !Array.Exists(Settable, s => s == to))
        {
            return false;
        }

        return from == Disqualified ? to is Working or Disqualified : true;
    }
}

/// <summary>A person, and as text a company, that the team does not yet know well (PRD L1). Never deleted (PRD L7): disqualified, converted, merged or erased in place.</summary>
public sealed class Lead : ITenantScoped, IVersioned
{
    /// <summary>The identifier, a UUIDv7 from <c>IIdGenerator</c>.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant the row belongs to; the data layer stamps it and never lets it change.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The name of the person.</summary>
    public string? Name { get; set; }

    /// <summary>The e-mail address as given, trimmed.</summary>
    public string? Email { get; set; }

    /// <summary>The normalised address (lower case): what the duplicate check compares.</summary>
    [AuditIgnore]
    public string? EmailKey { get; set; }

    /// <summary>
    /// What the unique index on (tenant, marker) is over (PRD L4, X4): the normalised address while the lead is open and has one, otherwise <c>~</c> and the lead's id, which no other lead has. A unique index over a
    /// nullable column would count the nulls as equal on SQL Server, and a filter needs provider-specific text, so the marker is never null. Use <see cref="MarkerFor"/>; erasure clears the address and keeps the marker.
    /// </summary>
    [AuditIgnore]
    public string OpenMarker { get; set; } = string.Empty;

    /// <summary>The marker of a lead with this status and address key.</summary>
    public static string MarkerFor(Guid id, string status, string? emailKey) => emailKey is not null && LeadStatuses.IsOpen(status) ? emailKey : "~" + id.ToString("N");

    /// <summary>The lower-case text the list search looks in: name, address and company name. Cleared by erasure.</summary>
    [AuditIgnore]
    public string? SearchKey { get; set; }

    /// <summary>The phone number.</summary>
    public string? Phone { get; set; }

    /// <summary>The name of the company, as text.</summary>
    public string? Company { get; set; }

    /// <summary>An ISO 3166-1 alpha-2 country code.</summary>
    public string? Country { get; set; }

    /// <summary>The preferred language, a BCP 47 tag.</summary>
    public string? Language { get; set; }

    /// <summary>The code of the lead source, from the tenant's list.</summary>
    public string Source { get; set; } = "other";

    /// <summary>A free note.</summary>
    public string? Note { get; set; }

    /// <summary>The active user who owns the lead, or null (PRD L6).</summary>
    public Guid? OwnerId { get; set; }

    /// <summary>See <see cref="LeadStatuses"/>.</summary>
    public string Status { get; set; } = LeadStatuses.New;

    /// <summary>The code of the disqualification reason, from the tenant's list; set while the status is <c>disqualified</c>.</summary>
    public string? DisqualifyReason { get; set; }

    /// <summary>Who created the lead: a user, or the service that captured it.</summary>
    public Guid? CreatedBy { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The Parties person the lead became (PRD L5), stored as soon as the step is done so a repeated conversion finds it (X3).</summary>
    public Guid? ConvertedPersonId { get; set; }

    /// <summary>The Parties company the lead became, or null (PRD L5).</summary>
    public Guid? ConvertedCompanyId { get; set; }

    /// <summary>The Parties membership that links the converted person and company, or null (PRD L5).</summary>
    public Guid? ConvertedMembershipId { get; set; }

    /// <summary>The opportunity made by the conversion, or null (PRD L5).</summary>
    public Guid? ConvertedOpportunityId { get; set; }

    /// <summary>When the conversion finished; set with the status <c>converted</c>.</summary>
    public DateTimeOffset? ConvertedAt { get; set; }

    /// <summary>The lead this one was merged into (PRD I2); set with the status <c>merged</c>.</summary>
    public Guid? MergedIntoId { get; set; }

    /// <summary>When the merge happened; set with the status <c>merged</c>.</summary>
    public DateTimeOffset? MergedAt { get; set; }

    /// <summary>When the lead was erased on a data-protection request (PRD D1), or null.</summary>
    public DateTimeOffset? ErasedAt { get; set; }

    /// <summary>The sum of the live score entries, kept in step by the rules (PRD P5, RL3); 0 without any.</summary>
    [AuditIgnore]
    public int Score { get; set; }

    /// <summary>The concurrency token and the version the API shows; the data layer sets it on every change.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping that changes with every change: kept out of the change sets of the audit entries.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One change of a lead's status, kept with its time and who made it (PRD L2, A5). The first row of a lead has no previous status.</summary>
public sealed class LeadStatusChange : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The lead.</summary>
    public Guid LeadId { get; set; }

    /// <summary>The status before, or null for the first row.</summary>
    public string? FromStatus { get; set; }

    /// <summary>The status after.</summary>
    public string ToStatus { get; set; } = string.Empty;

    /// <summary>The disqualification reason code when the status after is <c>disqualified</c>.</summary>
    public string? Reason { get; set; }

    /// <summary>When it happened.</summary>
    public DateTimeOffset At { get; set; }

    /// <summary>Who made the change: a user or a service, or null for a change by the system or a rule.</summary>
    public Guid? By { get; set; }

    /// <summary>The rule that made the change, or null (PRD RL5).</summary>
    public Guid? RuleId { get; set; }

    /// <summary>The signal that fired that rule, or null.</summary>
    public Guid? SignalId { get; set; }
}
