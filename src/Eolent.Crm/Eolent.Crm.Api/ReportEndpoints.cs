using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Crm.Application;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Crm.Api;

/// <summary>The envelope of a report that is a list.</summary>
/// <typeparam name="T">The row type.</typeparam>
/// <param name="Items">The rows.</param>
public sealed record ReportItems<T>(IReadOnlyList<T> Items);

/// <summary>The reports (PRD Q1 to Q7): read-only operations over a date range, narrowed by owner, pipeline or source.</summary>
public static class ReportEndpoints
{
    private const string Module = "crm";

    // The parameters each report takes; any other is refused with a 400, never ignored.
    private sealed record Use(bool Range, bool Pipeline, bool Source);

    /// <summary>Maps the report operations.</summary>
    public static IEndpointRouteBuilder MapReports(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        Map(endpoints, "pipeline", typeof(ReportItems<PipelineStageReport>), "crmReportsPipeline", "Opportunity", "Pipeline (Q2): the open opportunities per stage as of the end of the range (created by then, not closed before it, not erased). Per stage: count (all open deals), unvalued (those without a value) and, per currency, the number, value and probability-weighted value of the valued ones. Takes from, to, ownerId, pipelineId, source.", new Use(true, true, true), static async (f, s, ct) => Results.Json(new ReportItems<PipelineStageReport>(await s.PipelineAsync(f, ct).ConfigureAwait(false))));
        Map(endpoints, "conversion-by-source", typeof(ReportItems<SourceConversion>), "crmReportsConversionBySource", "Lead", "Conversion by source (Q3): per lead source, the leads created in the range (erased and merged leads are not counted), how many became qualified, how many were converted and how many of those have a won opportunity. Takes from, to, ownerId, source.", new Use(true, false, true), static async (f, s, ct) => Results.Json(new ReportItems<SourceConversion>(await s.ConversionBySourceAsync(f, ct).ConfigureAwait(false))));
        Map(endpoints, "sales", typeof(SalesReport), "crmReportsSales", "Opportunity", "Sales (Q4): the opportunities closed in the range (not erased) by stage kind: win rate (won over won plus lost), open deals as of the range end, and per currency the won count, average won value (null when no won deal has a value), cycle days (average, median) and velocity. Deals without a currency form one group with a null currency. Takes from, to, ownerId, pipelineId, source.", new Use(true, true, true), static async (f, s, ct) => Results.Json(await s.SalesAsync(f, ct).ConfigureAwait(false)));
        Map(endpoints, "activity", typeof(ActivityReport), "crmReportsActivity", "Activity", "Activity (Q5): activities done in the range per owner and kind, and the open tasks overdue now per owner. Takes from, to, ownerId.", new Use(true, false, false), static async (f, s, ct) => Results.Json(await s.ActivityAsync(f, ct).ConfigureAwait(false)));
        Map(endpoints, "stale-deals", typeof(StaleReport), "crmReportsStaleDeals", "Opportunity", "Stale deals (Q6), as of now: open opportunities (not erased) with no next step or with no activity for Crm.Stale.Days days (default 14), oldest created first, at most 500 (truncated says when there were more). Takes ownerId, pipelineId, source; there is no range.", new Use(false, true, true), static async (f, s, ct) => Results.Json(await s.StaleAsync(f, ct).ConfigureAwait(false)));
        Map(endpoints, "lifecycle-funnel", typeof(FunnelReport), "crmReportsLifecycleFunnel", "CrmProfile", "Lifecycle funnel (Q7): the profiles that entered each lifecycle stage in the range and the median days between consecutive stages. Takes from, to, ownerId.", new Use(true, false, false), static async (f, s, ct) => Results.Json(await s.FunnelAsync(f, ct).ConfigureAwait(false)));
        return endpoints;
    }

    private static void Map(IEndpointRouteBuilder endpoint, string path, Type response, string operation, string entity, string summary, Use use, Func<ReportFilter, ReportService, System.Threading.CancellationToken, Task<IResult>> run)
    {
        var builder = endpoint.MapGet("/api/v1/crm/reports/" + path, async (HttpContext context, ReportService service) => await run(Read(context.Request, use), service, context.RequestAborted).ConfigureAwait(false))
            .RequirePermission("Crm.Reports.Read")
            .EolentOperation(Module, operation, Tenancy.TenantScoped, entity, summary)
            .WithQueryParameter("ownerId", "string", "Only this owner.", format: "uuid");
        if (use.Range)
        {
            builder.WithQueryParameter("from", "string", "The start of the range (ISO 8601 date or date and time, inclusive).", required: true, format: "date-time")
                .WithQueryParameter("to", "string", "The end of the range (inclusive); at most 800 days after from.", required: true, format: "date-time");
        }

        if (use.Pipeline)
        {
            builder.WithQueryParameter("pipelineId", "string", "Only this pipeline.", format: "uuid");
        }

        if (use.Source)
        {
            builder.WithQueryParameter("source", "string", "Only this source code.");
        }

        builder.Produces(StatusCodes.Status200OK, response).ProducesProblem(StatusCodes.Status400BadRequest);
    }

    private static ReportFilter Read(HttpRequest request, Use use)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "ownerId" };
        if (use.Range)
        {
            allowed.Add("from");
            allowed.Add("to");
        }

        if (use.Pipeline)
        {
            allowed.Add("pipelineId");
        }

        if (use.Source)
        {
            allowed.Add("source");
        }

        var unsupported = request.Query.Keys.Where(k => !allowed.Contains(k)).Order(StringComparer.Ordinal).ToList();
        if (unsupported.Count > 0)
        {
            throw new EolentValidationException([.. unsupported.Select(static k => ValidationItem.InvalidParameter(k))]);
        }

        DateTimeOffset? Date(string name, bool endOfDay)
        {
            var text = request.Query[name].ToString();
            if (text.Length == 0)
            {
                return null;
            }

            if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter(name)]);
            }

            return endOfDay && text.Length <= 10 ? value.AddDays(1).AddTicks(-1) : value;
        }

        Guid? Id(string name)
        {
            var text = request.Query[name].ToString();
            return text.Length == 0 ? null : Guid.TryParse(text, out var id) ? id : throw new EolentValidationException([ValidationItem.InvalidParameter(name)]);
        }

        var source = request.Query["source"].ToString();
        return use.Range
            ? ReportService.Check(Date("from", false), Date("to", true), Id("ownerId"), Id("pipelineId"), source)
            : new ReportFilter(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, Id("ownerId"), Id("pipelineId"), CrmText.Clean(source));
    }
}
