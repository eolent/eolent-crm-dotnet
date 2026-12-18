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
    public async Task<LeadPage> ListAsync(LeadFilter filter, int limit, LeadPosition? after, CancellationToken cancellationToken)
    {
        var items = Filter(filter).AsNoTracking();
        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = items.Where(l => l.CreatedAt < at || (l.CreatedAt == at && l.Id.CompareTo(id) < 0));
        }

        var page = await items.OrderByDescending(static l => l.CreatedAt).ThenByDescending(static l => l.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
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
    public async Task<OpportunityPage> ListAsync(OpportunityFilter filter, int limit, OpportunityPosition? after, CancellationToken cancellationToken)
    {
        var items = Filter(filter).AsNoTracking();
        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = items.Where(o => o.CreatedAt < at || (o.CreatedAt == at && o.Id.CompareTo(id) < 0));
        }

        var page = await items.OrderByDescending(static o => o.CreatedAt).ThenByDescending(static o => o.Id).Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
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

        if (!string.IsNullOrWhiteSpace(filter.Text))
        {
            var text = filter.Text.Trim().ToLowerInvariant();
            all = all.Where(o => o.SearchKey != null && o.SearchKey.Contains(text));
        }

        return all;
    }
}
