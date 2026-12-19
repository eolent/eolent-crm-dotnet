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

/// <summary>A rule as the API shows it.</summary>
public sealed record RuleResponse(Guid Id, string Kind, string Name, int SortOrder, bool Enabled, JsonElement Condition, JsonElement Action, string? DisabledReason, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>The rules in order.</summary>
public sealed record RuleListResponse(IReadOnlyList<RuleResponse> Items);

/// <summary>One entry of a score.</summary>
public sealed record ScoreEntryResponse(Guid RuleId, int Points, string TriggerKey, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt, bool Live);

/// <summary>A lead's score with the entries that make it up.</summary>
public sealed record LeadScoreResponse(int Score, IReadOnlyList<ScoreEntryResponse> Entries);

/// <summary>The rule and score operations (PRD RL1 to RL5, P5).</summary>
internal static class RuleEndpoints
{
    private const string Module = CrmEndpoints.Module;

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/crm/rules", (Func<HttpContext, RuleService, Task<IResult>>)ListAsync)
            .RequirePermission("Crm.Rules.Manage")
            .EolentOperation(Module, "crmRulesList", Tenancy.TenantScoped, "Rule", "The tenant's rules in the order they are evaluated.")
            .Produces<RuleListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/rules", (Func<HttpContext, RuleService, Task<IResult>>)CreateAsync)
            .RequirePermission("Crm.Rules.Manage")
            .EolentOperation(Module, "crmRulesCreate", Tenancy.TenantScoped, "Rule", "Create a rule: kind score, assign or stage (nurture follows with consent), a name, an order, a condition {trigger: leadCreated|statusChanged|signal, signalKind?, toStatus?, field? with one of equals, in, hasValue} and an action by kind: score {points, decayDays?}, assign {mode: fixed|roundRobin|byField, userId|role|field+map}, stage {toStatus, allowBackward?}. A rule fires at most once per target and trigger; the actions of rules trigger further rules to a depth of three.")
            .Idempotent()
            .Accepts<NewRule>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<RuleResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/crm/rules/{ruleId}", (Func<string, HttpContext, RuleService, Task<IResult>>)GetAsync)
            .RequirePermission("Crm.Rules.Manage")
            .EolentOperation(Module, "crmRulesGet", Tenancy.TenantScoped, "Rule", "One rule; disabledReason says why the module switched a rule off when it could not be evaluated.")
            .EmitsETag()
            .Produces<RuleResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/crm/rules/{ruleId}", (Func<string, HttpContext, RuleService, Task<IResult>>)UpdateAsync)
            .RequirePermission("Crm.Rules.Manage")
            .EolentOperation(Module, "crmRulesUpdate", Tenancy.TenantScoped, "Rule", "Change a rule or switch it on or off (every property is optional; the kind never changes). Switching on clears disabledReason.")
            .Accepts<UpdateRule>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<RuleResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/crm/leads/{leadId}/score", (Func<string, HttpContext, ScoreService, Task<IResult>>)ScoreAsync)
            .RequirePermission("Crm.Leads.Read")
            .EolentOperation(Module, "crmLeadsScore", Tenancy.TenantScoped, "Lead", "The score of a lead and the entries that make it up: the rule and trigger of each, so the question why a lead has this score has an answer.")
            .Produces<LeadScoreResponse>(StatusCodes.Status200OK);
    }

    private static RuleResponse Show(Rule r)
        => new(r.Id, r.Kind, r.Name, r.SortOrder, r.Enabled, JsonDocument.Parse(r.Condition).RootElement.Clone(), JsonDocument.Parse(r.Action).RootElement.Clone(), r.DisabledReason, r.Version, r.CreatedAt, r.UpdatedAt);

    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();

    private static async Task<T> BodyAsync<T>(HttpContext context)
        where T : class
    {
        try
        {
            return await context.Request.ReadFromJsonAsync<T>(context.RequestAborted).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }
        catch (JsonException)
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        }
    }

    private static async Task<IResult> ListAsync(HttpContext context, RuleService service)
        => Results.Json(new RuleListResponse([.. (await service.ListAsync(context.RequestAborted).ConfigureAwait(false)).Select(static r => Show(r))]));

    private static async Task<IResult> CreateAsync(HttpContext context, RuleService service)
    {
        var rule = await service.CreateAsync(await BodyAsync<NewRule>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(rule);
        return Results.Created($"/api/v1/crm/rules/{rule.Id}", Show(rule));
    }

    private static async Task<IResult> GetAsync(string ruleId, HttpContext context, RuleService service)
    {
        var rule = await service.GetRequiredAsync(ParseId(ruleId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(rule);
        return Results.Ok(Show(rule));
    }

    private static async Task<IResult> UpdateAsync(string ruleId, HttpContext context, RuleService service)
    {
        var rule = await service.GetRequiredAsync(ParseId(ruleId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(rule);
        await service.UpdateAsync(rule, await BodyAsync<UpdateRule>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(rule);
        return Results.Ok(Show(rule));
    }

    private static async Task<IResult> ScoreAsync(string leadId, HttpContext context, ScoreService service)
    {
        var now = DateTimeOffset.UtcNow;
        var score = await service.GetAsync(ParseId(leadId), context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new LeadScoreResponse(score.Score, [.. score.Entries.Select(e => new ScoreEntryResponse(e.RuleId, e.Points, e.TriggerKey, e.CreatedAt, e.ExpiresAt, e.ExpiresAt is null || e.ExpiresAt > now))]));
    }
}
