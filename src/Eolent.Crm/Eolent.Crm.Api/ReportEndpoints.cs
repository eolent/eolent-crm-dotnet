using System;
using System.Collections.Generic;
using System.Globalization;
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

    /// <summary>Maps the report operations.</summary>
    public static IEndpointRouteBuilder MapReports(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        Map(endpoints, "pipeline", "crmReportsPipeline", "Opportunity", "Pipeline report (Q2): per stage the number of open opportunities, their value and the value weighted by probability, per currency. The range limits to opportunities created by its end and not closed before its start.", true, static async (f, s, ct) => Results.Json(new ReportItems<PipelineStageReport>(await s.PipelineAsync(f, ct).ConfigureAwait(false))));
        Map(endpoints, "conversion-by-source", "crmReportsConversionBySource", "Lead", "Conversion by source (Q3): per lead source, the leads created in the range, how many became qualified, how many were converted, and how many of those have a won opportunity.", false, static async (f, s, ct) => Results.Json(new ReportItems<SourceConversion>(await s.ConversionBySourceAsync(f, ct).ConfigureAwait(false))));
        Map(endpoints, "sales", "crmReportsSales", "Opportunity", "Sales figures (Q4): win rate (won over won plus lost, closed in the range), average won value, sales cycle in days (average and median) and velocity, per currency.", true, static async (f, s, ct) => Results.Json(await s.SalesAsync(f, ct).ConfigureAwait(false)));
        Map(endpoints, "activity", "crmReportsActivity", "Activity", "Activity (Q5): activities done in the range per owner and kind, and the open tasks that are overdue now per owner.", false, static async (f, s, ct) => Results.Json(await s.ActivityAsync(f, ct).ConfigureAwait(false)));
        Map(endpoints, "stale-deals", "crmReportsStaleDeals", "Opportunity", "Stale deals (Q6): open opportunities with no next step or with no activity for Crm.Stale.Days days (default 14). The range is not used; the answer is as of now.", true, static async (f, s, ct) => Results.Json(new ReportItems<StaleDeal>(await s.StaleAsync(f, ct).ConfigureAwait(false))));
        Map(endpoints, "lifecycle-funnel", "crmReportsLifecycleFunnel", "CrmProfile", "Lifecycle funnel (Q7): the profiles that entered each lifecycle stage in the range and the median days between consecutive stages. Narrowed by owner only.", false, static async (f, s, ct) => Results.Json(await s.FunnelAsync(f, ct).ConfigureAwait(false)));
        return endpoints;
    }

    private static void Map(IEndpointRouteBuilder endpoint, string path, string operation, string entity, string summary, bool pipelineAndSource, Func<ReportFilter, ReportService, System.Threading.CancellationToken, Task<IResult>> run)
    {
        var builder = endpoint.MapGet("/api/v1/crm/reports/" + path, async (HttpContext context, ReportService service) => await run(Read(context.Request), service, context.RequestAborted).ConfigureAwait(false))
            .RequirePermission("Crm.Reports.Read")
            .EolentOperation(Module, operation, Tenancy.TenantScoped, entity, summary)
            .WithQueryParameter("from", "string", "The start of the range (ISO 8601 date or date and time, inclusive).", required: true, format: "date-time")
            .WithQueryParameter("to", "string", "The end of the range (inclusive); at most 800 days after from.", required: true, format: "date-time")
            .WithQueryParameter("ownerId", "string", "Only this owner.", format: "uuid");
        if (pipelineAndSource)
        {
            builder.WithQueryParameter("pipelineId", "string", "Only this pipeline.", format: "uuid")
                .WithQueryParameter("source", "string", "Only this source code.");
        }
    }

    private static ReportFilter Read(HttpRequest request)
    {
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

        return ReportService.Check(Date("from", false), Date("to", true), Id("ownerId"), Id("pipelineId"), request.Query["source"].ToString());
    }
}
