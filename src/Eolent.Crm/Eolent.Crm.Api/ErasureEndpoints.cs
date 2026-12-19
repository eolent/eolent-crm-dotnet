using System;
using System.Threading.Tasks;
using Eolent.Crm.Application;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Crm.Api;

/// <summary>Erasure on a data-protection request (PRD D1).</summary>
internal static class ErasureEndpoints
{
    private const string Module = CrmEndpoints.Module;

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/crm/leads/{leadId}/actions/erase", (Func<string, HttpContext, ErasureService, Task<IResult>>)EraseLeadAsync)
            .RequirePermission("Crm.Erase")
            .EolentOperation(Module, "crmLeadsErase", Tenancy.TenantScoped, "Lead", "Erase the personal data of a lead on a data-protection request, in place and for good: name, e-mail, phone, company name and note are replaced or cleared, the address is free for a new lead, the lead's address is removed from every logged message (a message nobody else is on loses subject, stored body and attachment names), the data of its signals and its consent and suppression rows are removed, and crm.lead.erased is published. Ids stay. A repeat answers 204 and changes nothing. Needs Crm.Erase.")
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapPost("/api/v1/crm/opportunities/{opportunityId}/actions/erase", (Func<string, HttpContext, ErasureService, Task<IResult>>)EraseOpportunityAsync)
            .RequirePermission("Crm.Erase")
            .EolentOperation(Module, "crmOpportunitiesErase", Tenancy.TenantScoped, "Opportunity", "Erase the personal data of an opportunity on a data-protection request, in place and for good: the name is replaced, contacts and related-document titles are removed, the bodies of the activities linked only to it are removed and so is its logged mail; stage, value, dates and history stay. A repeat answers 204 and changes nothing. Needs Crm.Erase.")
            .Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> EraseLeadAsync(string leadId, HttpContext context, ErasureService service)
    {
        await service.EraseLeadAsync(Guid.TryParse(leadId, out var id) ? id : throw EolentException.NotFound(), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> EraseOpportunityAsync(string opportunityId, HttpContext context, ErasureService service)
    {
        await service.EraseOpportunityAsync(Guid.TryParse(opportunityId, out var id) ? id : throw EolentException.NotFound(), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }
}
