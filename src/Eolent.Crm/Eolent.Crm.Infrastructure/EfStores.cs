using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Application;
using Eolent.Crm.Domain;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Crm.Infrastructure;

/// <summary>The lead store over the application's context; the data layer's tenant filter decides what exists.</summary>
public sealed class EfLeadStore(EolentDbContext context) : ILeadStore
{
    /// <inheritdoc />
    public Task<Lead?> GetAsync(Guid id, CancellationToken cancellationToken) => context.Set<Lead>().SingleOrDefaultAsync(l => l.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<Lead?> FindOpenByEmailAsync(string emailKey, Guid? except, CancellationToken cancellationToken)
        => context.Set<Lead>().Where(l => l.OpenMarker == emailKey && (except == null || l.Id != except)).FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Lead>> FindByEmailAsync(string emailKey, CancellationToken cancellationToken)
        => await context.Set<Lead>().Where(l => l.EmailKey == emailKey).OrderByDescending(static l => l.UpdatedAt).ThenBy(static l => l.Id).Take(5).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, Guid>> FindOpenByEmailKeysAsync(IReadOnlyCollection<string> emailKeys, CancellationToken cancellationToken)
    {
        var found = await context.Set<Lead>().AsNoTracking().Where(l => emailKeys.Contains(l.OpenMarker)).Select(static l => new { Key = l.OpenMarker, l.Id }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return found.ToDictionary(static f => f.Key, static f => f.Id, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task<LeadPage> ListAsync(LeadFilter filter, int limit, LeadPosition? after, CancellationToken cancellationToken, bool descending = true)
    {
        var items = Filter(filter).AsNoTracking();
        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = descending
                ? items.Where(l => l.CreatedAt < at || (l.CreatedAt == at && l.Id.CompareTo(id) < 0))
                : items.Where(l => l.CreatedAt > at || (l.CreatedAt == at && l.Id.CompareTo(id) > 0));
        }

        var ordered = descending ? items.OrderByDescending(static l => l.CreatedAt).ThenByDescending(static l => l.Id) : items.OrderBy(static l => l.CreatedAt).ThenBy(static l => l.Id);
        var page = await ordered.Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new LeadPage(page.Take(limit).ToList(), page.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(LeadFilter filter, CancellationToken cancellationToken) => Filter(filter).CountAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<LeadStatusChange>> GetHistoryAsync(Guid leadId, CancellationToken cancellationToken)
        => await context.Set<LeadStatusChange>().AsNoTracking().Where(c => c.LeadId == leadId).OrderBy(static c => c.At).ThenBy(static c => c.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(Lead lead) => context.Set<Lead>().Add(lead);

    /// <inheritdoc />
    public void Add(LeadStatusChange change) => context.Set<LeadStatusChange>().Add(change);

    private IQueryable<Lead> Filter(LeadFilter filter)
    {
        var leads = context.Set<Lead>().AsQueryable();
        if (filter.Status is { } status)
        {
            leads = leads.Where(l => l.Status == status);
        }
        else
        {
            leads = leads.Where(static l => l.Status != LeadStatuses.Converted && l.Status != LeadStatuses.Merged);
        }

        if (filter.OwnerId is { } owner)
        {
            leads = leads.Where(l => l.OwnerId == owner);
        }

        if (filter.Unassigned)
        {
            leads = leads.Where(static l => l.OwnerId == null);
        }

        if (filter.Source is { } source)
        {
            leads = leads.Where(l => l.Source == source);
        }

        if (!string.IsNullOrWhiteSpace(filter.Text))
        {
            var text = filter.Text.Trim().ToLowerInvariant();
            leads = leads.Where(l => l.SearchKey != null && l.SearchKey.Contains(text));
        }

        return leads;
    }
}

/// <summary>The option store over the application's context.</summary>
public sealed class EfOptionStore(EolentDbContext context) : IOptionStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<OptionValue>> GetAsync(string kind, CancellationToken cancellationToken)
    {
        await context.Set<OptionValue>().Where(o => o.Kind == kind).LoadAsync(cancellationToken).ConfigureAwait(false);
        return [.. context.Set<OptionValue>().Local.Where(o => o.Kind == kind).OrderBy(static o => o.Position).ThenBy(static o => o.Code, StringComparer.Ordinal)];
    }

    /// <inheritdoc />
    public Task<OptionValue?> FindAsync(Guid id, CancellationToken cancellationToken) => context.Set<OptionValue>().SingleOrDefaultAsync(o => o.Id == id, cancellationToken);

    /// <inheritdoc />
    public void Add(OptionValue value) => context.Set<OptionValue>().Add(value);
}

/// <summary>The pipeline store over the application's context.</summary>
public sealed class EfPipelineStore(EolentDbContext context) : IPipelineStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<Pipeline>> GetPipelinesAsync(CancellationToken cancellationToken)
    {
        await context.Set<Pipeline>().LoadAsync(cancellationToken).ConfigureAwait(false);
        return [.. context.Set<Pipeline>().Local.OrderBy(static p => p.Name, StringComparer.Ordinal)];
    }

    /// <inheritdoc />
    public Task<Pipeline?> FindPipelineAsync(Guid id, CancellationToken cancellationToken) => context.Set<Pipeline>().SingleOrDefaultAsync(p => p.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PipelineStage>> GetStagesAsync(Guid pipelineId, CancellationToken cancellationToken)
    {
        await context.Set<PipelineStage>().Where(s => s.PipelineId == pipelineId).LoadAsync(cancellationToken).ConfigureAwait(false);
        return [.. context.Set<PipelineStage>().Local.Where(s => s.PipelineId == pipelineId).OrderBy(static s => s.SortOrder)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PipelineStage>> GetAllStagesAsync(CancellationToken cancellationToken)
    {
        await context.Set<PipelineStage>().LoadAsync(cancellationToken).ConfigureAwait(false);
        return [.. context.Set<PipelineStage>().Local.OrderBy(static s => s.SortOrder)];
    }

    /// <inheritdoc />
    public Task<PipelineStage?> FindStageAsync(Guid id, CancellationToken cancellationToken) => context.Set<PipelineStage>().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<int> CountInStageAsync(Guid stageId, CancellationToken cancellationToken) => context.Set<Opportunity>().CountAsync(o => o.StageId == stageId, cancellationToken);

    /// <inheritdoc />
    public void Add(Pipeline pipeline) => context.Set<Pipeline>().Add(pipeline);

    /// <inheritdoc />
    public void Add(PipelineStage stage) => context.Set<PipelineStage>().Add(stage);
}

/// <summary>The opportunity store over the application's context.</summary>
public sealed class EfOpportunityStore(EolentDbContext context) : IOpportunityStore
{
    /// <inheritdoc />
    public Task<Opportunity?> GetAsync(Guid id, CancellationToken cancellationToken) => context.Set<Opportunity>().SingleOrDefaultAsync(o => o.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<OpportunityPage> ListAsync(OpportunityFilter filter, int limit, OpportunityPosition? after, CancellationToken cancellationToken, bool descending = true)
    {
        var items = Filter(filter).AsNoTracking();
        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = descending
                ? items.Where(o => o.CreatedAt < at || (o.CreatedAt == at && o.Id.CompareTo(id) < 0))
                : items.Where(o => o.CreatedAt > at || (o.CreatedAt == at && o.Id.CompareTo(id) > 0));
        }

        var ordered = descending ? items.OrderByDescending(static o => o.CreatedAt).ThenByDescending(static o => o.Id) : items.OrderBy(static o => o.CreatedAt).ThenBy(static o => o.Id);
        var page = await ordered.Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new OpportunityPage(page.Take(limit).ToList(), page.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(OpportunityFilter filter, CancellationToken cancellationToken) => Filter(filter).CountAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<OpportunityContact>> GetContactsAsync(Guid opportunityId, CancellationToken cancellationToken)
    {
        await context.Set<OpportunityContact>().Where(c => c.OpportunityId == opportunityId).LoadAsync(cancellationToken).ConfigureAwait(false);
        return [.. context.Set<OpportunityContact>().Local.Where(c => c.OpportunityId == opportunityId).OrderBy(static c => c.Id)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OpportunityDocument>> GetDocumentsAsync(Guid opportunityId, CancellationToken cancellationToken)
    {
        await context.Set<OpportunityDocument>().Where(d => d.OpportunityId == opportunityId).LoadAsync(cancellationToken).ConfigureAwait(false);
        return [.. context.Set<OpportunityDocument>().Local.Where(d => d.OpportunityId == opportunityId).OrderBy(static d => d.Id)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OpportunityStageChange>> GetHistoryAsync(Guid opportunityId, CancellationToken cancellationToken)
        => await context.Set<OpportunityStageChange>().AsNoTracking().Where(c => c.OpportunityId == opportunityId).OrderBy(static c => c.ChangedAt).ThenBy(static c => c.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(Opportunity opportunity) => context.Set<Opportunity>().Add(opportunity);

    /// <inheritdoc />
    public void Add(OpportunityContact contact) => context.Set<OpportunityContact>().Add(contact);

    /// <inheritdoc />
    public void Add(OpportunityDocument document) => context.Set<OpportunityDocument>().Add(document);

    /// <inheritdoc />
    public void Add(OpportunityStageChange change) => context.Set<OpportunityStageChange>().Add(change);

    /// <inheritdoc />
    public void Remove(OpportunityContact contact) => context.Set<OpportunityContact>().Remove(contact);

    /// <inheritdoc />
    public void Remove(OpportunityDocument document) => context.Set<OpportunityDocument>().Remove(document);

    private IQueryable<Opportunity> Filter(OpportunityFilter filter)
    {
        var all = context.Set<Opportunity>().AsQueryable();
        if (filter.PipelineId is { } pipeline)
        {
            all = all.Where(o => o.PipelineId == pipeline);
        }

        if (filter.StageId is { } stage)
        {
            all = all.Where(o => o.StageId == stage);
        }

        if (filter.State is { } state)
        {
            var kind = context.Set<PipelineStage>().Where(s => s.Kind == state).Select(static s => s.Id);
            all = all.Where(o => kind.Contains(o.StageId));
        }

        if (filter.OwnerId is { } owner)
        {
            all = all.Where(o => o.OwnerId == owner);
        }

        if (filter.CompanyId is { } company)
        {
            all = all.Where(o => o.CompanyId == company);
        }

        if (filter.PersonId is { } person)
        {
            all = all.Where(o => o.PersonId == person);
        }

        if (filter.Flagged)
        {
            // An open opportunity (ClosedAt is null, as in the list item's flag) with no next step, or with only overdue ones (PRD A4); a step without a date, which a task or meeting cannot have today, counts as a step.
            var now = filter.Now ?? DateTimeOffset.UtcNow;
            var withStep = context.Set<ActivityLink>().Where(l => l.RecordKind == RecordKinds.Opportunity)
                .Join(context.Set<Activity>().Where(EfActivityStore.OpenStep(now)), static l => l.ActivityId, static a => a.Id, static (l, _) => l.RecordId);
            all = all.Where(o => o.ClosedAt == null && !withStep.Contains(o.Id));
        }

        if (!string.IsNullOrWhiteSpace(filter.Text))
        {
            var text = filter.Text.Trim().ToLowerInvariant();
            all = all.Where(o => o.SearchKey != null && o.SearchKey.Contains(text));
        }

        return all;
    }
}

/// <summary>The activity store over the application's context.</summary>
public sealed class EfActivityStore(EolentDbContext context) : IActivityStore
{
    /// <summary>The one definition of an open step still to come (PRD A4): not done, and a task not yet due or a meeting not yet started. The flagged filter and the next-step dates both use it.</summary>
    internal static System.Linq.Expressions.Expression<Func<Activity, bool>> OpenStep(DateTimeOffset now)
        => a => a.DoneAt == null && ((a.Kind == ActivityKinds.Task && (a.DueAt == null || a.DueAt >= now)) || (a.Kind == ActivityKinds.Meeting && a.StartsAt != null && a.StartsAt >= now));

    /// <inheritdoc />
    public Task<Activity?> GetAsync(Guid id, CancellationToken cancellationToken) => context.Set<Activity>().SingleOrDefaultAsync(a => a.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<ActivityPage> ListAsync(ActivityFilter filter, int limit, ActivityPosition? after, CancellationToken cancellationToken, bool descending = true)
    {
        var items = Filter(filter).AsNoTracking();
        if (after is not null)
        {
            var (at, id) = (after.At, after.Id);
            items = descending
                ? items.Where(a => a.At < at || (a.At == at && a.Id.CompareTo(id) < 0))
                : items.Where(a => a.At > at || (a.At == at && a.Id.CompareTo(id) > 0));
        }

        var ordered = descending ? items.OrderByDescending(static a => a.At).ThenByDescending(static a => a.Id) : items.OrderBy(static a => a.At).ThenBy(static a => a.Id);
        var page = await ordered.Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new ActivityPage(page.Take(limit).ToList(), page.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(ActivityFilter filter, CancellationToken cancellationToken) => Filter(filter).CountAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ActivityLink>> GetLinksToRecordAsync(string recordKey, CancellationToken cancellationToken)
        => await context.Set<ActivityLink>().Where(l => l.RecordKey == recordKey).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlySet<Guid>> GetLinkedActivityIdsAsync(string recordKey, CancellationToken cancellationToken)
        => (await context.Set<ActivityLink>().AsNoTracking().Where(l => l.RecordKey == recordKey).Select(static l => l.ActivityId).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();

    /// <inheritdoc />
    public async Task<IReadOnlyList<ActivityLink>> GetLinksAsync(Guid activityId, CancellationToken cancellationToken)
    {
        await context.Set<ActivityLink>().Where(l => l.ActivityId == activityId).LoadAsync(cancellationToken).ConfigureAwait(false);
        return [.. context.Set<ActivityLink>().Local.Where(l => l.ActivityId == activityId).OrderBy(static l => l.RecordKey, StringComparer.Ordinal)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ActivityAttendee>> GetAttendeesAsync(Guid activityId, CancellationToken cancellationToken)
    {
        await context.Set<ActivityAttendee>().Where(a => a.ActivityId == activityId).LoadAsync(cancellationToken).ConfigureAwait(false);
        return [.. context.Set<ActivityAttendee>().Local.Where(a => a.ActivityId == activityId).OrderBy(static a => a.AttendeeKind, StringComparer.Ordinal).ThenBy(static a => a.AttendeeId)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Activity>> GetDueTasksAsync(DateTimeOffset now, int max, CancellationToken cancellationToken)
        => await context.Set<Activity>().Where(a => a.Kind == ActivityKinds.Task && a.DoneAt == null && a.ReminderSentAt == null && a.DueAt <= now).OrderBy(static a => a.DueAt).ThenBy(static a => a.Id).Take(max).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, DateTimeOffset>> GetNextStepsAsync(IReadOnlyCollection<string> recordKeys, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (recordKeys.Count == 0)
        {
            return new Dictionary<string, DateTimeOffset>();
        }

        var rows = await context.Set<ActivityLink>().AsNoTracking().Where(l => recordKeys.Contains(l.RecordKey))
            .Join(context.Set<Activity>().AsNoTracking().Where(OpenStep(now)), static l => l.ActivityId, static a => a.Id, static (l, a) => new { l.RecordKey, At = a.Kind == ActivityKinds.Task ? a.DueAt : a.StartsAt })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.GroupBy(static r => r.RecordKey).ToDictionary(static g => g.Key, static g => g.Min(static r => r.At) ?? DateTimeOffset.MaxValue);
    }

    /// <inheritdoc />
    public Task<Activity?> FindBySourceKeyAsync(string sourceKey, CancellationToken cancellationToken)
        => context.Set<Activity>().Where(a => a.SourceKey == sourceKey).FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<TimelineItem>> GetTimelineAsync(string recordKey, ActivityPosition? before, int limit, bool includeSignals, CancellationToken cancellationToken)
    {
        var items = new List<TimelineItem>();
        var activities = context.Set<ActivityLink>().AsNoTracking().Where(l => l.RecordKey == recordKey).Join(context.Set<Activity>().AsNoTracking(), static l => l.ActivityId, static a => a.Id, static (_, a) => a);
        if (before is not null)
        {
            // Items of one time are ordered by source (TimelineItem.Rank), then by id. Guid.CompareTo is translated by each provider, so the keyset follows the database's own Guid order (on SQL Server not the byte order of the Guid in memory); the order is stable within one database, which is all a cursor needs.
            var (at, id) = (before.At, before.Id);
            activities = before.Rank == 0 ? activities.Where(a => a.At < at || (a.At == at && a.Id.CompareTo(id) < 0)) : activities.Where(a => a.At < at);
        }

        foreach (var a in await activities.OrderByDescending(static a => a.At).ThenByDescending(static a => a.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(new TimelineItem("activity", a.Id, a.At, a.Kind, a.Subject, null, null, null, a.CreatedBy) { Module = a.SourceModule, SourceKind = a.SourceKind, Link = a.Link });
        }

        var parts = recordKey.Split(':', 2);
        if (parts.Length == 2 && Guid.TryParse(parts[1], out var recordId))
        {
            if (parts[0] == RecordKinds.Lead)
            {
                var changes = context.Set<LeadStatusChange>().AsNoTracking().Where(c => c.LeadId == recordId);
                if (before is not null)
                {
                    var (at, id, rank) = (before.At, before.Id, before.Rank);
                    // Rank thresholds (TimelineItem.Rank: activity 0, status 1, stage 2, signal 3): the cursor's source decides whether this source's items of the same time came before it on the page.
                    changes = rank < 1 ? changes.Where(c => c.At <= at) : rank == 1 ? changes.Where(c => c.At < at || (c.At == at && c.Id.CompareTo(id) < 0)) : changes.Where(c => c.At < at);
                }

                foreach (var c in await changes.OrderByDescending(static c => c.At).ThenByDescending(static c => c.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false))
                {
                    items.Add(new TimelineItem("leadStatus", c.Id, c.At, null, null, c.FromStatus, c.ToStatus, c.Reason, c.By));
                }
            }
            else if (parts[0] == RecordKinds.Opportunity)
            {
                var changes = context.Set<OpportunityStageChange>().AsNoTracking().Where(c => c.OpportunityId == recordId);
                if (before is not null)
                {
                    var (at, id, rank) = (before.At, before.Id, before.Rank);
                    // Same thresholds: a stage change is source 2.
                    changes = rank < 2 ? changes.Where(c => c.ChangedAt <= at) : rank == 2 ? changes.Where(c => c.ChangedAt < at || (c.ChangedAt == at && c.Id.CompareTo(id) < 0)) : changes.Where(c => c.ChangedAt < at);
                }

                foreach (var c in await changes.OrderByDescending(static c => c.ChangedAt).ThenByDescending(static c => c.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false))
                {
                    items.Add(new TimelineItem("opportunityStage", c.Id, c.ChangedAt, null, null, c.FromStageId?.ToString(), c.ToStageId.ToString(), c.LostReason, c.ChangedBy));
                }
            }

            if (includeSignals && parts[0] is RecordKinds.Lead or RecordKinds.Person or RecordKinds.Company)
            {
                // A signal is a fact about the record (PRD S2); its data is never part of the timeline.
                var signals = parts[0] switch
                {
                    RecordKinds.Lead => context.Set<Signal>().AsNoTracking().Where(s => s.LeadId == recordId),
                    RecordKinds.Person => context.Set<Signal>().AsNoTracking().Where(s => s.PersonId == recordId),
                    _ => context.Set<Signal>().AsNoTracking().Where(s => s.CompanyId == recordId),
                };
                if (before is not null)
                {
                    var (at, id, rank) = (before.At, before.Id, before.Rank);
                    // Same thresholds: a signal is source 3, the last of a time.
                    signals = rank < 3 ? signals.Where(s => s.OccurredAt <= at) : signals.Where(s => s.OccurredAt < at || (s.OccurredAt == at && s.Id.CompareTo(id) < 0));
                }

                foreach (var s in await signals.OrderByDescending(static s => s.OccurredAt).ThenByDescending(static s => s.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false))
                {
                    items.Add(new TimelineItem("signal", s.Id, s.OccurredAt, s.Kind, null, null, null, null, s.RecordedBy));
                }
            }
        }

        // The sources are merged here: each gave its newest items, so the newest of all are among them.
        // The sort is stable, so within one source and one time the database's order stays.
        return [.. items.OrderByDescending(static i => i.At).ThenBy(static i => i.Rank).Take(limit)];
    }

    /// <inheritdoc />
    public void Add(Activity activity) => context.Set<Activity>().Add(activity);

    /// <inheritdoc />
    public void Add(ActivityLink link) => context.Set<ActivityLink>().Add(link);

    /// <inheritdoc />
    public void Add(ActivityAttendee attendee) => context.Set<ActivityAttendee>().Add(attendee);

    /// <inheritdoc />
    public void Remove(Activity activity) => context.Set<Activity>().Remove(activity);

    /// <inheritdoc />
    public void Remove(ActivityLink link) => context.Set<ActivityLink>().Remove(link);

    /// <inheritdoc />
    public void Remove(ActivityAttendee attendee) => context.Set<ActivityAttendee>().Remove(attendee);

    private IQueryable<Activity> Filter(ActivityFilter filter)
    {
        // A module's entry belongs to a timeline only; the lists of activities never show it.
        var items = context.Set<Activity>().Where(static a => a.Kind != ActivityKinds.Module);
        if (filter.Kind is { } kind)
        {
            items = items.Where(a => a.Kind == kind);
        }

        if (filter.OwnerId is { } owner)
        {
            items = items.Where(a => a.OwnerId == owner);
        }

        if (filter.State == "open")
        {
            items = items.Where(static a => a.Kind == ActivityKinds.Task && a.DoneAt == null);
        }
        else if (filter.State == "done")
        {
            items = items.Where(static a => a.Kind == ActivityKinds.Task && a.DoneAt != null);
        }

        if (filter.RecordKey is { } key)
        {
            items = items.Where(a => context.Set<ActivityLink>().Any(l => l.ActivityId == a.Id && l.RecordKey == key));
        }

        if (filter.Text is { } text)
        {
            var lower = text.ToLowerInvariant();
            items = items.Where(a => a.SearchKey.Contains(lower));
        }

        return items;
    }
}

/// <summary>The e-mail store over the application's context.</summary>
public sealed class EfEmailStore(EolentDbContext context) : IEmailStore
{
    /// <inheritdoc />
    public Task<EmailTemplate?> GetTemplateAsync(Guid id, CancellationToken cancellationToken) => context.Set<EmailTemplate>().SingleOrDefaultAsync(t => t.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<EmailTemplate>> ListTemplatesAsync(TemplateFilter filter, CancellationToken cancellationToken)
    {
        var items = context.Set<EmailTemplate>().AsNoTracking();
        if (filter.Language is { } language)
        {
            items = items.Where(t => t.Language == language);
        }

        if (filter.ActiveOnly)
        {
            items = items.Where(static t => t.Active);
        }

        return await items.OrderBy(static t => t.Name).ThenBy(static t => t.Language).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EmailTemplate>> GetTemplatesByNameAsync(string name, CancellationToken cancellationToken)
    {
        var key = name.ToLowerInvariant();
        return await context.Set<EmailTemplate>().Where(t => t.NameKey == key).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<EmailMessage?> GetMessageAsync(Guid id, CancellationToken cancellationToken) => context.Set<EmailMessage>().AsNoTracking().SingleOrDefaultAsync(m => m.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<EmailParticipant>> GetParticipantsAsync(Guid messageId, CancellationToken cancellationToken)
        => await context.Set<EmailParticipant>().AsNoTracking().Where(p => p.MessageId == messageId).OrderBy(static p => p.Role).ThenBy(static p => p.AddressKey).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<(Guid Id, string Key, Guid? OwnerId)>> FindLeadsByEmailKeysAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        var found = await context.Set<Lead>().AsNoTracking().Where(l => l.EmailKey != null && keys.Contains(l.EmailKey) && l.Status != LeadStatuses.Merged && l.Status != LeadStatuses.Converted).Select(static l => new { l.Id, l.EmailKey, l.OwnerId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. found.Select(static l => (l.Id, l.EmailKey!, l.OwnerId))];
    }

    /// <inheritdoc />
    public async Task<Guid?> FindThreadAsync(IReadOnlyCollection<string> messageIds, CancellationToken cancellationToken)
        => await context.Set<EmailMessage>().AsNoTracking().Where(m => messageIds.Contains(m.MessageId)).OrderBy(static m => m.SentAt).Select(static m => (Guid?)m.ThreadId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<bool> MessageExistsAsync(string messageId, CancellationToken cancellationToken) => context.Set<EmailMessage>().AnyAsync(m => m.MessageId == messageId, cancellationToken);

    /// <inheritdoc />
    public async Task<(IReadOnlyList<EmailMessage> Items, bool HasMore)> ListPendingAsync(int limit, ActivityPosition? after, CancellationToken cancellationToken)
    {
        var items = context.Set<EmailMessage>().AsNoTracking().Where(static m => m.ReviewState == "pending");
        if (after is not null)
        {
            var (at, id) = (after.At, after.Id);
            items = items.Where(m => m.SentAt < at || (m.SentAt == at && m.Id.CompareTo(id) < 0));
        }

        var page = await items.OrderByDescending(static m => m.SentAt).ThenByDescending(static m => m.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return (page.Take(limit).ToList(), page.Count > limit);
    }

    /// <inheritdoc />
    public Task<EmailMessage?> GetTrackedMessageAsync(Guid id, CancellationToken cancellationToken) => context.Set<EmailMessage>().SingleOrDefaultAsync(m => m.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> GetLegacyBodyIdsAsync(int max, CancellationToken cancellationToken)
        => await context.Set<EmailMessage>().AsNoTracking().Where(static m => m.Body != null && m.BodyFileId == null).OrderBy(static m => m.Id).Select(static m => m.Id).Take(max).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<EmailMessage>> GetExpiredPendingAsync(DateTimeOffset cutoff, int max, CancellationToken cancellationToken)
        => await context.Set<EmailMessage>().Where(m => (m.ReviewState == "pending" || m.ReviewState == "ignored") && m.SentAt < cutoff).OrderBy(static m => m.SentAt).Take(max).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<EmailMessage>> GetThreadAsync(Guid threadId, CancellationToken cancellationToken)
        => await context.Set<EmailMessage>().AsNoTracking().Where(m => m.ThreadId == threadId).OrderBy(static m => m.SentAt).ThenBy(static m => m.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<EmailParticipant>> GetTrackedParticipantsAsync(Guid messageId, CancellationToken cancellationToken)
        => await context.Set<EmailParticipant>().Where(p => p.MessageId == messageId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<int> CountThreadMessagesAsync(Guid threadId, CancellationToken cancellationToken) => context.Set<EmailMessage>().CountAsync(m => m.ThreadId == threadId, cancellationToken);

    /// <inheritdoc />
    public Task<EmailThread?> GetTrackedThreadAsync(Guid threadId, CancellationToken cancellationToken) => context.Set<EmailThread>().SingleOrDefaultAsync(t => t.Id == threadId, cancellationToken);

    /// <inheritdoc />
    public Task<bool> ThreadKeyExistsAsync(string threadKey, CancellationToken cancellationToken) => context.Set<EmailThread>().AnyAsync(t => t.ThreadKey == threadKey, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<EmailMessage>> GetTrackedMessagesOfMailboxAsync(Guid mailboxId, int max, CancellationToken cancellationToken)
        => await context.Set<EmailMessage>().Where(m => m.MailboxId == mailboxId).OrderBy(static m => m.Id).Take(max).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public void Remove(EmailThread thread) => context.Set<EmailThread>().Remove(thread);

    /// <inheritdoc />
    public void Remove(EmailMessage message) => context.Set<EmailMessage>().Remove(message);

    /// <inheritdoc />
    public void Remove(EmailParticipant participant) => context.Set<EmailParticipant>().Remove(participant);

    /// <inheritdoc />
    public void Add(EmailTemplate emailTemplate) => context.Set<EmailTemplate>().Add(emailTemplate);

    /// <inheritdoc />
    public void Add(EmailThread thread) => context.Set<EmailThread>().Add(thread);

    /// <inheritdoc />
    public void Add(EmailMessage message) => context.Set<EmailMessage>().Add(message);

    /// <inheritdoc />
    public void Add(EmailParticipant participant) => context.Set<EmailParticipant>().Add(participant);
}

/// <summary>The signal tables on the kernel's data context (PRD S1, S2).</summary>
public sealed class EfSignalStore(EolentDbContext context) : ISignalStore
{
    /// <inheritdoc />
    public Task<Signal?> FindAsync(string kind, string externalId, CancellationToken cancellationToken)
        => context.Set<Signal>().AsNoTracking().SingleOrDefaultAsync(s => s.Kind == kind && s.ExternalId == externalId, cancellationToken);

    /// <inheritdoc />
    public Task<Signal?> GetAsync(Guid id, CancellationToken cancellationToken) => context.Set<Signal>().AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<SignalPage> ListAsync(SignalFilter filter, int limit, ActivityPosition? after, CancellationToken cancellationToken)
    {
        var items = context.Set<Signal>().AsNoTracking();
        if (filter.Kind is { } kind)
        {
            items = items.Where(s => s.Kind == kind);
        }

        if (filter.RecordId is { } id)
        {
            items = filter.RecordKind switch
            {
                RecordKinds.Lead => items.Where(s => s.LeadId == id),
                RecordKinds.Person => items.Where(s => s.PersonId == id),
                _ => items.Where(s => s.CompanyId == id),
            };
        }

        if (after is not null)
        {
            var (at, afterId) = (after.At, after.Id);
            items = items.Where(s => s.OccurredAt < at || (s.OccurredAt == at && s.Id.CompareTo(afterId) < 0));
        }

        var page = await items.OrderByDescending(static s => s.OccurredAt).ThenByDescending(static s => s.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new SignalPage(page.Take(limit).ToList(), page.Count > limit);
    }

    /// <inheritdoc />
    public void Add(Signal signal) => context.Set<Signal>().Add(signal);
}

/// <summary>The rule, score and assignment tables on the kernel's data context (PRD RL1 to RL5).</summary>
public sealed class EfRuleStore(EolentDbContext context) : IRuleStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<Rule>> GetRulesAsync(bool enabledOnly, CancellationToken cancellationToken)
    {
        var rules = context.Set<Rule>().AsQueryable();
        if (enabledOnly)
        {
            rules = rules.Where(static r => r.Enabled);
        }

        return await rules.OrderBy(static r => r.SortOrder).ThenBy(static r => r.Name).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<Rule?> FindAsync(Guid id, CancellationToken cancellationToken) => context.Set<Rule>().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<bool> NameTakenAsync(string name, Guid? except, CancellationToken cancellationToken) => context.Set<Rule>().AnyAsync(r => r.Name == name && r.Id != except, cancellationToken);

    /// <inheritdoc />
    public Task<int> CountRulesAsync(CancellationToken cancellationToken) => context.Set<Rule>().CountAsync(cancellationToken);

    /// <inheritdoc />
    public Task<bool> NurtureStepExistsAsync(Guid ruleId, string targetKey, CancellationToken cancellationToken)
        => context.Set<NurtureStep>().AnyAsync(s => s.RuleId == ruleId && s.TargetKey == targetKey, cancellationToken);

    /// <inheritdoc />
    public Task<NurtureStep?> FindNurtureStepAsync(Guid id, CancellationToken cancellationToken) => context.Set<NurtureStep>().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<NurtureStep>> GetDueNurtureAsync(DateTimeOffset now, int max, CancellationToken cancellationToken)
        => await context.Set<NurtureStep>().AsNoTracking().Where(s => s.State == NurtureStates.Pending && s.DueAt <= now).OrderBy(static s => s.DueAt).ThenBy(static s => s.Id).Take(max).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(NurtureStep nurtureStep) => context.Set<NurtureStep>().Add(nurtureStep);

    /// <inheritdoc />
    public Task<bool> FiringExistsAsync(Guid ruleId, string triggerKey, string targetKey, CancellationToken cancellationToken)
        => context.Set<RuleFiring>().AnyAsync(f => f.RuleId == ruleId && f.TriggerKey == triggerKey && f.TargetKey == targetKey, cancellationToken);

    /// <inheritdoc />
    public Task<bool> EntryExistsAsync(Guid ruleId, string triggerKey, string targetKey, CancellationToken cancellationToken)
        => context.Set<ScoreEntry>().AnyAsync(e => e.RuleId == ruleId && e.TriggerKey == triggerKey && e.TargetKey == targetKey, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ScoreEntry>> GetEntriesAsync(string targetKey, CancellationToken cancellationToken)
        => await context.Set<ScoreEntry>().AsNoTracking().Where(e => e.TargetKey == targetKey).OrderByDescending(static e => e.CreatedAt).ThenByDescending(static e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<int> SumLiveAsync(string targetKey, DateTimeOffset now, CancellationToken cancellationToken)
        => (await context.Set<ScoreEntry>().AsNoTracking().Where(e => e.TargetKey == targetKey && (e.ExpiresAt == null || e.ExpiresAt > now)).Select(static e => e.Points).ToListAsync(cancellationToken).ConfigureAwait(false)).Sum();

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> GetLeadsWithExpiredEntriesAsync(DateTimeOffset now, int max, CancellationToken cancellationToken)
        => await context.Set<ScoreEntry>().AsNoTracking().Where(e => e.LeadId != null && e.ExpiresAt != null && e.ExpiresAt <= now && e.ExpiryAppliedAt == null)
            .GroupBy(static e => e.LeadId!.Value).OrderBy(static g => g.Min(static e => e.ExpiresAt)).ThenBy(static g => g.Key).Select(static g => g.Key).Take(max).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ScoreEntry>> GetUnappliedExpiredAsync(Guid leadId, DateTimeOffset now, CancellationToken cancellationToken)
        => await context.Set<ScoreEntry>().Where(e => e.LeadId == leadId && e.ExpiresAt != null && e.ExpiresAt <= now && e.ExpiryAppliedAt == null).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<AssignmentTurn>> GetTurnsAsync(string poolKey, CancellationToken cancellationToken)
    {
        var saved = await context.Set<AssignmentTurn>().Where(t => t.PoolKey == poolKey).ToListAsync(cancellationToken).ConfigureAwait(false);
        var pending = context.ChangeTracker.Entries<AssignmentTurn>().Where(e => e.State == EntityState.Added && e.Entity.PoolKey == poolKey).Select(static e => e.Entity);
        return [.. saved.Concat(pending)];
    }

    /// <inheritdoc />
    public void Add(Rule rule) => context.Set<Rule>().Add(rule);

    /// <inheritdoc />
    public void Add(RuleFiring firing) => context.Set<RuleFiring>().Add(firing);

    /// <inheritdoc />
    public void Add(ScoreEntry entry) => context.Set<ScoreEntry>().Add(entry);

    /// <inheritdoc />
    public void Add(AssignmentTurn turn) => context.Set<AssignmentTurn>().Add(turn);
}

/// <summary>The consent and suppression tables on the kernel's data context (PRD C1, C2).</summary>
public sealed class EfConsentStore(EolentDbContext context) : IConsentStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<ConsentRecord>> GetConsentAsync(string addressKey, CancellationToken cancellationToken)
        => await context.Set<ConsentRecord>().AsNoTracking().Where(r => r.AddressKey == addressKey).OrderByDescending(static r => r.GivenAt).ThenByDescending(static r => r.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConsentRecord>> GetInForceAsync(string addressKey, string? purpose, CancellationToken cancellationToken)
    {
        var records = context.Set<ConsentRecord>().Where(r => r.AddressKey == addressKey && r.WithdrawnAt == null);
        if (purpose is not null)
        {
            records = records.Where(r => r.Purpose == purpose);
        }

        return await records.ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> HasInForceAsync(string addressKey, string purpose, CancellationToken cancellationToken)
        => context.Set<ConsentRecord>().AnyAsync(r => r.AddressKey == addressKey && r.Purpose == purpose && r.WithdrawnAt == null, cancellationToken);

    /// <inheritdoc />
    public Task<Suppression?> FindSuppressionAsync(string addressKey, CancellationToken cancellationToken) => context.Set<Suppression>().SingleOrDefaultAsync(s => s.AddressKey == addressKey, cancellationToken);

    /// <inheritdoc />
    public Task<Suppression?> GetSuppressionAsync(Guid id, CancellationToken cancellationToken) => context.Set<Suppression>().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<SuppressionPage> ListSuppressionsAsync(string? addressKey, int limit, ActivityPosition? after, CancellationToken cancellationToken)
    {
        var items = context.Set<Suppression>().AsNoTracking();
        if (addressKey is not null)
        {
            items = items.Where(s => s.AddressKey == addressKey);
        }

        if (after is not null)
        {
            var (at, id) = (after.At, after.Id);
            items = items.Where(s => s.AddedAt < at || (s.AddedAt == at && s.Id.CompareTo(id) < 0));
        }

        var page = await items.OrderByDescending(static s => s.AddedAt).ThenByDescending(static s => s.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new SuppressionPage(page.Take(limit).ToList(), page.Count > limit);
    }

    /// <inheritdoc />
    public void Add(ConsentRecord record) => context.Set<ConsentRecord>().Add(record);

    /// <inheritdoc />
    public void Add(Suppression suppression) => context.Set<Suppression>().Add(suppression);

    /// <inheritdoc />
    public void Remove(Suppression suppression) => context.Set<Suppression>().Remove(suppression);
}

/// <summary>The tracked rows erasure changes (PRD D1 to D4).</summary>
public sealed class EfErasureStore(EolentDbContext context) : IErasureStore
{
    /// <inheritdoc />
    public Task<CrmProfile?> GetProfileAsync(string partyKind, Guid partyId, CancellationToken cancellationToken)
        => context.Set<CrmProfile>().SingleOrDefaultAsync(p => p.PartyKind == partyKind && p.PartyId == partyId, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<StageChange>> GetStageChangesAsync(Guid profileId, CancellationToken cancellationToken)
        => await context.Set<StageChange>().Where(c => c.ProfileId == profileId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Tag>> GetTagsAsync(string recordKind, Guid recordId, CancellationToken cancellationToken)
        => await context.Set<Tag>().Where(t => t.RecordKind == recordKind && t.RecordId == recordId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ScoreEntry>> GetScoreEntriesAsync(string targetKey, CancellationToken cancellationToken)
        => await context.Set<ScoreEntry>().Where(e => e.TargetKey == targetKey).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Signal>> GetSignalsAsync(string recordKind, Guid recordId, CancellationToken cancellationToken)
    {
        var signals = context.Set<Signal>().AsQueryable();
        signals = recordKind switch
        {
            RecordKinds.Lead => signals.Where(s => s.LeadId == recordId),
            RecordKinds.Person => signals.Where(s => s.PersonId == recordId),
            _ => signals.Where(s => s.CompanyId == recordId),
        };
        return await signals.ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConsentRecord>> GetConsentAsync(string addressKey, CancellationToken cancellationToken)
        => await context.Set<ConsentRecord>().Where(r => r.AddressKey == addressKey).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<Suppression?> GetSuppressionAsync(string addressKey, CancellationToken cancellationToken) => context.Set<Suppression>().SingleOrDefaultAsync(s => s.AddressKey == addressKey, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<EmailParticipant>> GetParticipantsAsync(string recordKind, Guid recordId, string? addressKey, CancellationToken cancellationToken)
    {
        var participants = context.Set<EmailParticipant>().AsQueryable();
        participants = recordKind == RecordKinds.Lead
            ? participants.Where(p => p.LeadId == recordId || (addressKey != null && p.AddressKey == addressKey))
            : participants.Where(p => p.PersonId == recordId);
        return await participants.ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EmailMessage>> GetMessagesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
        => await context.Set<EmailMessage>().Where(m => ids.Contains(m.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<int> CountParticipantsAsync(Guid messageId, CancellationToken cancellationToken) => context.Set<EmailParticipant>().CountAsync(p => p.MessageId == messageId, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Activity>> GetActivitiesOnlyLinkedToAsync(string recordKind, Guid recordId, CancellationToken cancellationToken)
    {
        var ids = await context.Set<ActivityLink>().Where(l => l.RecordKind == recordKind && l.RecordId == recordId).Select(static l => l.ActivityId).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (ids.Count == 0)
        {
            return [];
        }

        var shared = await context.Set<ActivityLink>().Where(l => ids.Contains(l.ActivityId) && !(l.RecordKind == recordKind && l.RecordId == recordId)).Select(static l => l.ActivityId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
        var only = ids.Except(shared).ToList();
        return await context.Set<Activity>().Where(a => only.Contains(a.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ActivityLink>> GetLinksOfActivityAsync(Guid activityId, CancellationToken cancellationToken)
        => await context.Set<ActivityLink>().Where(l => l.ActivityId == activityId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Activity>> GetActivitiesOfMessagesAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken)
        => await context.Set<Activity>().Where(a => a.EmailMessageId != null && messageIds.Contains(a.EmailMessageId.Value)).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<OpportunityContact>> GetContactsAsync(Guid opportunityId, CancellationToken cancellationToken)
        => await context.Set<OpportunityContact>().Where(c => c.OpportunityId == opportunityId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<OpportunityDocument>> GetDocumentsAsync(Guid opportunityId, CancellationToken cancellationToken)
        => await context.Set<OpportunityDocument>().Where(d => d.OpportunityId == opportunityId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public void Remove(object entity) => context.Remove(entity);
}



/// <summary>Profiles and tags on EF Core.</summary>
public sealed class EfProfileStore(EolentDbContext context) : IProfileStore
{
    /// <inheritdoc />
    public Task<CrmProfile?> FindAsync(string partyKind, Guid partyId, CancellationToken cancellationToken)
        => context.Set<CrmProfile>().SingleOrDefaultAsync(p => p.PartyKind == partyKind && p.PartyId == partyId, cancellationToken);

    /// <inheritdoc />
    public void Add(CrmProfile profile) => context.Set<CrmProfile>().Add(profile);

    /// <inheritdoc />
    public void Add(StageChange change) => context.Set<StageChange>().Add(change);

    /// <inheritdoc />
    public async Task<IReadOnlyList<StageChange>> GetChangesAsync(Guid profileId, CancellationToken cancellationToken)
        => await context.Set<StageChange>().AsNoTracking().Where(c => c.ProfileId == profileId).OrderBy(static c => c.ChangedAt).ThenBy(static c => c.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Tag>> GetTagsAsync(string recordKind, Guid recordId, CancellationToken cancellationToken)
        => await context.Set<Tag>().Where(t => t.RecordKind == recordKind && t.RecordId == recordId).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(Tag tag) => context.Set<Tag>().Add(tag);

    /// <inheritdoc />
    public void Remove(Tag tag) => context.Set<Tag>().Remove(tag);

    /// <inheritdoc />
    public async Task<IReadOnlyList<TagCount>> ListTagsAsync(CancellationToken cancellationToken)
    {
        // Grouped in the database; the page is capped so a tenant with many labels never loads them all.
        var rows = await context.Set<Tag>().AsNoTracking().GroupBy(static t => t.LabelKey)
            .Select(static g => new { Label = g.Min(static t => t.Label)!, Count = g.Count() })
            .OrderByDescending(static r => r.Count).ThenBy(static r => r.Label).Take(500)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(static r => new TagCount(r.Label, r.Count))];
    }
}

/// <summary>The read-only report queries (PRD Q1 to Q7): projections of stored rows, never written.</summary>
public sealed class EfReportStore(EolentDbContext context) : IReportStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportStage>> GetStagesAsync(Guid? pipelineId, CancellationToken cancellationToken)
        => await context.Set<PipelineStage>().AsNoTracking().Where(s => pipelineId == null || s.PipelineId == pipelineId).Select(static s => new ReportStage(s.Id, s.PipelineId, s.Name, s.Kind, s.SortOrder)).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportOpportunity>> GetOpportunitiesAsync(ReportFilter filter, CancellationToken cancellationToken)
        => await context.Set<Opportunity>().AsNoTracking()
            .Where(o => o.ErasedAt == null && o.CreatedAt <= filter.To && (o.ClosedAt == null || o.ClosedAt >= filter.From)
                && (filter.OwnerId == null || o.OwnerId == filter.OwnerId) && (filter.PipelineId == null || o.PipelineId == filter.PipelineId) && (filter.Source == null || o.Source == filter.Source))
            .Select(static o => new ReportOpportunity(o.Id, o.Name, o.PipelineId, o.StageId, o.Value, o.Currency, o.Probability, o.OwnerId, o.Source, o.CreatedAt, o.ClosedAt))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportLeadRow>> GetLeadRowsAsync(ReportFilter filter, CancellationToken cancellationToken)
    {
        var changes = context.Set<LeadStatusChange>();
        var opportunities = context.Set<Opportunity>();
        var stages = context.Set<PipelineStage>();
        return await context.Set<Lead>().AsNoTracking()
            .Where(l => l.ErasedAt == null && l.Status != LeadStatuses.Merged && l.CreatedAt >= filter.From && l.CreatedAt <= filter.To && (filter.OwnerId == null || l.OwnerId == filter.OwnerId) && (filter.Source == null || l.Source == filter.Source))
            .Select(l => new ReportLeadRow(
                l.Source,
                changes.Any(c => c.LeadId == l.Id && c.ToStatus == LeadStatuses.Qualified),
                l.Status == LeadStatuses.Converted,
                l.ConvertedOpportunityId != null && opportunities.Any(o => o.Id == l.ConvertedOpportunityId && stages.Any(s => s.Id == o.StageId && s.Kind == StageKinds.Won))))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportActivityCount>> GetDoneActivitiesAsync(ReportFilter filter, CancellationToken cancellationToken)
        => await context.Set<Activity>().AsNoTracking()
            .Where(a => a.DoneAt != null && a.DoneAt >= filter.From && a.DoneAt <= filter.To && (filter.OwnerId == null || a.OwnerId == filter.OwnerId))
            .GroupBy(static a => new { a.OwnerId, a.Kind })
            .Select(static g => new ReportActivityCount(g.Key.OwnerId, g.Key.Kind, g.Count()))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportOverdue>> GetOverdueTasksAsync(Guid? ownerId, DateTimeOffset now, CancellationToken cancellationToken)
        => await context.Set<Activity>().AsNoTracking()
            .Where(a => a.Kind == ActivityKinds.Task && a.DoneAt == null && a.DueAt != null && a.DueAt < now && (ownerId == null || a.OwnerId == ownerId))
            .GroupBy(static a => a.OwnerId)
            .Select(static g => new ReportOverdue(g.Key, g.Count()))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportStaleRow>> GetStaleOpportunitiesAsync(ReportFilter filter, DateTimeOffset now, DateTimeOffset staleBefore, int max, CancellationToken cancellationToken)
    {
        var openDeals = context.Set<Opportunity>().AsNoTracking().Where(o => o.ErasedAt == null && o.ClosedAt == null && (filter.OwnerId == null || o.OwnerId == filter.OwnerId) && (filter.PipelineId == null || o.PipelineId == filter.PipelineId) && (filter.Source == null || o.Source == filter.Source));
        var links = context.Set<ActivityLink>().AsNoTracking().Where(l => l.RecordKind == RecordKinds.Opportunity && openDeals.Any(o => o.Id == l.RecordId));
        var steps = context.Set<Activity>().AsNoTracking().Where(EfActivityStore.OpenStep(now));
        var past = context.Set<Activity>().AsNoTracking().Where(a => a.At <= now);
        var candidates = openDeals
            .Select(o => new
            {
                o.Id,
                o.Name,
                o.OwnerId,
                o.PipelineId,
                o.StageId,
                o.CreatedAt,
                HasStep = links.Any(l => l.RecordId == o.Id && steps.Any(a => a.Id == l.ActivityId)),
                Last = links.Where(l => l.RecordId == o.Id).Join(past, static l => l.ActivityId, static a => a.Id, static (_, a) => (DateTimeOffset?)a.At).Max(),
            });
        var rows = await candidates.Where(x => !x.HasStep || (x.Last ?? x.CreatedAt) < staleBefore)
            .OrderBy(static x => x.CreatedAt).ThenBy(static x => x.Id).Take(max)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(static x => new ReportStaleRow(x.Id, x.Name, x.OwnerId, x.PipelineId, x.StageId, x.HasStep, x.Last, x.CreatedAt))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportStageChange>> GetStageChangesAsync(ReportFilter filter, CancellationToken cancellationToken)
    {
        var changes = context.Set<StageChange>().AsNoTracking();
        var profiles = context.Set<CrmProfile>().AsNoTracking().Where(p => filter.OwnerId == null || p.OwnerId == filter.OwnerId);
        return await changes.Where(c => c.ChangedAt <= filter.To
                && profiles.Any(p => p.Id == c.ProfileId)
                && changes.Any(c2 => c2.ProfileId == c.ProfileId && c2.ChangedAt >= filter.From && c2.ChangedAt <= filter.To))
            .OrderBy(static c => c.ChangedAt)
            .Select(static c => new ReportStageChange(c.ProfileId, c.FromStage, c.ToStage, c.ChangedAt))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }
}


/// <summary>The store of mailboxes and their folders (PRD E4).</summary>
public sealed class EfMailboxStore(EolentDbContext context) : IMailboxStore
{
    /// <inheritdoc />
    public Task<Mailbox?> GetAsync(Guid id, CancellationToken cancellationToken) => context.Set<Mailbox>().SingleOrDefaultAsync(m => m.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Mailbox>> ListAsync(CancellationToken cancellationToken)
        => await context.Set<Mailbox>().AsNoTracking().Where(static m => m.Status != MailboxStatuses.Removing).OrderBy(static m => m.Name).ThenBy(static m => m.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Mailbox>> ListActiveAsync(int max, CancellationToken cancellationToken)
        => await context.Set<Mailbox>().AsNoTracking().Where(static m => m.Status == MailboxStatuses.Active).OrderBy(static m => m.LastPolledAt == null ? 0 : 1).ThenBy(static m => m.LastPolledAt).ThenBy(static m => m.Id).Take(max).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MailboxFolder>> GetFoldersAsync(Guid mailboxId, CancellationToken cancellationToken)
        => await context.Set<MailboxFolder>().Where(f => f.MailboxId == mailboxId).OrderBy(static f => f.Name).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<string>>> GetFolderNamesAsync(IReadOnlyCollection<Guid> mailboxIds, CancellationToken cancellationToken)
    {
        var rows = await context.Set<MailboxFolder>().AsNoTracking().Where(f => mailboxIds.Contains(f.MailboxId)).OrderBy(static f => f.Name).Select(static f => new { f.MailboxId, f.Name }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.GroupBy(static r => r.MailboxId).ToDictionary(static g => g.Key, static g => (IReadOnlyList<string>)[.. g.Select(static r => r.Name)]);
    }

    /// <inheritdoc />
    public Task<MailboxFolder?> GetFolderAsync(Guid id, CancellationToken cancellationToken) => context.Set<MailboxFolder>().SingleOrDefaultAsync(f => f.Id == id, cancellationToken);

    /// <inheritdoc />
    public void Add(Mailbox mailbox) => context.Set<Mailbox>().Add(mailbox);

    /// <inheritdoc />
    public void Add(MailboxFolder folder) => context.Set<MailboxFolder>().Add(folder);

    /// <inheritdoc />
    public void Remove(Mailbox mailbox) => context.Set<Mailbox>().Remove(mailbox);

    /// <inheritdoc />
    public void Remove(MailboxFolder folder) => context.Set<MailboxFolder>().Remove(folder);
}
