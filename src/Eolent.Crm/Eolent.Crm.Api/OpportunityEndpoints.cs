using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Eolent.Crm.Application;
using Eolent.Crm.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Crm.Api;

/// <summary>A stage as the API shows it.</summary>
public sealed record StageResponse(Guid Id, string Name, string Kind, int Probability, int SortOrder, string Version);

/// <summary>A pipeline with its stages.</summary>
public sealed record PipelineResponse(Guid Id, string Name, bool Active, string Version, IReadOnlyList<StageResponse> Stages);

/// <summary>The pipelines of the tenant.</summary>
public sealed record PipelineListResponse(IReadOnlyList<PipelineResponse> Items);

/// <summary>Body of <c>crmPipelinesUpdate</c>.</summary>
public sealed record UpdatePipelineBody(string? Name, bool? Active);

/// <summary>Body of <c>crmPipelineStagesUpdate</c>: every property is optional.</summary>
public sealed record UpdateStageBody(string? Name, int? Probability, string? Kind, int? SortOrder);

/// <summary>A further contact as the API shows it.</summary>
public sealed record ContactResponse(Guid PersonId, string? Role);

/// <summary>A related document as the API shows it.</summary>
public sealed record DocumentResponse(string Module, string EntityType, string EntityId, string Title);

/// <summary>An opportunity as the API shows it; a list leaves <c>contacts</c> and <c>documents</c> out.</summary>
public sealed record OpportunityResponse(
    Guid Id,
    string Name,
    Guid? CompanyId,
    Guid? PersonId,
    Guid PipelineId,
    Guid StageId,
    decimal? Value,
    string? Currency,
    DateOnly? ExpectedClose,
    int Probability,
    Guid? OwnerId,
    string Source,
    string? LostReason,
    DateTimeOffset? ClosedAt,
    IReadOnlyList<ContactResponse>? Contacts,
    IReadOnlyList<DocumentResponse>? Documents,
    string Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? NextStepAt = null,
    bool? Flagged = null);

/// <summary>The envelope of a list of opportunities.</summary>
public sealed record OpportunityListResponse(IReadOnlyList<OpportunityResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>Body of <c>crmOpportunitiesSetStage</c>.</summary>
public sealed record SetStageBody(Guid? StageId, string? LostReason);

/// <summary>Body of <c>crmOpportunitiesSetContacts</c>.</summary>
public sealed record SetContactsBody(IReadOnlyList<ContactInput>? Contacts);

/// <summary>Body of <c>crmOpportunitiesSetDocuments</c>.</summary>
public sealed record SetDocumentsBody(IReadOnlyList<DocumentInput>? Documents);

/// <summary>One move of an opportunity.</summary>
public sealed record StageChangeResponse(Guid? FromStageId, Guid ToStageId, string? LostReason, decimal? Value, string? Currency, DateTimeOffset ChangedAt, Guid? ChangedBy);

/// <summary>The stage history of an opportunity.</summary>
public sealed record StageHistoryResponse(IReadOnlyList<StageChangeResponse> Items);

/// <summary>The pipeline and opportunity operations (PRD O1 to O6).</summary>
internal static class OpportunityEndpoints
{
    private const string Module = CrmEndpoints.Module;
    private const string Cursor = "crm-opportunities";

    private static readonly ListQuerySpec Spec = new()
    {
        Filterable = [new ListFilterSpec("pipeline"), new ListFilterSpec("stage"), new ListFilterSpec("state"), new ListFilterSpec("owner"), new ListFilterSpec("company"), new ListFilterSpec("person"), new ListFilterSpec("flagged")],
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
        Searchable = true,
    };

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/crm/pipelines", (Func<HttpContext, PipelineService, Task<IResult>>)ListPipelinesAsync)
            .RequirePermission("Crm.Opportunities.Read")
            .EolentOperation(Module, "crmPipelinesList", Tenancy.TenantScoped, "Pipeline", "The pipelines with their stages: the active ones, or every one with includeInactive=true. A tenant starts with the pipeline sales.")
            .WithQueryParameter("includeInactive", "boolean", "Also the turned-off pipelines.")
            .Produces<PipelineListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/pipelines", (Func<HttpContext, PipelineService, Task<IResult>>)CreatePipelineAsync)
            .RequirePermission("Crm.Pipelines.Manage")
            .EolentOperation(Module, "crmPipelinesCreate", Tenancy.TenantScoped, "Pipeline", "Create a pipeline with its stages in order; it needs at least one open, one won and one lost stage. The name sales belongs to the pipeline every tenant starts with, so a pipeline of that name is refused with 409 (also as the very first call).")
            .Idempotent()
            .Accepts<NewPipeline>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<PipelineResponse>(StatusCodes.Status201Created);
        endpoints.MapPatch("/api/v1/crm/pipelines/{pipelineId}", (Func<string, HttpContext, PipelineService, Task<IResult>>)UpdatePipelineAsync)
            .RequirePermission("Crm.Pipelines.Manage")
            .EolentOperation(Module, "crmPipelinesUpdate", Tenancy.TenantScoped, "Pipeline", "Rename a pipeline or turn it on or off; a pipeline is never deleted.")
            .Accepts<UpdatePipelineBody>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<PipelineResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/pipelines/{pipelineId}/stages", (Func<string, HttpContext, PipelineService, Task<IResult>>)AddStageAsync)
            .RequirePermission("Crm.Pipelines.Manage")
            .EolentOperation(Module, "crmPipelineStagesCreate", Tenancy.TenantScoped, "Pipeline", "Add a stage at the end of a pipeline.")
            .Idempotent()
            .Accepts<NewStage>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<StageResponse>(StatusCodes.Status201Created);
        endpoints.MapPatch("/api/v1/crm/pipeline-stages/{stageId}", (Func<string, HttpContext, PipelineService, Task<IResult>>)UpdateStageAsync)
            .RequirePermission("Crm.Pipelines.Manage")
            .EolentOperation(Module, "crmPipelineStagesUpdate", Tenancy.TenantScoped, "Pipeline", "Rename a stage or change its probability, kind or position; the kind cannot change while opportunities are in the stage, and a pipeline keeps a stage of each kind.")
            .Accepts<UpdateStageBody>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<StageResponse>(StatusCodes.Status200OK);

        endpoints.MapGet("/api/v1/crm/opportunities", (Func<HttpContext, OpportunityService, ListCursorCodec, IActivityStore, TimeProvider, Eolent.Kernel.Authorization.ICallerAccessor, Eolent.Kernel.Authorization.IPermissionChecker, Task<IResult>>)ListAsync)
            .RequirePermission("Crm.Opportunities.Read")
            .EolentOperation(Module, "crmOpportunitiesList", Tenancy.TenantScoped, "Opportunity", "The opportunities, newest first, or oldest first with sort=createdAt; filter[pipeline], filter[stage], filter[state] (open, won or lost), filter[owner], filter[company], filter[person], filter[flagged]=true (open and without a next step to come, A4); q searches the name. Each item shows nextStepAt (the earliest open task not yet due or meeting not started) and flagged, only to a caller with Crm.Activities.Read (otherwise both are null and filter[flagged] is refused). A task always has a due date, so every open step has a date; a closed opportunity shows no nextStepAt and is not flagged. Reading the next steps is one more query per page for a caller with Crm.Activities.Read.")
            .EolentList(Spec)
            .Produces<OpportunityListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/opportunities", (Func<HttpContext, OpportunityService, Task<IResult>>)CreateAsync)
            .RequirePermission("Crm.Opportunities.Create")
            .EolentOperation(Module, "crmOpportunitiesCreate", Tenancy.TenantScoped, "Opportunity", "Create an opportunity for a company and/or a person (active records of Parties). Without a pipeline and stage it starts in the first open stage of the first active pipeline; a value needs a currency.")
            .Idempotent()
            .Accepts<NewOpportunity>("application/json")
            .EmitsETag()
            .Produces<OpportunityResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/crm/opportunities/{opportunityId}", (Func<string, HttpContext, OpportunityService, Task<IResult>>)GetAsync)
            .RequirePermission("Crm.Opportunities.Read")
            .EolentOperation(Module, "crmOpportunitiesGet", Tenancy.TenantScoped, "Opportunity", "One opportunity with its further contacts and related documents.")
            .EmitsETag()
            .Produces<OpportunityResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/crm/opportunities/{opportunityId}", (Func<string, HttpContext, OpportunityService, OptionService, Task<IResult>>)UpdateAsync)
            .RequirePermission("Crm.Opportunities.Update")
            .EolentOperation(Module, "crmOpportunitiesUpdate", Tenancy.TenantScoped, "Opportunity", "Change an opportunity (JSON Merge Patch); the probability changes only while it is open.")
            .Accepts<NewOpportunity>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<OpportunityResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/opportunities/{opportunityId}/actions/set-stage", (Func<string, HttpContext, OpportunityService, OptionService, Task<IResult>>)SetStageAsync)
            .RequirePermission("Crm.Opportunities.Update")
            .EolentOperation(Module, "crmOpportunitiesSetStage", Tenancy.TenantScoped, "Opportunity", "Move an opportunity to another stage of its pipeline. A lost stage needs a lostReason; a won stage sets the close time; leaving a won or lost stage needs Crm.Opportunities.Reopen and clears the close time and the reason.")
            .Accepts<SetStageBody>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<OpportunityResponse>(StatusCodes.Status200OK);
        endpoints.MapPut("/api/v1/crm/opportunities/{opportunityId}/contacts", (Func<string, HttpContext, OpportunityService, Task<IResult>>)SetContactsAsync)
            .RequirePermission("Crm.Opportunities.Update")
            .EolentOperation(Module, "crmOpportunitiesSetContacts", Tenancy.TenantScoped, "Opportunity", "Replace the further contacts (active Parties people, at most 20).")
            .Accepts<SetContactsBody>("application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<OpportunityResponse>(StatusCodes.Status200OK);
        endpoints.MapPut("/api/v1/crm/opportunities/{opportunityId}/documents", (Func<string, HttpContext, OpportunityService, Task<IResult>>)SetDocumentsAsync)
            .RequirePermission("Crm.Opportunities.Update")
            .EolentOperation(Module, "crmOpportunitiesSetDocuments", Tenancy.TenantScoped, "Opportunity", "Replace the related documents of other modules (module, entity type, entity id and a title; at most 20).")
            .Accepts<SetDocumentsBody>("application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<OpportunityResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/crm/opportunities/{opportunityId}/history", (Func<string, HttpContext, OpportunityService, Task<IResult>>)HistoryAsync)
            .RequirePermission("Crm.Opportunities.Read")
            .EolentOperation(Module, "crmOpportunitiesHistory", Tenancy.TenantScoped, "Opportunity", "The stage changes of an opportunity, oldest first, each with the value at that time.")
            .Produces<StageHistoryResponse>(StatusCodes.Status200OK);
    }

    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();

    private static EolentValidationException Malformed() => new([new ValidationItem("Eolent.Validation.Malformed")]);

    private static async Task<T> BodyAsync<T>(HttpContext context)
        where T : class
    {
        try
        {
            return await context.Request.ReadFromJsonAsync<T>(context.RequestAborted).ConfigureAwait(false) ?? throw Malformed();
        }
        catch (JsonException)
        {
            throw Malformed();
        }
    }

    private static StageResponse Show(PipelineStage s) => new(s.Id, s.Name, s.Kind, s.Probability, s.SortOrder, s.Version);

    private static PipelineResponse Show(PipelineView v) => new(v.Pipeline.Id, v.Pipeline.Name, v.Pipeline.Active, v.Pipeline.Version, [.. v.Stages.Select(Show)]);

    private static OpportunityResponse Show(Opportunity o, IReadOnlyList<OpportunityContact>? contacts = null, IReadOnlyList<OpportunityDocument>? documents = null)
        => new(o.Id, o.Name, o.CompanyId, o.PersonId, o.PipelineId, o.StageId, o.Value, o.Currency, o.ExpectedClose, o.Probability, o.OwnerId, o.Source, o.LostReason, o.ClosedAt,
            contacts?.Select(static c => new ContactResponse(c.PersonId, c.Role)).ToList(), documents?.Select(static d => new DocumentResponse(d.Module, d.EntityType, d.EntityId, d.Title)).ToList(), o.Version, o.CreatedAt, o.UpdatedAt);

    // The next step and the flag are shown in the list (PRD A4). Open means ClosedAt is null, as in the filter. A task always has a due date and a meeting a start,
    // so every open step has a date; should a step ever lack one, it counts as a step (not flagged, nextStepAt null) in the item and in the filter alike.
    private static OpportunityResponse WithStep(OpportunityResponse shown, Opportunity o, IReadOnlyDictionary<string, DateTimeOffset> steps)
    {
        if (o.ClosedAt is not null)
        {
            // A closed opportunity has no next step to show and is never flagged.
            return shown with { NextStepAt = null, Flagged = false };
        }

        var next = steps.TryGetValue(RecordKinds.Key(RecordKinds.Opportunity, o.Id, null, null, null), out var at) && at != DateTimeOffset.MaxValue ? at : (DateTimeOffset?)null;
        var hasStep = steps.ContainsKey(RecordKinds.Key(RecordKinds.Opportunity, o.Id, null, null, null));
        return shown with { NextStepAt = next, Flagged = !hasStep && o.ClosedAt is null };
    }

    private static OpportunityResponse Show(OpportunityView v) => Show(v.Opportunity, v.Contacts, v.Documents);

    private static async Task<IResult> ListPipelinesAsync(HttpContext context, PipelineService service)
    {
        var all = string.Equals(context.Request.Query["includeInactive"], "true", StringComparison.OrdinalIgnoreCase);
        return Results.Json(new PipelineListResponse([.. (await service.ListAsync(all, context.RequestAborted).ConfigureAwait(false)).Select(Show)]));
    }

    private static async Task<IResult> CreatePipelineAsync(HttpContext context, PipelineService service)
    {
        var view = await service.CreateAsync(await BodyAsync<NewPipeline>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(view.Pipeline);
        return Results.Created($"/api/v1/crm/pipelines/{view.Pipeline.Id}", Show(view));
    }

    private static async Task<IResult> UpdatePipelineAsync(string pipelineId, HttpContext context, PipelineService service)
    {
        var view = await service.GetRequiredAsync(ParseId(pipelineId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(view.Pipeline);
        var body = await BodyAsync<UpdatePipelineBody>(context).ConfigureAwait(false);
        await service.UpdateAsync(view.Pipeline, body.Name, body.Active, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(view.Pipeline);
        return Results.Ok(Show(view));
    }

    private static async Task<IResult> AddStageAsync(string pipelineId, HttpContext context, PipelineService service)
    {
        var stage = await service.AddStageAsync(ParseId(pipelineId), await BodyAsync<NewStage>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(stage);
        return Results.Created($"/api/v1/crm/pipeline-stages/{stage.Id}", Show(stage));
    }

    private static async Task<IResult> UpdateStageAsync(string stageId, HttpContext context, PipelineService service)
    {
        var stage = await service.GetStageRequiredAsync(ParseId(stageId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(stage);
        var body = await BodyAsync<UpdateStageBody>(context).ConfigureAwait(false);
        await service.UpdateStageAsync(stage, body.Name, body.Probability, body.Kind, body.SortOrder, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(stage);
        return Results.Ok(Show(stage));
    }

    private static async Task<IResult> CreateAsync(HttpContext context, OpportunityService service)
    {
        var view = await service.CreateAsync(await BodyAsync<NewOpportunity>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(view.Opportunity);
        return Results.Created($"/api/v1/crm/opportunities/{view.Opportunity.Id}", Show(view));
    }

    private static async Task<IResult> GetAsync(string opportunityId, HttpContext context, OpportunityService service)
    {
        var opportunity = await service.GetRequiredAsync(ParseId(opportunityId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(opportunity);
        return Results.Ok(Show(await service.ViewAsync(opportunity, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> UpdateAsync(string opportunityId, HttpContext context, OpportunityService service, OptionService options)
    {
        await options.EnsureInstalledAsync(OptionKinds.LeadSource, context.RequestAborted).ConfigureAwait(false);
        var opportunity = await service.GetRequiredAsync(ParseId(opportunityId), context.RequestAborted).ConfigureAwait(false);

        // The precondition comes before the body is looked at: a stale or missing If-Match is 412 or 428 whatever the body says.
        context.Request.CheckIfMatch(opportunity);
        var raw = await ReadBodyAsync(context).ConfigureAwait(false);
        JsonElement body;
        try
        {
            body = raw.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(raw);
        }
        catch (JsonException)
        {
            throw Malformed();
        }

        await service.UpdateAsync(opportunity, MergePatch.Read(body, OpportunityService.PatchNames, OpportunityService.PatchNumbers), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(opportunity);
        return Results.Ok(Show(await service.ViewAsync(opportunity, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<byte[]> ReadBodyAsync(HttpContext context)
    {
        using var buffer = new System.IO.MemoryStream();
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private static async Task<IResult> SetStageAsync(string opportunityId, HttpContext context, OpportunityService service, OptionService options)
    {
        await options.EnsureInstalledAsync(OptionKinds.LostReason, context.RequestAborted).ConfigureAwait(false);
        var opportunity = await service.GetRequiredAsync(ParseId(opportunityId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(opportunity);
        var body = await BodyAsync<SetStageBody>(context).ConfigureAwait(false);
        await service.SetStageAsync(opportunity, body.StageId ?? throw new EolentValidationException([ValidationItem.Required("stageId")]), body.LostReason, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(opportunity);
        return Results.Ok(Show(await service.ViewAsync(opportunity, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> SetContactsAsync(string opportunityId, HttpContext context, OpportunityService service)
    {
        var opportunity = await service.GetRequiredAsync(ParseId(opportunityId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(opportunity);
        await service.ReplaceContactsAsync(opportunity, (await BodyAsync<SetContactsBody>(context).ConfigureAwait(false)).Contacts, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(opportunity);
        return Results.Ok(Show(await service.ViewAsync(opportunity, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> SetDocumentsAsync(string opportunityId, HttpContext context, OpportunityService service)
    {
        var opportunity = await service.GetRequiredAsync(ParseId(opportunityId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(opportunity);
        await service.ReplaceDocumentsAsync(opportunity, (await BodyAsync<SetDocumentsBody>(context).ConfigureAwait(false)).Documents, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(opportunity);
        return Results.Ok(Show(await service.ViewAsync(opportunity, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> HistoryAsync(string opportunityId, HttpContext context, OpportunityService service)
    {
        var opportunity = await service.GetRequiredAsync(ParseId(opportunityId), context.RequestAborted).ConfigureAwait(false);
        var items = await service.HistoryAsync(opportunity.Id, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new StageHistoryResponse([.. items.Select(static c => new StageChangeResponse(c.FromStageId, c.ToStageId, c.LostReason, c.Value, c.Currency, c.ChangedAt, c.ChangedBy))]));
    }

    private static async Task<IResult> ListAsync(HttpContext context, OpportunityService service, ListCursorCodec codec, IActivityStore activities, TimeProvider time, Eolent.Kernel.Authorization.ICallerAccessor callers, Eolent.Kernel.Authorization.IPermissionChecker permissions)
    {
        var request = ListQueryParser.Parse(context.Request, Spec);
        if (request.Sort.Count > 1 || request.Sort[0].Property != "createdAt")
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        string? One(string name) => request.Equal.TryGetValue(name, out var values) ? Convert.ToString(values[0], CultureInfo.InvariantCulture) : null;
        Guid? Id(string name) => One(name) is { } text ? (Guid.TryParse(text, out var id) ? id : throw new EolentValidationException([ValidationItem.InvalidParameter("filter[" + name + "]")])) : null;
        var state = One("state");
        if (state is not null && !StageKinds.All.Contains(state))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("filter[state]")]);
        }

        var flagged = One("flagged") is { } f ? (bool.TryParse(f, out var yes) ? yes : throw new EolentValidationException([ValidationItem.InvalidParameter("filter[flagged]")])) : false;

        // The next step comes from tasks and meetings, so it is shown, and the flag filter allowed, only to a caller who may read activities (PRD A4, A5).
        var mayReadActivities = (await TimelineAccess.ForAsync(callers, permissions, context.RequestAborted).ConfigureAwait(false)).Activities;
        if (flagged && !mayReadActivities)
        {
            throw EolentException.Forbidden();
        }

        var now = time.GetUtcNow();
        var filter = new OpportunityFilter(Id("pipeline"), Id("stage"), state, Id("owner"), Id("company"), Id("person"), request.Search, flagged, now);
        OpportunityPosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(Cursor, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
                || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new OpportunityPosition(created, id);
        }

        int? total = request.IncludeTotal ? await service.CountAsync(filter, context.RequestAborted).ConfigureAwait(false) : null;
        var page = await service.ListAsync(filter, request.Limit, after, context.RequestAborted, request.Sort[0].Descending).ConfigureAwait(false);
        string? next = page.HasMore ? codec.Encode(Cursor, request, [MergePatch.Stamp(page.Items[^1].CreatedAt), page.Items[^1].Id.ToString()]) : null;
        if (!mayReadActivities)
        {
            return Results.Json(new OpportunityListResponse([.. page.Items.Select(static o => Show(o))], next, total));
        }

        var steps = await activities.GetNextStepsAsync([.. page.Items.Select(static o => RecordKinds.Key(RecordKinds.Opportunity, o.Id, null, null, null))], now, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new OpportunityListResponse([.. page.Items.Select(o => WithStep(Show(o), o, steps))], next, total));
    }
}
