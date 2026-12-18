using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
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

/// <summary>A template as the API shows it.</summary>
public sealed record TemplateResponse(Guid Id, string Name, string Language, string Subject, string Body, bool Active, string? Purpose, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>The templates of the tenant, and the merge fields a template may use.</summary>
public sealed record TemplateListResponse(IReadOnlyList<TemplateResponse> Items, IReadOnlyList<string> Fields);

/// <summary>Body of <c>crmEmailTemplatesUpdate</c>: every property is optional.</summary>
public sealed record UpdateTemplateBody(string? Name, string? Language, string? Subject, string? Body, string? Purpose, bool? Active);

/// <summary>The messages queued and logged by <c>crmEmailsSend</c>, one per recipient.</summary>
public sealed record SentEmailResponse(IReadOnlyList<SentEmail> Items);

/// <summary>An address of a message.</summary>
public sealed record ParticipantResponse(string Role, string Address, Guid? LeadId, Guid? PersonId);

/// <summary>A logged message.</summary>
public sealed record EmailMessageResponse(Guid Id, string Direction, DateTimeOffset SentAt, string? Subject, string? Body, Guid? ActivityId, IReadOnlyList<ParticipantResponse> Participants);

/// <summary>The e-mail operations: templates and sending from a record (PRD E1, E2, E7). This module adds no tracking pixel and rewrites no link.</summary>
internal static class EmailEndpoints
{
    private const string Module = CrmEndpoints.Module;

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/crm/email-templates", (Func<HttpContext, EmailService, Task<IResult>>)ListTemplatesAsync)
            .RequirePermission("Crm.Email.Send")
            .EolentOperation(Module, "crmEmailTemplatesList", Tenancy.TenantScoped, "EmailTemplate", "The e-mail templates by name and language (language filters one language, includeInactive=true adds the turned-off ones) and the fixed set of merge fields: lead.name, person.firstName, company.name, opportunity.name, owner.name.")
            .Produces<TemplateListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/email-templates", (Func<HttpContext, EmailService, Task<IResult>>)CreateTemplateAsync)
            .RequirePermission("Crm.Email.Templates.Manage")
            .EolentOperation(Module, "crmEmailTemplatesCreate", Tenancy.TenantScoped, "EmailTemplate", "Create a template with a name, a language, a subject and a body that may use the merge fields {{lead.name}}, {{person.firstName}}, {{company.name}}, {{opportunity.name}} and {{owner.name}}; any other field is refused. A name has one template per language.")
            .Idempotent()
            .Accepts<NewTemplate>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<TemplateResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/crm/email-templates/{templateId}", (Func<string, HttpContext, EmailService, Task<IResult>>)GetTemplateAsync)
            .RequirePermission("Crm.Email.Send")
            .EolentOperation(Module, "crmEmailTemplatesGet", Tenancy.TenantScoped, "EmailTemplate", "One template.")
            .EmitsETag()
            .Produces<TemplateResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/crm/email-templates/{templateId}", (Func<string, HttpContext, EmailService, Task<IResult>>)UpdateTemplateAsync)
            .RequirePermission("Crm.Email.Templates.Manage")
            .EolentOperation(Module, "crmEmailTemplatesUpdate", Tenancy.TenantScoped, "EmailTemplate", "Change a template (JSON Merge Patch) or turn it on or off with active.")
            .Accepts<UpdateTemplateBody>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<TemplateResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/emails", (Func<HttpContext, EmailService, Task<IResult>>)SendAsync)
            .RequirePermission("Crm.Email.Send")
            .EolentOperation(Module, "crmEmailsSend", Tenancy.TenantScoped, "EmailMessage", "Write to one to twenty people or leads, from a template (the one in the recipient's language, then the tenant's default) or from a subject and body; each recipient gets a message of their own, queued through the mail module inside the same change (a rolled-back change sends nothing) and logged as an email activity on their record and on the opportunity, if named. The From address is the tenant's and Reply-To is the sending user's. A merge field with no value for a recipient refuses the request; nothing is tracked or rewritten. Needs the mail module (409 without it).")
            .Idempotent()
            .Accepts<SendEmail>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .Produces<SentEmailResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/crm/emails/{messageId}", (Func<string, HttpContext, EmailService, Task<IResult>>)GetMessageAsync)
            .RequirePermission("Crm.Email.Read")
            .EolentOperation(Module, "crmEmailsGet", Tenancy.TenantScoped, "EmailMessage", "One logged message with its addresses, subject and body.")
            .Produces<EmailMessageResponse>(StatusCodes.Status200OK);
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

    private static TemplateResponse Show(EmailTemplate t) => new(t.Id, t.Name, t.Language, t.Subject, t.Body, t.Active, t.Purpose, t.Version, t.CreatedAt, t.UpdatedAt);

    private static async Task<IResult> ListTemplatesAsync(HttpContext context, EmailService service)
    {
        var all = string.Equals(context.Request.Query["includeInactive"], "true", StringComparison.OrdinalIgnoreCase);
        var language = context.Request.Query["language"].ToString();
        var items = await service.ListTemplatesAsync(new TemplateFilter(string.IsNullOrWhiteSpace(language) ? null : language.ToLowerInvariant(), !all), context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new TemplateListResponse([.. items.Select(Show)], EmailService.Fields));
    }

    private static async Task<IResult> CreateTemplateAsync(HttpContext context, EmailService service)
    {
        var template = await service.CreateTemplateAsync(await BodyAsync<NewTemplate>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(template);
        return Results.Created($"/api/v1/crm/email-templates/{template.Id}", Show(template));
    }

    private static async Task<IResult> GetTemplateAsync(string templateId, HttpContext context, EmailService service)
    {
        var template = await service.GetTemplateRequiredAsync(ParseId(templateId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(template);
        return Results.Ok(Show(template));
    }

    private static async Task<IResult> UpdateTemplateAsync(string templateId, HttpContext context, EmailService service)
    {
        var template = await service.GetTemplateRequiredAsync(ParseId(templateId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(template);
        using var buffer = new System.IO.MemoryStream();
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted).ConfigureAwait(false);
        JsonElement body;
        try
        {
            body = buffer.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(buffer.ToArray());
        }
        catch (JsonException)
        {
            throw Malformed();
        }

        bool? active = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("active", out var a) ? a.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => throw Malformed() } : null;
        await service.UpdateTemplateAsync(template, MergePatch.Read(body, EmailService.PatchNames), active, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(template);
        return Results.Ok(Show(template));
    }

    private static async Task<IResult> SendAsync(HttpContext context, EmailService service)
        => Results.Json(new SentEmailResponse(await service.SendAsync(await BodyAsync<SendEmail>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false)), statusCode: StatusCodes.Status201Created);

    private static async Task<IResult> GetMessageAsync(string messageId, HttpContext context, EmailService service)
    {
        var (message, participants) = await service.GetMessageAsync(ParseId(messageId), context.RequestAborted).ConfigureAwait(false);
        return Results.Ok(new EmailMessageResponse(message.Id, message.Direction, message.SentAt, message.Subject, message.Body, message.ActivityId, [.. participants.Select(static p => new ParticipantResponse(p.Role, p.Address, p.LeadId, p.PersonId))]));
    }
}
