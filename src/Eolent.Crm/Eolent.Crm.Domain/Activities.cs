using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Crm.Domain;

/// <summary>The kinds of activity (PRD A1).</summary>
public static class ActivityKinds
{
    /// <summary>A phone call.</summary>
    public const string Call = "call";

    /// <summary>A meeting with a start and an end.</summary>
    public const string Meeting = "meeting";

    /// <summary>A task with a due time.</summary>
    public const string Task = "task";

    /// <summary>A note.</summary>
    public const string Note = "note";

    /// <summary>A logged e-mail (created by the mail steps, never by hand).</summary>
    public const string Email = "email";

    /// <summary>An entry another module wrote on a record's timeline (never created by hand and never listed among the activities).</summary>
    public const string Module = "module";

    /// <summary>The kinds a user creates.</summary>
    public static readonly string[] Manual = [Call, Meeting, Task, Note];
}

/// <summary>The kinds of record an activity can be linked to (PRD A2).</summary>
public static class RecordKinds
{
    /// <summary>A lead of this module.</summary>
    public const string Lead = "lead";

    /// <summary>A Parties person.</summary>
    public const string Person = "person";

    /// <summary>A Parties company.</summary>
    public const string Company = "company";

    /// <summary>An opportunity of this module.</summary>
    public const string Opportunity = "opportunity";

    /// <summary>A record of another module, named by module, entity type and entity id.</summary>
    public const string External = "external";

    /// <summary>The kinds that have an id of their own.</summary>
    public static readonly string[] WithId = [Lead, Person, Company, Opportunity];

    /// <summary>The key a link is unique by: <c>&lt;kind&gt;:&lt;id&gt;</c> or <c>external:&lt;module&gt;:&lt;entityType&gt;:&lt;entityId&gt;</c>.</summary>
    public static string Key(string kind, Guid? id, string? module, string? entityType, string? entityId)
        => kind == External ? $"external:{module}:{entityType}:{entityId}" : $"{kind}:{id:D}";
}

/// <summary>A call, meeting, task, note or logged e-mail, linked to one or more records (PRD A1, A2).</summary>
public sealed class Activity : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>See <see cref="ActivityKinds"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The subject.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>The subject in lower case, searched by lists.</summary>
    public string SearchKey { get; set; } = string.Empty;

    /// <summary>The body, up to 10,000 characters.</summary>
    public string? Body { get; set; }

    /// <summary>The active user who owns the activity; null for a logged inbound e-mail that no lead names an owner for.</summary>
    public Guid? OwnerId { get; set; }

    /// <summary>The time the timeline and the lists sort by: when a call or note happened, when a meeting starts, when a task is due.</summary>
    public DateTimeOffset At { get; set; }

    /// <summary>When a call or note happened.</summary>
    public DateTimeOffset? OccurredAt { get; set; }

    /// <summary>When a meeting starts.</summary>
    public DateTimeOffset? StartsAt { get; set; }

    /// <summary>When a meeting ends.</summary>
    public DateTimeOffset? EndsAt { get; set; }

    /// <summary>When a task is due.</summary>
    public DateTimeOffset? DueAt { get; set; }

    /// <summary>The location of a meeting.</summary>
    public string? Location { get; set; }

    /// <summary>When a task was marked done; null while it is open.</summary>
    public DateTimeOffset? DoneAt { get; set; }

    /// <summary>Who marked it done.</summary>
    public Guid? DoneBy { get; set; }

    /// <summary>For a <c>module</c> entry the module that wrote it (its name under <c>ICrm.ForModule</c>).</summary>
    public string? SourceModule { get; set; }

    /// <summary>For a <c>module</c> entry the module's own kind of event, for example <c>ticket.created</c>.</summary>
    public string? SourceKind { get; set; }

    /// <summary>For a <c>module</c> entry the key that makes a repeat the same entry: module, the module's record id and event id. Null for every other activity.</summary>
    public string? SourceKey { get; set; }

    /// <summary>For a <c>module</c> entry a link to the module's record, a relative path or an http(s) address.</summary>
    public string? Link { get; set; }

    /// <summary>For an <c>email</c> activity the logged message (PRD E1).</summary>
    public Guid? EmailMessageId { get; set; }

    /// <summary>When the reminder of a due task was sent; the reminder goes once (PRD A3).</summary>
    [AuditIgnore]
    public DateTimeOffset? ReminderSentAt { get; set; }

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

/// <summary>A record an activity belongs to (PRD A2).</summary>
public sealed class ActivityLink : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The activity.</summary>
    public Guid ActivityId { get; set; }

    /// <summary>See <see cref="RecordKinds"/>.</summary>
    public string RecordKind { get; set; } = string.Empty;

    /// <summary>The id of a lead, person, company or opportunity; null for an external record.</summary>
    public Guid? RecordId { get; set; }

    /// <summary>The module of an external record.</summary>
    public string? Module { get; set; }

    /// <summary>The entity type of an external record.</summary>
    public string? EntityType { get; set; }

    /// <summary>The entity id of an external record, as text.</summary>
    public string? EntityId { get; set; }

    /// <summary>See <see cref="RecordKinds.Key"/>; unique with the activity, so external links are covered too.</summary>
    public string RecordKey { get; set; } = string.Empty;
}

/// <summary>An attendee of a meeting: a person, a lead or a user.</summary>
public sealed class ActivityAttendee : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The activity.</summary>
    public Guid ActivityId { get; set; }

    /// <summary><c>person</c>, <c>lead</c> or <c>user</c>.</summary>
    public string AttendeeKind { get; set; } = string.Empty;

    /// <summary>The id of the attendee.</summary>
    public Guid AttendeeId { get; set; }
}
