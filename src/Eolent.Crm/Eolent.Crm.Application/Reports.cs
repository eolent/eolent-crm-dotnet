using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;

namespace Eolent.Crm.Application;

/// <summary>What a report is narrowed by (PRD Q1): a date range and optionally one owner, pipeline or source. A report never writes.</summary>
/// <param name="From">The start of the range (inclusive).</param>
/// <param name="To">The end of the range (inclusive).</param>
/// <param name="OwnerId">One owner, or null.</param>
/// <param name="PipelineId">One pipeline, or null.</param>
/// <param name="Source">One lead or opportunity source code, or null.</param>
public sealed record ReportFilter(DateTimeOffset From, DateTimeOffset To, Guid? OwnerId = null, Guid? PipelineId = null, string? Source = null);

/// <summary>A stage as the reports read it.</summary>
public sealed record ReportStage(Guid Id, Guid PipelineId, string Name, string Kind, int SortOrder);

/// <summary>An opportunity as the reports read it.</summary>
public sealed record ReportOpportunity(Guid Id, string Name, Guid PipelineId, Guid StageId, decimal? Value, string? Currency, int Probability, Guid? OwnerId, string Source, DateTimeOffset CreatedAt, DateTimeOffset? ClosedAt);

/// <summary>The path of one lead through the funnel.</summary>
public sealed record ReportLeadRow(string Source, bool Qualified, bool Converted, bool WonOpportunity);

/// <summary>Done activities of one owner and kind.</summary>
public sealed record ReportActivityCount(Guid? OwnerId, string Kind, int Count);

/// <summary>Open overdue tasks of one owner.</summary>
public sealed record ReportOverdue(Guid? OwnerId, int Count);

/// <summary>An open opportunity with what the stale report needs.</summary>
public sealed record ReportStaleRow(Guid Id, string Name, Guid? OwnerId, Guid PipelineId, Guid StageId, bool HasNextStep, DateTimeOffset? LastActivityAt, DateTimeOffset CreatedAt);

/// <summary>One lifecycle stage change with the previous change of the same profile.</summary>
public sealed record ReportStageChange(Guid ProfileId, string? FromStage, string ToStage, DateTimeOffset ChangedAt);

/// <summary>The read-only queries of the reports (PRD Q1); every one is a projection of stored rows.</summary>
public interface IReportStore
{
    /// <summary>The stages of the tenant, of one pipeline when given.</summary>
    Task<IReadOnlyList<ReportStage>> GetStagesAsync(Guid? pipelineId, CancellationToken cancellationToken);

    /// <summary>Opportunities created up to the end of the range and not closed before its start.</summary>
    Task<IReadOnlyList<ReportOpportunity>> GetOpportunitiesAsync(ReportFilter filter, CancellationToken cancellationToken);

    /// <summary>The leads created in the range, each with how far it got.</summary>
    Task<IReadOnlyList<ReportLeadRow>> GetLeadRowsAsync(ReportFilter filter, CancellationToken cancellationToken);

    /// <summary>Activities done in the range, counted per owner and kind.</summary>
    Task<IReadOnlyList<ReportActivityCount>> GetDoneActivitiesAsync(ReportFilter filter, CancellationToken cancellationToken);

    /// <summary>Open tasks past their due time, counted per owner.</summary>
    Task<IReadOnlyList<ReportOverdue>> GetOverdueTasksAsync(Guid? ownerId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// The open opportunities that have no next step (A4) or whose latest activity up to now, or else their creation, is before <paramref name="staleBefore"/>; oldest created first, at most <paramref name="max"/>. Chosen in the database.
    /// </summary>
    Task<IReadOnlyList<ReportStaleRow>> GetStaleOpportunitiesAsync(ReportFilter filter, DateTimeOffset now, DateTimeOffset staleBefore, int max, CancellationToken cancellationToken);

    /// <summary>The stage changes up to the end of the range of every profile that had one in the range, oldest first.</summary>
    Task<IReadOnlyList<ReportStageChange>> GetStageChangesAsync(ReportFilter filter, CancellationToken cancellationToken);
}

/// <summary>Per stage, per currency: how many, their value and the value weighted by probability.</summary>
public sealed record StageTotals(string? Currency, int Count, decimal Value, decimal Weighted);

/// <summary>The most stale deals one answer holds.</summary>
public static class ReportLimits
{
    /// <summary>At most this many stale deals are returned, oldest created first; the answer says when there were more.</summary>
    public const int StaleDeals = 500;
}

/// <summary>One stage of the pipeline report (Q2): <paramref name="Count"/> is every open opportunity in the stage, <paramref name="Unvalued"/> those among them without a value; the totals hold the valued ones only.</summary>
public sealed record PipelineStageReport(Guid StageId, Guid PipelineId, string Name, string Kind, int Count, int Unvalued, IReadOnlyList<StageTotals> Totals);

/// <summary>One source of the conversion report (Q3).</summary>
public sealed record SourceConversion(string Source, int Leads, int Qualified, int Converted, int ConvertedWithWon);

/// <summary>The sales figures of one currency (Q4).</summary>
public sealed record SalesCurrency(string? Currency, int Won, decimal? AverageWonValue, double? AverageCycleDays, double? MedianCycleDays, double? Velocity);

/// <summary>The sales figures (Q4).</summary>
public sealed record SalesReport(int Won, int Lost, double? WinRate, int Open, IReadOnlyList<SalesCurrency> Currencies);

/// <summary>Done activities of one owner and kind, and the owner's overdue tasks (Q5).</summary>
public sealed record ActivityReportRow(Guid? OwnerId, string Kind, int Done);

/// <summary>The activity report (Q5).</summary>
public sealed record ActivityReport(IReadOnlyList<ActivityReportRow> Done, IReadOnlyList<ReportOverdue> OverdueTasks);

/// <summary>The stale deals, oldest created first, and whether more than the limit matched (Q6).</summary>
/// <param name="Items">The deals.</param>
/// <param name="Truncated">True when more deals matched than <see cref="ReportLimits.StaleDeals"/>.</param>
public sealed record StaleReport(IReadOnlyList<StaleDeal> Items, bool Truncated);

/// <summary>A stale open opportunity (Q6).</summary>
public sealed record StaleDeal(Guid Id, string Name, Guid? OwnerId, Guid PipelineId, Guid StageId, bool NoNextStep, bool NoRecentActivity, DateTimeOffset? LastActivityAt);

/// <summary>One lifecycle stage of the funnel (Q7): how many profiles entered it.</summary>
public sealed record FunnelStage(string Stage, int Entered);

/// <summary>The median time between two consecutive stages (Q7), in days.</summary>
public sealed record FunnelTransition(string? From, string To, int Count, double MedianDays);

/// <summary>The lifecycle funnel (Q7).</summary>
public sealed record FunnelReport(IReadOnlyList<FunnelStage> Stages, IReadOnlyList<FunnelTransition> Transitions);

/// <summary>The names of the settings of the reports.</summary>
public static class CrmReportSettings
{
    /// <summary>Days without activity after which an open opportunity is stale (PRD Q6).</summary>
    public const string StaleDays = "Crm.Stale.Days";
}

/// <summary>The reports (PRD Q1 to Q7): computed on request from the stored history, never stored.</summary>
public sealed class ReportService(IReportStore store, ISettings settings, ITenantContext tenants, TimeProvider time)
{
    /// <summary>The longest range a report takes, in days.</summary>
    public const int MaxRangeDays = 800;

    /// <summary>Checks the range: both ends given, in order, at most <see cref="MaxRangeDays"/> days.</summary>
    public static ReportFilter Check(DateTimeOffset? from, DateTimeOffset? to, Guid? ownerId, Guid? pipelineId, string? source)
    {
        var problems = new List<ValidationItem>();
        if (from is null)
        {
            problems.Add(ValidationItem.Required("from"));
        }

        if (to is null)
        {
            problems.Add(ValidationItem.Required("to"));
        }

        if (from is { } f && to is { } t && (t < f || (t - f).TotalDays > MaxRangeDays))
        {
            problems.Add(ValidationItem.Invalid("to"));
        }

        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }

        return new ReportFilter(from!.Value, to!.Value, ownerId, pipelineId, CrmText.Clean(source));
    }

    /// <summary>Q2: the open opportunities per stage, with the number, the value and the value weighted by probability per currency.</summary>
    public async Task<IReadOnlyList<PipelineStageReport>> PipelineAsync(ReportFilter filter, CancellationToken cancellationToken)
    {
        var stages = await store.GetStagesAsync(filter.PipelineId, cancellationToken).ConfigureAwait(false);
        var open = (await store.GetOpportunitiesAsync(filter, cancellationToken).ConfigureAwait(false)).Where(o => o.ClosedAt is null || o.ClosedAt > filter.To).ToList();
        return [.. stages.OrderBy(static s => s.PipelineId).ThenBy(static s => s.SortOrder).Select(s =>
        {
            var inStage = open.Where(o => o.StageId == s.Id).ToList();
            var totals = inStage.Where(static o => o.Value is not null).GroupBy(static o => o.Currency ?? string.Empty).OrderBy(static g => g.Key, StringComparer.Ordinal)
                .Select(static g => new StageTotals(g.Key.Length == 0 ? null : g.Key, g.Count(), g.Sum(static o => o.Value!.Value), g.Sum(static o => o.Value!.Value * o.Probability / 100m))).ToList();
            return new PipelineStageReport(s.Id, s.PipelineId, s.Name, s.Kind, inStage.Count, inStage.Count(static o => o.Value is null), totals);
        })];
    }

    /// <summary>Q3: per lead source, the leads created in the range, how many became qualified, converted, and converted with a won opportunity.</summary>
    public async Task<IReadOnlyList<SourceConversion>> ConversionBySourceAsync(ReportFilter filter, CancellationToken cancellationToken)
        => [.. (await store.GetLeadRowsAsync(filter, cancellationToken).ConfigureAwait(false)).GroupBy(static r => r.Source).OrderBy(static g => g.Key, StringComparer.Ordinal)
            .Select(static g => new SourceConversion(g.Key, g.Count(), g.Count(static r => r.Qualified), g.Count(static r => r.Converted), g.Count(static r => r.WonOpportunity)))];

    /// <summary>Q4: win rate, average won value, sales cycle and velocity; the velocity of a currency uses the open opportunities of that currency.</summary>
    public async Task<SalesReport> SalesAsync(ReportFilter filter, CancellationToken cancellationToken)
    {
        var kinds = (await store.GetStagesAsync(filter.PipelineId, cancellationToken).ConfigureAwait(false)).ToDictionary(static s => s.Id, static s => s.Kind);
        var all = await store.GetOpportunitiesAsync(filter, cancellationToken).ConfigureAwait(false);
        var closed = all.Where(o => o.ClosedAt is { } c && c >= filter.From && c <= filter.To).ToList();
        var won = closed.Where(o => kinds.GetValueOrDefault(o.StageId) == StageKinds.Won).ToList();
        var lost = closed.Count(o => kinds.GetValueOrDefault(o.StageId) == StageKinds.Lost);
        var stillOpen = all.Where(o => o.ClosedAt is null || o.ClosedAt > filter.To).ToList();
        var open = stillOpen.Count;
        var openBy = stillOpen.GroupBy(static o => o.Currency ?? string.Empty).ToDictionary(static g => g.Key, static g => g.Count(), StringComparer.Ordinal);
        double? rate = won.Count + lost == 0 ? null : (double)won.Count / (won.Count + lost);
        var currencies = new List<SalesCurrency>();
        foreach (var group in won.GroupBy(static o => o.Currency ?? string.Empty).OrderBy(static g => g.Key, StringComparer.Ordinal))
        {
            var valued = group.Where(static o => o.Value is not null).ToList();
            decimal? average = valued.Count == 0 ? null : valued.Average(static o => o.Value!.Value);
            var cycles = group.Select(static o => (o.ClosedAt!.Value - o.CreatedAt).TotalDays).Order().ToList();
            double? meanCycle = cycles.Count == 0 ? null : cycles.Average();
            double? velocity = rate is { } r && average is { } avg && meanCycle is > 0 ? openBy.GetValueOrDefault(group.Key) * r * (double)avg / meanCycle : null;
            currencies.Add(new SalesCurrency(group.Key.Length == 0 ? null : group.Key, group.Count(), average, meanCycle, Median(cycles), velocity));
        }

        return new SalesReport(won.Count, lost, rate, open, currencies);
    }

    /// <summary>Q5: activities done per owner and kind in the range, and the open tasks that are overdue now.</summary>
    public async Task<ActivityReport> ActivityAsync(ReportFilter filter, CancellationToken cancellationToken)
    {
        var done = await store.GetDoneActivitiesAsync(filter, cancellationToken).ConfigureAwait(false);
        var overdue = await store.GetOverdueTasksAsync(filter.OwnerId, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        return new ActivityReport([.. done.OrderBy(static d => d.OwnerId).ThenBy(static d => d.Kind, StringComparer.Ordinal).Select(static d => new ActivityReportRow(d.OwnerId, d.Kind, d.Count))], overdue);
    }

    /// <summary>Q6: open opportunities with no next step, or with no activity for <c>Crm.Stale.Days</c> days (default 14), as of now; at most <see cref="ReportLimits.StaleDeals"/>, oldest created first.</summary>
    public async Task<StaleReport> StaleAsync(ReportFilter filter, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var configured = await settings.GetAsync<int>(CrmReportSettings.StaleDays, new SettingContext(tenants.CurrentTenantId), cancellationToken).ConfigureAwait(false);
        var days = configured > 0 ? configured : 14;
        var limit = now.AddDays(-days);
        var rows = await store.GetStaleOpportunitiesAsync(filter, now, limit, ReportLimits.StaleDeals + 1, cancellationToken).ConfigureAwait(false);
        var items = rows.Take(ReportLimits.StaleDeals).Select(o => new StaleDeal(o.Id, o.Name, o.OwnerId, o.PipelineId, o.StageId, !o.HasNextStep, (o.LastActivityAt ?? o.CreatedAt) < limit, o.LastActivityAt));
        return new StaleReport([.. items.OrderBy(static d => d.LastActivityAt ?? DateTimeOffset.MinValue).ThenBy(static d => d.Id)], rows.Count > ReportLimits.StaleDeals);
    }

    /// <summary>Q7: how many profiles entered each lifecycle stage in the range and the median days between consecutive stages.</summary>
    public async Task<FunnelReport> FunnelAsync(ReportFilter filter, CancellationToken cancellationToken)
    {
        var changes = (await store.GetStageChangesAsync(filter, cancellationToken).ConfigureAwait(false)).GroupBy(static c => c.ProfileId).ToList();
        var entered = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
        var gaps = new Dictionary<(string?, string), List<double>>();
        foreach (var profile in changes)
        {
            ReportStageChange? previous = null;
            foreach (var change in profile.OrderBy(static c => c.ChangedAt))
            {
                if (change.ChangedAt >= filter.From && change.ChangedAt <= filter.To)
                {
                    if (!entered.TryGetValue(change.ToStage, out var set))
                    {
                        entered[change.ToStage] = set = [];
                    }

                    set.Add(profile.Key);
                    if (previous is not null)
                    {
                        var key = (previous.ToStage, change.ToStage);
                        if (!gaps.TryGetValue(key, out var list))
                        {
                            gaps[key] = list = [];
                        }

                        list.Add((change.ChangedAt - previous.ChangedAt).TotalDays);
                    }
                }

                previous = change;
            }
        }

        return new FunnelReport(
            [.. entered.OrderBy(static e => e.Key, StringComparer.Ordinal).Select(static e => new FunnelStage(e.Key, e.Value.Count))],
            [.. gaps.OrderBy(static g => g.Key.Item1, StringComparer.Ordinal).ThenBy(static g => g.Key.Item2, StringComparer.Ordinal).Select(static g => new FunnelTransition(g.Key.Item1, g.Key.Item2, g.Value.Count, Median(g.Value.Order().ToList())!.Value))]);
    }

    private static double? Median(List<double> sorted)
        => sorted.Count == 0 ? null : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[(sorted.Count / 2) - 1] + sorted[sorted.Count / 2]) / 2;
}
