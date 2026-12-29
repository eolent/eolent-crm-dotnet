using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Contracts;
using Eolent.Crm.Domain;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Parties.Contracts;

namespace Eolent.Crm.Application;

/// <summary>The position after which the next page starts: activities and timelines sort by time, newest first.</summary>
/// <param name="At">The time of the last item.</param>
/// <param name="Id">The id of the last item.</param>
/// <param name="Rank">In a timeline the source of the last item (activity 0, status change 1, stage change 2, signal 3): items of one time are ordered by source, then by the order the database gives within it, so a page boundary is exact on every provider.</param>
public sealed record ActivityPosition(DateTimeOffset At, Guid Id, int Rank = 0);

/// <summary>What a list of activities is narrowed by.</summary>
/// <param name="Kind">One kind, or null.</param>
/// <param name="OwnerId">One owner, or null.</param>
/// <param name="State">For tasks: <c>open</c> or <c>done</c>; null for all.</param>
/// <param name="RecordKey">One linked record (<see cref="RecordKinds.Key"/>), or null.</param>
/// <param name="Text">A text searched in the subject.</param>
public sealed record ActivityFilter(string? Kind, Guid? OwnerId, string? State, string? RecordKey, string? Text);

/// <summary>A page of activities, newest first.</summary>
public sealed record ActivityPage(IReadOnlyList<Activity> Items, bool HasMore);

/// <summary>A record to link an activity to (PRD A2).</summary>
/// <param name="Kind">A kind of <see cref="RecordKinds"/>.</param>
/// <param name="RecordId">The id of a lead, person, company or opportunity.</param>
/// <param name="Module">The module of an external record.</param>
/// <param name="EntityType">The entity type of an external record.</param>
/// <param name="EntityId">The entity id of an external record.</param>
public sealed record LinkInput(string? Kind, Guid? RecordId = null, string? Module = null, string? EntityType = null, string? EntityId = null);

/// <summary>An attendee of a meeting.</summary>
/// <param name="Kind"><c>person</c>, <c>lead</c> or <c>user</c>.</param>
/// <param name="Id">The id.</param>
public sealed record AttendeeInput(string? Kind, Guid? Id);

/// <summary>What a client sends to create an activity (PRD A1).</summary>
public sealed record NewActivity(
    string? Kind,
    string? Subject,
    string? Body = null,
    Guid? OwnerId = null,
    DateTimeOffset? OccurredAt = null,
    DateTimeOffset? StartsAt = null,
    DateTimeOffset? EndsAt = null,
    DateTimeOffset? DueAt = null,
    string? Location = null,
    IReadOnlyList<LinkInput>? Links = null,
    IReadOnlyList<AttendeeInput>? Attendees = null);

/// <summary>An activity with its links and attendees.</summary>
public sealed record ActivityView(Activity Activity, IReadOnlyList<ActivityLink> Links, IReadOnlyList<ActivityAttendee> Attendees);

/// <summary>One item of a timeline (PRD A5).</summary>
/// <param name="Type"><c>activity</c>, <c>leadStatus</c>, <c>opportunityStage</c> or <c>signal</c>.</param>
/// <param name="Id">The id of the activity or the change.</param>
/// <param name="At">When it happened.</param>
/// <param name="Kind">For an activity its kind.</param>
/// <param name="Subject">For an activity its subject.</param>
/// <param name="From">For a change the status or stage before.</param>
/// <param name="To">For a change the status or stage after.</param>
/// <param name="Reason">For a change the reason code, if any.</param>
/// <param name="By">Who did it, if known.</param>
public sealed record TimelineItem(string Type, Guid Id, DateTimeOffset At, string? Kind, string? Subject, string? From, string? To, string? Reason, Guid? By)
{
    /// <summary>For an entry another module wrote (kind <c>module</c>) the module.</summary>
    public string? Module { get; init; }

    /// <summary>For such an entry the module's own kind of event.</summary>
    public string? SourceKind { get; init; }

    /// <summary>For such an entry the link to the module's record.</summary>
    public string? Link { get; init; }

    /// <summary>The source of the item, for the order of items of one time.</summary>
    public int Rank => Type switch { "activity" => 0, "leadStatus" => 1, "opportunityStage" => 2, _ => 3 };
}

/// <summary>A page of a timeline, newest first.</summary>
public sealed record TimelinePage(IReadOnlyList<TimelineItem> Items, bool HasMore);

/// <summary>The persistence the activity use cases need.</summary>
public interface IActivityStore
{
    /// <summary>One tracked activity, or null.</summary>
    Task<Activity?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>A page of activities.</summary>
    Task<ActivityPage> ListAsync(ActivityFilter filter, int limit, ActivityPosition? after, CancellationToken cancellationToken, bool descending = true);

    /// <summary>How many activities match.</summary>
    Task<int> CountAsync(ActivityFilter filter, CancellationToken cancellationToken);

    /// <summary>The links, tracked.</summary>
    Task<IReadOnlyList<ActivityLink>> GetLinksAsync(Guid activityId, CancellationToken cancellationToken);

    /// <summary>Every link to one record (its <see cref="RecordKinds.Key"/>), tracked.</summary>
    Task<IReadOnlyList<ActivityLink>> GetLinksToRecordAsync(string recordKey, CancellationToken cancellationToken);

    /// <summary>The ids of the activities that have a link to one record.</summary>
    Task<IReadOnlySet<Guid>> GetLinkedActivityIdsAsync(string recordKey, CancellationToken cancellationToken);

    /// <summary>The attendees, tracked.</summary>
    Task<IReadOnlyList<ActivityAttendee>> GetAttendeesAsync(Guid activityId, CancellationToken cancellationToken);

    /// <summary>Open tasks that are due and have had no reminder, oldest first.</summary>
    Task<IReadOnlyList<Activity>> GetDueTasksAsync(DateTimeOffset now, int max, CancellationToken cancellationToken);

    /// <summary>
    /// The next step of each record (PRD A4): the earliest open task not yet due, or the earliest meeting that has not started, linked to the record. Records without one are not in the result.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTimeOffset>> GetNextStepsAsync(IReadOnlyCollection<string> recordKeys, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The entry of a module with this key (module, record id, event id), or null.</summary>
    Task<Activity?> FindBySourceKeyAsync(string sourceKey, CancellationToken cancellationToken);

    /// <summary>Timeline items of one record before a position, newest first, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<TimelineItem>> GetTimelineAsync(string recordKey, ActivityPosition? before, int limit, bool includeSignals, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new activity.</summary>
    void Add(Activity activity);

    /// <summary>Starts tracking a link.</summary>
    void Add(ActivityLink link);

    /// <summary>Starts tracking an attendee.</summary>
    void Add(ActivityAttendee attendee);

    /// <summary>Removes an activity.</summary>
    void Remove(Activity activity);

    /// <summary>Removes a link.</summary>
    void Remove(ActivityLink link);

    /// <summary>Removes an attendee.</summary>
    void Remove(ActivityAttendee attendee);
}

/// <summary>The data of the events of an activity: ids only (PRD AU2).</summary>
/// <param name="ActivityId">The activity.</param>
public sealed record ActivityEventData(Guid ActivityId);

/// <summary>The activity use cases (PRD A1 to A3, A5, A6).</summary>
public sealed class ActivityService(
    IActivityStore store,
    ILeadStore leads,
    IOpportunityStore opportunities,
    ICompanyLookup companies,
    IPersonLookup people,
    IPrincipalDirectory directory,
    ICallerAccessor callers,
    IPermissionChecker permissions,
    IUnitOfWork unit,
    IOutbox outbox,
    IAuditTrail audit,
    IIdGenerator ids,
    TimeProvider time,
    Microsoft.Extensions.Logging.ILogger<ActivityService> log)
{
    /// <summary>The names an activity patch may carry.</summary>
    public static IReadOnlyList<string> PatchNames { get; } = ["subject", "body", "ownerId", "location", "occurredAt", "startsAt", "endsAt", "dueAt"];

    private const string Module = "crm";
    private const string Entity = "Activity";
    private const int MaxLinks = 20;
    private const int MaxAttendees = 50;

    /// <summary>Creates an activity with its links and attendees (PRD A1, A2).</summary>
    public Task<ActivityView> CreateAsync(NewActivity request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CrmTransactions.RunAsync(unit, async token =>
        {
            var kind = CrmText.Clean(request.Kind);
            if (kind is null || !ActivityKinds.Manual.Contains(kind))
            {
                throw new EolentValidationException([ValidationItem.Invalid("kind")]);
            }

            var now = time.GetUtcNow();
            var activity = new Activity { Id = ids.NewId(), Kind = kind, CreatedBy = callers.Current?.Id, CreatedAt = now, UpdatedAt = now };
            Fill(activity, request.Subject, request.Body, request.Location, request.OccurredAt, request.StartsAt, request.EndsAt, request.DueAt, now);
            var caller = callers.Current?.Id;
            activity.OwnerId = request.OwnerId is { } given ? await ActiveUserAsync(given, token).ConfigureAwait(false) : await DefaultOwnerAsync(caller, token).ConfigureAwait(false);
            var links = await CheckLinksAsync(request.Links, token).ConfigureAwait(false);
            var attendees = await CheckAttendeesAsync(kind, request.Attendees, token).ConfigureAwait(false);
            store.Add(activity);
            AddLinks(activity.Id, links);
            foreach (var attendee in attendees)
            {
                store.Add(new ActivityAttendee { Id = ids.NewId(), ActivityId = activity.Id, AttendeeKind = attendee.Kind!, AttendeeId = attendee.Id!.Value });
            }

            audit.RecordAction(Module, Entity, activity.Id.ToString(), "create");
            outbox.Publish(CrmEvents.ActivityCreated, new ActivityEventData(activity.Id), activity.Id.ToString());
            await unit.CommitAsync(token).ConfigureAwait(false);
            return await ViewAsync(activity, token).ConfigureAwait(false);
        }, cancellationToken);
    }

    /// <summary>
    /// Writes an entry of another module on the timeline of a contact (PRD K1, M4): an activity of kind <c>module</c> linked to the contact only, so that a merge moves it, a conversion carries it and the erasure of
    /// the contact removes it. A repeat of the same module, record and event writes nothing and returns the id of the first entry, whatever contact it is on now.
    /// </summary>
    public Task<Guid> AppendModuleEntryAsync(string moduleName, CrmRecordRef contact, CrmTimelineAppend entry, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleName);
        ArgumentNullException.ThrowIfNull(contact);
        ArgumentNullException.ThrowIfNull(entry);
        var recordId = CrmText.Clean(entry.RecordId);
        var eventId = CrmText.Clean(entry.EventId);
        var kind = CrmText.Clean(entry.Kind);
        var title = CrmText.Clean(entry.Title);
        var link = CrmText.Clean(entry.Link);
        var invalid = new List<ValidationItem>();
        if (recordId is null || recordId.Length > 128 || recordId.Any(char.IsControl) || recordId.Contains(':', StringComparison.Ordinal))
        {
            invalid.Add(ValidationItem.Invalid("recordId"));
        }

        if (eventId is null || eventId.Length > 128 || eventId.Any(char.IsControl) || eventId.Contains(':', StringComparison.Ordinal))
        {
            invalid.Add(ValidationItem.Invalid("eventId"));
        }

        if (kind is null || kind.Length > 100 || kind.Any(char.IsControl))
        {
            invalid.Add(ValidationItem.Invalid("kind"));
        }

        if (title is null || title.Length > 255 || title.Any(char.IsControl))
        {
            invalid.Add(ValidationItem.Invalid("title"));
        }

        // A relative path of the module's own screens or an http(s) address: never a script or another scheme.
        if (link is not null && (link.Length > 500 || link.Any(char.IsControl) || !(link.StartsWith('/') && !(link.Length > 1 && link[1] is '/' or '\\') || Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")))
        {
            invalid.Add(ValidationItem.Invalid("link"));
        }

        if (invalid.Count > 0)
        {
            throw new EolentValidationException(invalid);
        }

        var sourceKey = moduleName + ":" + recordId + ":" + eventId;
        return CrmTransactions.RunAsync(unit, async token =>
        {
            if (await store.FindBySourceKeyAsync(sourceKey, token).ConfigureAwait(false) is { } first)
            {
                return first.Id;
            }

            var links = await CheckLinksAsync([new LinkInput(contact.Kind, contact.Id)], token).ConfigureAwait(false);
            var now = time.GetUtcNow();
            var at = entry.OccurredAt ?? now;
            var activity = new Activity
            {
                Id = ids.NewId(),
                Kind = ActivityKinds.Module,
                Subject = title!,
                SearchKey = title!.ToLowerInvariant(),
                At = at,
                OccurredAt = at,
                SourceModule = moduleName,
                SourceKind = kind,
                SourceKey = sourceKey,
                Link = link,
                CreatedBy = callers.Current?.Id,
                CreatedAt = now,
                UpdatedAt = now,
            };
            store.Add(activity);
            AddLinks(activity.Id, links);
            audit.RecordAction(Module, Entity, activity.Id.ToString(), "create");
            await unit.CommitAsync(token).ConfigureAwait(false);
            return activity.Id;
        }, cancellationToken);
    }

    /// <summary>One activity, or a not found error.</summary>
    public async Task<Activity> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>The activity with its links and attendees.</summary>
    public async Task<ActivityView> ViewAsync(Activity activity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(activity);
        return new ActivityView(activity, await store.GetLinksAsync(activity.Id, cancellationToken).ConfigureAwait(false), await store.GetAttendeesAsync(activity.Id, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>A page of activities.</summary>
    public Task<ActivityPage> ListAsync(ActivityFilter filter, int limit, ActivityPosition? after, CancellationToken cancellationToken, bool descending = true) => store.ListAsync(filter, limit, after, cancellationToken, descending);

    /// <summary>How many activities match.</summary>
    public Task<int> CountAsync(ActivityFilter filter, CancellationToken cancellationToken) => store.CountAsync(filter, cancellationToken);

    /// <summary>Changes an activity by a merge patch; the kind never changes (PRD A1).</summary>
    public async Task UpdateAsync(Activity activity, MergePatch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(patch);
        RequireEditable(activity);
        Fill(
            activity,
            patch.Apply("subject", activity.Subject),
            patch.Apply("body", activity.Body),
            patch.Apply("location", activity.Location),
            patch.Has("occurredAt") ? ReadTime(patch.Apply("occurredAt", null), "occurredAt") : activity.OccurredAt,
            patch.Has("startsAt") ? ReadTime(patch.Apply("startsAt", null), "startsAt") : activity.StartsAt,
            patch.Has("endsAt") ? ReadTime(patch.Apply("endsAt", null), "endsAt") : activity.EndsAt,
            patch.Has("dueAt") ? ReadTime(patch.Apply("dueAt", null), "dueAt") : activity.DueAt,
            time.GetUtcNow());
        if (patch.Has("ownerId"))
        {
            activity.OwnerId = ReadId(patch.Apply("ownerId", null)) is { } owner ? await ActiveUserAsync(owner, cancellationToken).ConfigureAwait(false) : throw new EolentValidationException([ValidationItem.Required("ownerId")]);
        }

        // A task that now falls due later is reminded again.
        if (patch.Has("dueAt") && activity.DueAt > time.GetUtcNow())
        {
            activity.ReminderSentAt = null;
        }

        Touch(activity, "update");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Replaces the links of an activity (PRD A2).</summary>
    public async Task ReplaceLinksAsync(Activity activity, IReadOnlyList<LinkInput>? links, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(activity);
        RequireEditable(activity);
        var wanted = await CheckLinksAsync(links, cancellationToken).ConfigureAwait(false);
        var existing = (await store.GetLinksAsync(activity.Id, cancellationToken).ConfigureAwait(false)).ToDictionary(static l => l.RecordKey);
        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in wanted)
        {
            var key = KeyOf(link);
            keep.Add(key);
            if (!existing.ContainsKey(key))
            {
                AddLinks(activity.Id, [link]);
            }
        }

        foreach (var (key, link) in existing)
        {
            if (!keep.Contains(key))
            {
                store.Remove(link);
            }
        }

        Touch(activity, "set-links");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Marks a task done, or opens it again (PRD A3).</summary>
    public async Task SetDoneAsync(Activity activity, bool done, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(activity);
        if (activity.Kind != ActivityKinds.Task)
        {
            throw EolentException.Of(CrmErrors.NotATask, 422);
        }

        if (done == (activity.DoneAt is not null))
        {
            return;
        }

        activity.DoneAt = done ? time.GetUtcNow() : null;
        activity.DoneBy = done ? callers.Current?.Id : null;
        Touch(activity, done ? "done" : "reopen");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes an activity with its links and attendees (PRD A6): needs <c>Crm.Activities.Delete</c>, except that the owner of a task or note may delete their own. A logged e-mail is never deleted this way.
    /// </summary>
    public async Task DeleteAsync(Activity activity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(activity);
        RequireEditable(activity);
        var caller = callers.Current ?? throw EolentException.Unauthenticated();
        var own = caller.Id == activity.OwnerId && activity.Kind is ActivityKinds.Task or ActivityKinds.Note;
        if (!own && !await permissions.HasAsync(caller, "Crm.Activities.Delete", cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Of(CrmErrors.DeleteForbidden, 403);
        }

        foreach (var link in await store.GetLinksAsync(activity.Id, cancellationToken).ConfigureAwait(false))
        {
            store.Remove(link);
        }

        foreach (var attendee in await store.GetAttendeesAsync(activity.Id, cancellationToken).ConfigureAwait(false))
        {
            store.Remove(attendee);
        }

        store.Remove(activity);
        audit.RecordAction(Module, Entity, activity.Id.ToString(), "delete");
        outbox.Publish(CrmEvents.ActivityDeleted, new ActivityEventData(activity.Id), activity.Id.ToString());
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The timeline of one record, newest first, with cursor paging (PRD A5): activities, lead status changes, opportunity stage changes and, when <paramref name="includeSignals"/>, signals. Items of one time are ordered by <see cref="TimelineItem.Rank"/>.</summary>
    public async Task<TimelinePage> TimelineAsync(string recordKey, int limit, ActivityPosition? before, CancellationToken cancellationToken, bool includeSignals = true)
    {
        var items = await store.GetTimelineAsync(recordKey, before, limit + 1, includeSignals, cancellationToken).ConfigureAwait(false);
        return new TimelinePage([.. items.Take(limit)], items.Count > limit);
    }

    /// <summary>The key a record is linked by; null when the parts are not a valid record (PRD A5).</summary>
    public static string? KeyOf(string? kind, Guid? id, string? module, string? entityType, string? entityId)
    {
        if (kind == RecordKinds.External)
        {
            return CrmText.Clean(module) is { } m && CrmText.Clean(entityType) is { } t && CrmText.Clean(entityId) is { } e ? RecordKinds.Key(kind, null, m, t, e) : null;
        }

        return kind is not null && RecordKinds.WithId.Contains(kind) && id is { } i ? RecordKinds.Key(kind, i, null, null, null) : null;
    }

    /// <summary>
    /// Reminds the owner of each task that has become due, once per task (PRD A3), and returns how many were reminded; run by the job <c>Crm.Reminders.Run</c>. A task is marked only when a message was
    /// queued: without an address, without the mail module or without text it stays unmarked, so it is reminded once mail works. The mark and the queued message are one change in the unit of work (the mail
    /// module's sender adds the message to it, spec/mail.md section 3), committed once at the end. A task whose send fails is skipped and retried by the next run; the others go on. The log holds the task id
    /// and a generic reason, never an address or text.
    /// </summary>
    public async Task<int> RunRemindersAsync(IActivityReminders reminders, int max, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reminders);
        var now = time.GetUtcNow();
        var handled = 0;
        foreach (var task in await store.GetDueTasksAsync(now, max, cancellationToken).ConfigureAwait(false))
        {
            try
            {
                if (await reminders.SendAsync(task, cancellationToken).ConfigureAwait(false))
                {
                    task.ReminderSentAt = now;
                    handled++;
                }
            }
#pragma warning disable CA1031 // A failing task must not block the others; it is retried by the next run.
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
            {
                ReminderFailed(log, task.Id, null);
            }
        }

        if (handled > 0)
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return handled;
    }

    private static readonly Action<Microsoft.Extensions.Logging.ILogger, Guid, Exception?> ReminderFailed = Microsoft.Extensions.Logging.LoggerMessage.Define<Guid>(
        Microsoft.Extensions.Logging.LogLevel.Warning, new Microsoft.Extensions.Logging.EventId(1, nameof(ReminderFailed)), "The reminder of task {TaskId} could not be queued; it is retried by the next run.");

    private static string KeyOf(LinkInput link) => RecordKinds.Key(link.Kind!, link.RecordId, link.Module?.Trim(), link.EntityType?.Trim(), link.EntityId?.Trim());

    private static void RequireEditable(Activity activity)
    {
        if (activity.Kind == ActivityKinds.Email)
        {
            throw EolentException.Of(CrmErrors.EmailLocked, 409);
        }

        if (activity.Kind == ActivityKinds.Module)
        {
            throw EolentException.Of(CrmErrors.ModuleEntryLocked, 409);
        }
    }

    // Sets the text and the times of an activity by its kind and checks them (PRD A1): a task has a due time, a meeting a start and an end after it, a call or note the time it happened (now when not sent).
    private static void Fill(Activity activity, string? subject, string? body, string? location, DateTimeOffset? occurredAt, DateTimeOffset? startsAt, DateTimeOffset? endsAt, DateTimeOffset? dueAt, DateTimeOffset now)
    {
        var problems = new List<ValidationItem>();
        var clean = CrmText.Clean(subject);
        if (clean is null || clean.Length > 255)
        {
            problems.Add(ValidationItem.Invalid("subject"));
        }

        if (body is { Length: > 10_000 })
        {
            problems.Add(ValidationItem.Invalid("body"));
        }

        if (location is { Length: > 255 })
        {
            problems.Add(ValidationItem.Invalid("location"));
        }

        activity.OccurredAt = activity.StartsAt = activity.EndsAt = activity.DueAt = null;
        switch (activity.Kind)
        {
            case ActivityKinds.Task:
                if (dueAt is null)
                {
                    problems.Add(ValidationItem.Required("dueAt"));
                }

                activity.DueAt = dueAt;
                activity.At = dueAt ?? now;
                break;
            case ActivityKinds.Meeting:
                if (startsAt is null)
                {
                    problems.Add(ValidationItem.Required("startsAt"));
                }

                if (endsAt is null)
                {
                    problems.Add(ValidationItem.Required("endsAt"));
                }
                else if (startsAt is { } s && endsAt <= s)
                {
                    problems.Add(ValidationItem.Invalid("endsAt"));
                }

                activity.StartsAt = startsAt;
                activity.EndsAt = endsAt;
                activity.At = startsAt ?? now;
                break;
            default:
                activity.OccurredAt = occurredAt ?? now;
                activity.At = activity.OccurredAt.Value;
                break;
        }

        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }

        activity.Subject = clean!;
        activity.SearchKey = clean!.ToLowerInvariant();
        activity.Body = CrmText.Clean(body);
        activity.Location = activity.Kind == ActivityKinds.Meeting ? CrmText.Clean(location) : null;
    }

    private static DateTimeOffset? ReadTime(string? text, string path)
        => CrmText.Clean(text) is null ? null : DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : throw new EolentValidationException([ValidationItem.Invalid(path)]);

    private static Guid? ReadId(string? text) => CrmText.Clean(text) is null ? null : Guid.TryParse(text, CultureInfo.InvariantCulture, out var id) ? id : throw new EolentValidationException([ValidationItem.Invalid("ownerId")]);

    private void Touch(Activity activity, string action)
    {
        activity.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, Entity, activity.Id.ToString(), action);
        outbox.Publish(CrmEvents.ActivityUpdated, new ActivityEventData(activity.Id), activity.Id.ToString());
    }

    private async Task CommitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            throw EolentException.Of(CrmErrors.Conflict, 409);
        }
    }

    internal void AddLinks(Guid activityId, IEnumerable<LinkInput> links)
    {
        foreach (var link in links)
        {
            var external = link.Kind == RecordKinds.External;
            store.Add(new ActivityLink
            {
                Id = ids.NewId(),
                ActivityId = activityId,
                RecordKind = link.Kind!,
                RecordId = external ? null : link.RecordId,
                Module = external ? link.Module!.Trim() : null,
                EntityType = external ? link.EntityType!.Trim() : null,
                EntityId = external ? link.EntityId!.Trim() : null,
                RecordKey = KeyOf(link),
            });
        }
    }

    // One to twenty distinct records; those of this module and of Parties must exist (PRD A2), an external record is only named.
    internal async Task<IReadOnlyList<LinkInput>> CheckLinksAsync(IReadOnlyList<LinkInput>? links, CancellationToken cancellationToken)
    {
        if (links is null || links.Count == 0 || links.Count > MaxLinks)
        {
            throw new EolentValidationException([ValidationItem.Invalid("links")]);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<LinkInput>();
        for (var i = 0; i < links.Count; i++)
        {
            var link = links[i];
            var key = KeyOf(link.Kind, link.RecordId, link.Module, link.EntityType, link.EntityId);
            if (key is null || link.Module is { Length: > 100 } || link.EntityType is { Length: > 100 } || link.EntityId is { Length: > 128 })
            {
                throw new EolentValidationException([ValidationItem.Invalid($"links[{i}]")]);
            }

            if (link.Kind != RecordKinds.External && !await RecordExistsAsync(link.Kind!, link.RecordId!.Value, cancellationToken).ConfigureAwait(false))
            {
                throw new EolentValidationException([new ValidationItem(CrmErrors.RecordInvalid, $"links[{i}]")]);
            }

            if (seen.Add(RecordKinds.Key(link.Kind!, link.RecordId, link.Module?.Trim(), link.EntityType?.Trim(), link.EntityId?.Trim())))
            {
                result.Add(link);
            }
        }

        return result;
    }

    private async Task<bool> RecordExistsAsync(string kind, Guid id, CancellationToken cancellationToken) => kind switch
    {
        RecordKinds.Lead => await leads.GetAsync(id, cancellationToken).ConfigureAwait(false) is not null,
        RecordKinds.Opportunity => await opportunities.GetAsync(id, cancellationToken).ConfigureAwait(false) is not null,
        RecordKinds.Person => await people.GetAsync(id, cancellationToken).ConfigureAwait(false) is not null,
        RecordKinds.Company => await companies.GetAsync(id, cancellationToken).ConfigureAwait(false) is not null,
        _ => false,
    };

    // Only a meeting has attendees (people, leads and active users, at most 50).
    private async Task<IReadOnlyList<AttendeeInput>> CheckAttendeesAsync(string kind, IReadOnlyList<AttendeeInput>? attendees, CancellationToken cancellationToken)
    {
        if (attendees is null || attendees.Count == 0)
        {
            return [];
        }

        if (kind != ActivityKinds.Meeting || attendees.Count > MaxAttendees)
        {
            throw new EolentValidationException([ValidationItem.Invalid("attendees")]);
        }

        var result = new List<AttendeeInput>();
        var seen = new HashSet<(string, Guid)>();
        for (var i = 0; i < attendees.Count; i++)
        {
            var a = attendees[i];
            if (a.Id is not { } id || a.Kind is not ("person" or "lead" or "user"))
            {
                throw new EolentValidationException([ValidationItem.Invalid($"attendees[{i}]")]);
            }

            var exists = a.Kind switch
            {
                "person" => await people.GetAsync(id, cancellationToken).ConfigureAwait(false) is not null,
                "lead" => await leads.GetAsync(id, cancellationToken).ConfigureAwait(false) is not null,
                _ => (await directory.GetContactsAsync([id], cancellationToken).ConfigureAwait(false)).Count > 0,
            };
            if (!exists)
            {
                throw new EolentValidationException([new ValidationItem(CrmErrors.RecordInvalid, $"attendees[{i}]")]);
            }

            if (seen.Add((a.Kind, id)))
            {
                result.Add(a);
            }
        }

        return result;
    }

    private async Task<Guid> ActiveUserAsync(Guid id, CancellationToken cancellationToken)
        => (await directory.GetContactsAsync([id], cancellationToken).ConfigureAwait(false)).Count == 0 ? throw new EolentValidationException([new ValidationItem(CrmErrors.OwnerInvalid, "ownerId")]) : id;

    private async Task<Guid> DefaultOwnerAsync(Guid? caller, CancellationToken cancellationToken)
        => caller is { } id && (await directory.GetContactsAsync([id], cancellationToken).ConfigureAwait(false)).Count > 0 ? id : throw new EolentValidationException([ValidationItem.Required("ownerId")]);
}

/// <summary>Sends the reminder of a due task.</summary>
public interface IActivityReminders
{
    /// <summary>Queues the reminder of <paramref name="task"/>; false when no message was queued (no address, no text, no mail).</summary>
    Task<bool> SendAsync(Activity task, CancellationToken cancellationToken);
}

/// <summary>Queues the reminder e-mail of a due task to its owner (PRD A3), once: the key is the task's id. Without the mail module the sender refuses quietly. The text holds the subject the owner wrote, never a record's data.</summary>
public sealed class ActivityReminders(IMailSender mail, IPrincipalDirectory directory, IMessageLocalizer localizer, IDefaultCultureProvider cultures, ITenantContext tenants) : IActivityReminders
{
    /// <inheritdoc />
    public async Task<bool> SendAsync(Activity task, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        var tenantId = tenants.CurrentTenantId;
        var context = new LocalizationContext(
            null,
            tenantId,
            await cultures.GetTenantDefaultAsync(tenantId, cancellationToken).ConfigureAwait(false),
            await cultures.GetDeploymentDefaultAsync(cancellationToken).ConfigureAwait(false));
        var arguments = new Dictionary<string, object?>
        {
            ["subject"] = task.Subject,
            ["dueAt"] = task.DueAt?.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) ?? string.Empty,
        };
        var subject = localizer.Localize("Crm.Mail.TaskReminder.Subject", context, arguments)?.Text;
        var body = localizer.Localize("Crm.Mail.TaskReminder.Body", context, arguments)?.Text;
        if (subject is null || body is null)
        {
            return false;
        }

        var queued = false;
        var html = "<p>" + WebUtility.HtmlEncode(body).Replace("\n", "<br>", StringComparison.Ordinal) + "</p>";
        if (task.OwnerId is not { } ownerId)
        {
            return false;
        }

        foreach (var contact in await directory.GetContactsAsync([ownerId], cancellationToken).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(contact.Email))
            {
                var result = await mail.QueueAsync(new MailMessage(string.Create(CultureInfo.InvariantCulture, $"crm:task-reminder:{task.Id:N}"), [contact.Email], subject, body, html), cancellationToken).ConfigureAwait(false);
                queued |= result is MailQueueResult.Queued or MailQueueResult.AlreadyQueued;
            }
        }

        return queued;
    }
}

/// <summary>The job <c>Crm.Reminders.Run</c> (per tenant, every 15 minutes): reminds the owners of tasks that have become due (PRD A3).</summary>
public sealed class RemindersJob(ActivityService service, IActivityReminders reminders) : Eolent.Kernel.Jobs.IJob
{
    /// <summary>The job's manifest name.</summary>
    public const string Name = "Crm.Reminders.Run";

    private const int MaxPerRun = 200;

    /// <inheritdoc />
    public async Task RunAsync(Eolent.Kernel.Jobs.JobContext context, CancellationToken cancellationToken) => await service.RunRemindersAsync(reminders, MaxPerRun, cancellationToken).ConfigureAwait(false);
}

/// <summary>What the caller of a timeline may see (PRD A5, S2): the same rules for the HTTP route and the facade.</summary>
/// <param name="Activities">Whether the caller may read activities at all (<c>Crm.Activities.Read</c>); false also when there is no caller.</param>
/// <param name="Signals">Whether signals may appear (<c>Crm.Signals.Read</c>).</param>
/// <param name="Mail">Whether the subject of logged mail may appear (<c>Crm.Email.Read</c>).</param>
public sealed record TimelineAccess(bool Activities, bool Signals, bool Mail)
{
    /// <summary>Resolves the caller once and asks the permissions; with no caller nothing is allowed.</summary>
    public static async Task<TimelineAccess> ForAsync(Eolent.Kernel.Authorization.ICallerAccessor callers, Eolent.Kernel.Authorization.IPermissionChecker permissions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(callers);
        ArgumentNullException.ThrowIfNull(permissions);
        if (callers.Current is not { } caller)
        {
            return new TimelineAccess(false, false, false);
        }

        return new TimelineAccess(
            await permissions.HasAsync(caller, "Crm.Activities.Read", cancellationToken).ConfigureAwait(false),
            await permissions.HasAsync(caller, "Crm.Signals.Read", cancellationToken).ConfigureAwait(false),
            await permissions.HasAsync(caller, "Crm.Email.Read", cancellationToken).ConfigureAwait(false));
    }
}
