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
