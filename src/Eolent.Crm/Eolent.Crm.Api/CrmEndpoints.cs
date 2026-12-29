using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Eolent.Crm.Application;
using Eolent.Crm.Contracts;
using Eolent.Crm.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Eolent.Crm.Api;

/// <summary>A lead as the API shows it.</summary>
public sealed record LeadResponse(
    Guid Id,
    string? Name,
    string? Email,
    string? Phone,
    string? CompanyName,
    string? Country,
    string? Language,
    string Source,
    string? Note,
    Guid? OwnerId,
    string Status,
    string? DisqualifyReason,
    string Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    Guid? ConvertedPersonId = null,
    Guid? ConvertedCompanyId = null,
    Guid? ConvertedOpportunityId = null,
    DateTimeOffset? ConvertedAt = null,
    int Score = 0,
    Guid? MergedIntoId = null);

/// <summary>Body of <c>crmLeadsMerge</c>: the lead that is merged into the one in the path.</summary>
public sealed record MergeLeadBody(Guid? OtherLeadId);

/// <summary>Body of <c>crmLeadsImportCheck</c> and <c>crmLeadsImport</c>.</summary>
public sealed record ImportBody(IReadOnlyList<ImportRow>? Rows, bool Confirm = false);

/// <summary>What each row of an import does.</summary>
public sealed record ImportResponse(IReadOnlyList<ImportRowResult> Rows, int Create, int Duplicate, int Invalid);

/// <summary>The envelope of a list of leads (spec/api-conventions.md section 5).</summary>
public sealed record LeadListResponse(IReadOnlyList<LeadResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>Body of <c>crmLeadsSetStatus</c>.</summary>
public sealed record SetStatusBody(string? Status, string? Reason);

/// <summary>One change of a lead's status.</summary>
public sealed record StatusChangeResponse(string? From, string To, string? Reason, DateTimeOffset At, Guid? By);

/// <summary>The status history of a lead.</summary>
public sealed record StatusHistoryResponse(IReadOnlyList<StatusChangeResponse> Items);

/// <summary>A value of an option list.</summary>
public sealed record OptionResponse(Guid Id, string Kind, string Code, IReadOnlyDictionary<string, string> Names, int Position, bool Active, string Version);

/// <summary>The values of an option list.</summary>
public sealed record OptionListResponse(IReadOnlyList<OptionResponse> Items);

/// <summary>Body of <c>crmOptionsUpdate</c>: every property is optional.</summary>
public sealed record UpdateOptionBody(IReadOnlyDictionary<string, string>? Names, int? Position, bool? Active);

/// <summary>The operations of the module, each declared once with <c>EolentOperation</c> (run the tests with <c>EOLENT_UPDATE_MANIFESTS=1</c> to rewrite the manifest <c>operations</c>).</summary>
public static class CrmEndpoints
{
    /// <summary>The module's manifest name.</summary>
    public const string Module = "crm";

    private const string LeadCursor = "crm-leads";

    private static readonly ListQuerySpec LeadSpec = new()
    {
        Filterable = [new ListFilterSpec("status"), new ListFilterSpec("owner"), new ListFilterSpec("source")],
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
        Searchable = true,
    };

    /// <summary>Maps the operations of the module.</summary>
    public static IEndpointRouteBuilder MapEolentCrm(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/api/v1/crm/leads", (Func<HttpContext, LeadService, ListCursorCodec, Task<IResult>>)ListLeadsAsync)
            .RequirePermission("Crm.Leads.Read")
            .EolentOperation(Module, "crmLeadsList", Tenancy.TenantScoped, "Lead", "The leads, newest first, or oldest first with sort=createdAt. Without filter[status] a converted or merged lead is left out; filter[status] names one status (converted and merged included) and lists exactly the leads in it. filter[owner] is a user id, or none for the unassigned ones; filter[source]; q searches name, e-mail and company name.")
            .EolentList(LeadSpec)
            .Produces<LeadListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/leads", (Func<HttpContext, LeadService, Task<IResult>>)CreateLeadAsync)
            .RequirePermission("Crm.Leads.Create")
            .EolentOperation(Module, "crmLeadsCreate", Tenancy.TenantScoped, "Lead", "Create a lead: a name or an e-mail is required; with no source the lead gets other, or the first active source when the tenant turned other off. An address that an open lead already has is refused with 409 and the id of that lead.")
            .Idempotent()
            .Accepts<NewLead>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<LeadResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/crm/leads/{leadId}", (Func<string, HttpContext, LeadService, Task<IResult>>)GetLeadAsync)
            .RequirePermission("Crm.Leads.Read")
            .EolentOperation(Module, "crmLeadsGet", Tenancy.TenantScoped, "Lead", "One lead.")
            .EmitsETag()
            .Produces<LeadResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/crm/leads/{leadId}", (Func<string, HttpContext, LeadService, OptionService, Task<IResult>>)UpdateLeadAsync)
            .RequirePermission("Crm.Leads.Update")
            .EolentOperation(Module, "crmLeadsUpdate", Tenancy.TenantScoped, "Lead", "Change a lead (JSON Merge Patch); a converted or merged lead is final and is refused with 409.")
            .Accepts<NewLead>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<LeadResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/leads/{leadId}/actions/set-status", (Func<string, HttpContext, LeadService, OptionService, Task<IResult>>)SetStatusAsync)
            .RequirePermission("Crm.Leads.Update")
            .EolentOperation(Module, "crmLeadsSetStatus", Tenancy.TenantScoped, "Lead", "Move a lead between new, working, nurture, qualified and disqualified; disqualified needs a reason from the tenant's list and goes back to working only.")
            .Accepts<SetStatusBody>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<LeadResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/leads/{leadId}/actions/merge", (Func<string, HttpContext, LeadService, LeadMergeService, Task<IResult>>)MergeAsync)
            .RequirePermission("Crm.Leads.Merge")
            .EolentOperation(Module, "crmLeadsMerge", Tenancy.TenantScoped, "Lead", "Merge another lead (otherLeadId) into this one, which survives and keeps its own facts. Neither may be converted or merged (409 Crm.Leads.Final) or erased (422 Crm.Leads.Erased). The survivor gains the other's activities, signals, score entries and tags; a score entry for a rule and trigger the survivor already has, and a tag it already has, is dropped. The other lead becomes merged and points at the survivor (mergedIntoId). Audited, publishes crm.lead.merged, and cannot be undone. The merged lead keeps its own facts until it is erased with the erase operation, which works on a merged lead. Needs Crm.Leads.Merge.")
            .Idempotent()
            .Accepts<MergeLeadBody>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<LeadResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/leads/actions/import-check", (Func<HttpContext, LeadImportService, Task<IResult>>)ImportCheckAsync)
            .RequirePermission("Crm.Leads.Import")
            .EolentOperation(Module, "crmLeadsImportCheck", Tenancy.TenantScoped, "Lead", "Check up to 1,000 rows of an import; nothing is written.")
            .Accepts<ImportBody>("application/json")
            .Produces<ImportResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/leads/actions/import", (Func<HttpContext, LeadImportService, Task<IResult>>)ImportAsync)
            .RequirePermission("Crm.Leads.Import")
            .EolentOperation(Module, "crmLeadsImport", Tenancy.TenantScoped, "Lead", "Import up to 1,000 rows after the check, with confirm true. Each row that is fine becomes a lead with the source import; duplicates and invalid rows are skipped. Without confirm true the answer is 400.")
            .Idempotent()
            .Accepts<ImportBody>("application/json")
            .Produces<ImportResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/leads/{leadId}/actions/convert", (Func<string, HttpContext, LeadService, LeadConversionService, Task<IResult>>)ConvertAsync)
            .RequirePermission("Crm.Leads.Convert")
            .EolentOperation(Module, "crmLeadsConvert", Tenancy.TenantScoped, "Lead", "Convert a lead: the person (an existing one by id or a new one made from the lead), optionally a company (existing or new; none for a private individual) with the membership of the person in it, and optionally an opportunity. The lead's activities move to the person and the lead becomes converted. Parties' own rules apply; a refusal names the existing record and the steps that finished before it stay, so repeating the call finishes the rest without creating anything twice. A converted or merged lead answers 409 Crm.Leads.Final. Needs Crm.Leads.Convert.")
            .Idempotent()
            .Accepts<ConvertLead>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<LeadResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/crm/leads/{leadId}/history", (Func<string, HttpContext, LeadService, Task<IResult>>)HistoryAsync)
            .RequirePermission("Crm.Leads.Read")
            .EolentOperation(Module, "crmLeadsHistory", Tenancy.TenantScoped, "Lead", "The status changes of a lead, oldest first.")
            .Produces<StatusHistoryResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/crm/options/{kind}", (Func<string, HttpContext, OptionService, Task<IResult>>)ListOptionsAsync)
            .RequireAuthenticatedCaller()
            .EolentOperation(Module, "crmOptionsList", Tenancy.TenantScoped, "Option", "The values of one list (lifecycle-stage, lead-source, disqualify-reason, lost-reason, signal-kind): the active ones, or every one with includeInactive=true.")
            .WithQueryParameter("includeInactive", "boolean", "Also the turned-off values.")
            .Produces<OptionListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/options/{kind}", (Func<string, HttpContext, OptionService, Task<IResult>>)CreateOptionAsync)
            .RequirePermission("Crm.Options.Manage")
            .EolentOperation(Module, "crmOptionsCreate", Tenancy.TenantScoped, "Option", "Add a value to a list; the code is unique within the list.")
            .Idempotent()
            .Accepts<CreateOption>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<OptionResponse>(StatusCodes.Status201Created);
        endpoints.MapPatch("/api/v1/crm/option-values/{optionId}", (Func<string, HttpContext, OptionService, Task<IResult>>)UpdateOptionAsync)
            .RequirePermission("Crm.Options.Manage")
            .EolentOperation(Module, "crmOptionsUpdate", Tenancy.TenantScoped, "Option", "Change the names, the position or the active flag of a value; a value in use is deactivated, never removed.")
            .Accepts<UpdateOptionBody>("application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<OptionResponse>(StatusCodes.Status200OK);
        OpportunityEndpoints.Map(endpoints);
        ActivityEndpoints.Map(endpoints);
        SignalEndpoints.Map(endpoints);
        ProfileEndpoints.Map(endpoints);
        endpoints.MapReports();
        RuleEndpoints.Map(endpoints);
        ConsentEndpoints.Map(endpoints);
        ErasureEndpoints.Map(endpoints);
        EmailEndpoints.Map(endpoints);
        MailboxEndpoints.Map(endpoints);
        return endpoints;
    }

    private static LeadResponse Show(Lead l) => new(l.Id, l.Name, l.Email, l.Phone, l.Company, l.Country, l.Language, l.Source, l.Note, l.OwnerId, l.Status, l.DisqualifyReason, l.Version, l.CreatedAt, l.UpdatedAt, l.ConvertedPersonId, l.ConvertedCompanyId, l.ConvertedOpportunityId, l.ConvertedAt, l.Score, l.MergedIntoId);

    private static OptionResponse Show(OptionValue o) => new(o.Id, o.Kind, o.Code, OptionService.NamesOf(o), o.Position, o.Active, o.Version);

    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();

    private static async Task<byte[]> ReadBodyAsync(HttpContext context)
    {
        using var buffer = new MemoryStream();
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private static async Task<IResult> CreateLeadAsync(HttpContext context, LeadService service)
    {
        var request = await context.Request.ReadFromJsonAsync<NewLead>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var lead = await service.CreateAsync(request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(lead);
        return Results.Created($"/api/v1/crm/leads/{lead.Id}", Show(lead));
    }

    private static async Task<IResult> GetLeadAsync(string leadId, HttpContext context, LeadService service)
    {
        var lead = await service.GetRequiredAsync(ParseId(leadId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(lead);
        return Results.Ok(Show(lead));
    }

    private static async Task<IResult> UpdateLeadAsync(string leadId, HttpContext context, LeadService service, OptionService options)
    {
        // A first use of the source list installs its defaults; that happens before the lead is loaded (a repeat after a race clears the change tracker).
        await options.EnsureInstalledAsync(OptionKinds.LeadSource, context.RequestAborted).ConfigureAwait(false);
        var lead = await service.GetRequiredAsync(ParseId(leadId), context.RequestAborted).ConfigureAwait(false);

        // The precondition comes before the body is looked at: a stale or missing If-Match is 412 or 428 whatever the body says.
        context.Request.CheckIfMatch(lead);
        var raw = await ReadBodyAsync(context).ConfigureAwait(false);
        JsonElement body;
        try
        {
            body = raw.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(raw);
        }
        catch (JsonException)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }

        await service.UpdateAsync(lead, MergePatch.Read(body, LeadService.PatchNames), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(lead);
        return Results.Ok(Show(lead));
    }

    private static async Task<IResult> SetStatusAsync(string leadId, HttpContext context, LeadService service, OptionService options)
    {
        await options.EnsureInstalledAsync(OptionKinds.DisqualifyReason, context.RequestAborted).ConfigureAwait(false);
        var lead = await service.GetRequiredAsync(ParseId(leadId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(lead);
        var body = await context.Request.ReadFromJsonAsync<SetStatusBody>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        await service.SetStatusAsync(lead, body.Status, body.Reason, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(lead);
        return Results.Ok(Show(lead));
    }

    private static async Task<IResult> MergeAsync(string leadId, HttpContext context, LeadService service, LeadMergeService merge)
    {
        var survivor = await service.GetRequiredAsync(ParseId(leadId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(survivor);
        var body = await context.Request.ReadFromJsonAsync<MergeLeadBody>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var other = body.OtherLeadId ?? throw new EolentValidationException([ValidationItem.Required("otherLeadId")]);
        var merged = await merge.MergeAsync(survivor.Id, other, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(merged);
        return Results.Ok(Show(merged));
    }

    private static async Task<ImportBody> ReadImportAsync(HttpContext context)
        => await context.Request.ReadFromJsonAsync<ImportBody>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);

    private static IResult Show(IReadOnlyList<ImportRowResult> rows)
        => Results.Ok(new ImportResponse(rows, rows.Count(static r => r.Outcome == ImportOutcomes.Create), rows.Count(static r => r.Outcome == ImportOutcomes.Duplicate), rows.Count(static r => r.Outcome == ImportOutcomes.Invalid)));

    private static async Task<IResult> ImportCheckAsync(HttpContext context, LeadImportService import)
        => Show(await import.CheckAsync((await ReadImportAsync(context).ConfigureAwait(false)).Rows, context.RequestAborted).ConfigureAwait(false));

    private static async Task<IResult> ImportAsync(HttpContext context, LeadImportService import)
    {
        var body = await ReadImportAsync(context).ConfigureAwait(false);
        if (!body.Confirm)
        {
            throw new EolentValidationException([ValidationItem.Required("confirm")]);
        }

        return Show(await import.ImportAsync(body.Rows, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> ConvertAsync(string leadId, HttpContext context, LeadService service, LeadConversionService conversion)
    {
        var lead = await service.GetRequiredAsync(ParseId(leadId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(lead);
        var body = await context.Request.ReadFromJsonAsync<ConvertLead>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        await conversion.ConvertAsync(lead, body, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(lead);
        return Results.Ok(Show(lead));
    }

    private static async Task<IResult> HistoryAsync(string leadId, HttpContext context, LeadService service)
    {
        var lead = await service.GetRequiredAsync(ParseId(leadId), context.RequestAborted).ConfigureAwait(false);
        var items = await service.HistoryAsync(lead.Id, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new StatusHistoryResponse([.. items.Select(static c => new StatusChangeResponse(c.FromStatus, c.ToStatus, c.Reason, c.At, c.By))]));
    }

    private static async Task<IResult> ListLeadsAsync(HttpContext context, LeadService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, LeadSpec);
        if (request.Sort.Count > 1 || request.Sort[0].Property != "createdAt")
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        string? One(string name) => request.Equal.TryGetValue(name, out var values) ? Convert.ToString(values[0], CultureInfo.InvariantCulture) : null;
        var status = One("status");
        if (status is not null && !LeadStatuses.Settable.Contains(status) && !LeadStatuses.IsFinal(status))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("filter[status]")]);
        }

        var owner = One("owner");
        Guid? ownerId = null;
        if (owner is not null && owner != "none")
        {
            ownerId = Guid.TryParse(owner, out var parsed) ? parsed : throw new EolentValidationException([ValidationItem.InvalidParameter("filter[owner]")]);
        }

        var filter = new LeadFilter(status, ownerId, owner == "none", One("source"), request.Search);
        LeadPosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(LeadCursor, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
                || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new LeadPosition(created, id);
        }

        int? total = request.IncludeTotal ? await service.CountAsync(filter, context.RequestAborted).ConfigureAwait(false) : null;
        var page = await service.ListAsync(filter, request.Limit, after, context.RequestAborted, request.Sort[0].Descending).ConfigureAwait(false);
        string? next = page.HasMore ? codec.Encode(LeadCursor, request, [MergePatch.Stamp(page.Items[^1].CreatedAt), page.Items[^1].Id.ToString()]) : null;
        return Results.Json(new LeadListResponse([.. page.Items.Select(Show)], next, total));
    }

    private static async Task<IResult> ListOptionsAsync(string kind, HttpContext context, OptionService service)
    {
        var all = string.Equals(context.Request.Query["includeInactive"], "true", StringComparison.OrdinalIgnoreCase);
        var values = await service.ListAsync(kind, all, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new OptionListResponse([.. values.Select(Show)]));
    }

    private static async Task<IResult> CreateOptionAsync(string kind, HttpContext context, OptionService service)
    {
        var request = await context.Request.ReadFromJsonAsync<CreateOption>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var value = await service.CreateAsync(kind, request, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(value);
        return Results.Created($"/api/v1/crm/option-values/{value.Id}", Show(value));
    }

    private static async Task<IResult> UpdateOptionAsync(string optionId, HttpContext context, OptionService service)
    {
        var value = await service.GetRequiredAsync(ParseId(optionId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(value);
        var body = await context.Request.ReadFromJsonAsync<UpdateOptionBody>(context.RequestAborted).ConfigureAwait(false)
            ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        await service.UpdateAsync(value, body.Names, body.Position, body.Active, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(value);
        return Results.Ok(Show(value));
    }
}

/// <summary>Maps the endpoint that receives the tenant's inbound mail (PRD E3, ADR 0035).</summary>
public static class CrmInboundMailEndpoints
{
    /// <summary>
    /// Maps <c>POST /hooks/crm/mail/{registration}</c>: the mail provider's inbound parse calls it, the message goes through <paramref name="adapter"/> to the neutral message and to the module's handler.
    /// The tenant comes from the registration segment, which the application resolves with an <c>IIncomingWebhookRegistrations</c>; the call is verified with the secret setting <c>Crm.Mail.InboundSecret</c>
    /// (HTTP Basic with <paramref name="basicUser"/> when the provider cannot sign, over TLS). An application that does not log inbound mail does not call this.
    /// </summary>
    public static Microsoft.AspNetCore.Builder.IEndpointConventionBuilder MapEolentCrmInboundMail(this Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints, Eolent.Kernel.AspNetCore.IInboundMailAdapter adapter, string? basicUser = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return Eolent.Kernel.AspNetCore.EolentInboundMail.MapEolentInboundMail(endpoints, "/hooks/crm/mail/{registration}", "crm-inbound-mail", adapter, o =>
        {
            o.TenantRouteParameter = "registration";
            o.SecretSetting = Eolent.Crm.Application.CrmMailSettings.InboundSecret;
            o.ProcessingErrorCode = "Crm.Mail.Processing";
            o.BasicUser = basicUser;
        });
    }

    /// <summary>
    /// Maps <c>POST /hooks/crm/capture/{registration}</c> (PRD L3): a website, form tool or the customer's own product creates a lead. The helper signs, caps and de-duplicates the call (ADR 0021): the tenant comes from the
    /// registration segment, the call is verified with the secret setting <c>Crm.Capture.Secret</c> (HTTP Basic with <paramref name="basicUser"/> when the sender cannot sign, over TLS) and a repeat of the same
    /// <c>webhook-id</c> has no second effect. The body has the fields of a lead, a <c>source</c> and optionally <c>consent</c> with a <c>purpose</c>. A capture with the address of an open lead adds a note to it (the note needs an owner: a lead without one, for example before an assign rule gave it one, gets none).
    /// </summary>
    public static Microsoft.AspNetCore.Builder.IEndpointConventionBuilder MapEolentCrmLeadCapture(this Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints, string? basicUser = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return Eolent.Kernel.AspNetCore.EolentIncomingWebhooks.MapEolentIncomingWebhook(endpoints, "/hooks/crm/capture/{registration}", "crm-capture", o =>
        {
            o.TenantRouteParameter = "registration";
            o.SecretSetting = Eolent.Crm.Application.CrmCaptureSettings.Secret;
            o.ProcessingErrorCode = "Crm.Capture.Processing";
            o.BasicUser = basicUser;
        }, async (hook, services, token) =>
        {
            System.Text.Json.JsonElement body;
            try
            {
                using var json = hook.ReadJson();
                body = json.RootElement.Clone();
            }
            catch (System.Text.Json.JsonException)
            {
                throw new Eolent.Kernel.Errors.EolentValidationException([Eolent.Kernel.Errors.ValidationItem.Invalid("/")]);
            }

            var result = await Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Eolent.Crm.Application.CaptureService>(services).CaptureAsync(body, token).ConfigureAwait(false);
            return Microsoft.AspNetCore.Http.Results.Json(new { id = result.LeadId, created = result.Created });
        });
    }
}
