using System;
using System.Collections.Generic;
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

/// <summary>A profile as the API shows it; a party with none shows the empty defaults (PRD P1).</summary>
public sealed record ProfileResponse(string PartyKind, Guid PartyId, Guid? OwnerId, string? LifecycleStage, IReadOnlyList<string> Tags, int Score, IReadOnlyList<ScoreEntryResponse> ScoreEntries, string? Version);

/// <summary>One change of a lifecycle stage (PRD P3).</summary>
public sealed record StageChangeItemResponse(Guid Id, string? FromStage, string ToStage, DateTimeOffset ChangedAt, Guid? ChangedBy, Guid? RuleId, Guid? SignalId);

/// <summary>The stage changes of a profile, oldest first.</summary>
public sealed record StageChangeListResponse(IReadOnlyList<StageChangeItemResponse> Items);

/// <summary>The body of set-owner: null clears the owner.</summary>
public sealed record SetProfileOwnerBody(Guid? OwnerId);

/// <summary>The body of set-stage.</summary>
public sealed record SetProfileStageBody(string? Stage);

/// <summary>The body that adds a tag.</summary>
public sealed record AddTagBody(string? Label);

/// <summary>The tags of one record.</summary>
public sealed record TagsResponse(IReadOnlyList<string> Tags);

/// <summary>A label of the tenant with its count.</summary>
public sealed record TagCountResponse(string Label, int Count);

/// <summary>The labels of the tenant.</summary>
public sealed record TagCountListResponse(IReadOnlyList<TagCountResponse> Items);

/// <summary>The profile and tag operations (PRD P1 to P5).</summary>
internal static class ProfileEndpoints
{
    private const string Module = CrmEndpoints.Module;

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/crm/profiles/{partyKind}/{partyId}", (Func<string, string, HttpContext, ProfileService, Task<IResult>>)GetAsync)
            .RequirePermission("Crm.Profiles.Read")
            .EolentOperation(Module, "crmProfilesGet", Tenancy.TenantScoped, "CrmProfile", "The CRM's profile of a Parties person or company (partyKind person or company): owner, lifecycle stage, tags and the score with the entries that make it up. A party with no profile shows the empty defaults (no version).")
            .EmitsETag()
            .Produces<ProfileResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/profiles/{partyKind}/{partyId}/actions/set-owner", (Func<string, string, HttpContext, ProfileService, Task<IResult>>)SetOwnerAsync)
            .RequirePermission("Crm.Profiles.Update")
            .EolentOperation(Module, "crmProfilesSetOwner", Tenancy.TenantScoped, "CrmProfile", "Set the owner (an active user; ownerId null clears it); creates the profile on first use. Once the profile exists the change needs its version in If-Match. A change publishes crm.profile.owner-changed.")
            .Accepts<SetProfileOwnerBody>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<ProfileResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/profiles/{partyKind}/{partyId}/actions/set-stage", (Func<string, string, HttpContext, ProfileService, Task<IResult>>)SetStageAsync)
            .RequirePermission("Crm.Profiles.Update")
            .EolentOperation(Module, "crmProfilesSetStage", Tenancy.TenantScoped, "CrmProfile", "Move the lifecycle stage to a code of the tenant's active list; creates the profile on first use. Every change is kept (see stage-changes) and publishes crm.profile.stage-changed; the same stage changes nothing. Once the profile exists the change needs its version in If-Match.")
            .Accepts<SetProfileStageBody>("application/json")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<ProfileResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/crm/profiles/{partyKind}/{partyId}/stage-changes", (Func<string, string, HttpContext, ProfileService, Task<IResult>>)ChangesAsync)
            .RequirePermission("Crm.Profiles.Read")
            .EolentOperation(Module, "crmProfilesStageChanges", Tenancy.TenantScoped, "CrmProfile", "The lifecycle stage changes of a party, oldest first, with the user, or the rule and signal, that caused each.")
            .Produces<StageChangeListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/crm/tags", (Func<HttpContext, TagService, Task<IResult>>)ListTagsAsync)
            .RequirePermission("Crm.Profiles.Read")
            .EolentOperation(Module, "crmTagsList", Tenancy.TenantScoped, "Tag", "The tag labels of the tenant with how many records carry each, most used first, at most 500.")
            .Produces<TagCountListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/crm/tags/{recordKind}/{recordId}", (Func<string, string, HttpContext, TagService, Task<IResult>>)GetTagsAsync)
            .RequirePermission("Crm.Profiles.Read")
            .EolentOperation(Module, "crmTagsGet", Tenancy.TenantScoped, "Tag", "The tags of a lead, opportunity, person or company (recordKind lead, opportunity, person or company).")
            .Produces<TagsResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/tags/{recordKind}/{recordId}", (Func<string, string, HttpContext, TagService, Task<IResult>>)AddTagAsync)
            .RequirePermission("Crm.Profiles.Update")
            .EolentOperation(Module, "crmTagsAdd", Tenancy.TenantScoped, "Tag", "Add a tag (up to 50 characters; up to 50 tags per record, else 422 Crm.Tags.Limit). Matching ignores case and accents; a tag the record has already changes nothing.")
            .Accepts<AddTagBody>("application/json")
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .Produces<TagsResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/crm/tags/{recordKind}/{recordId}", (Func<string, string, HttpContext, TagService, Task<IResult>>)RemoveTagAsync)
            .RequirePermission("Crm.Profiles.Update")
            .EolentOperation(Module, "crmTagsRemove", Tenancy.TenantScoped, "Tag", "Remove the tag named by the label query parameter; one the record does not have changes nothing.")
            .Produces<TagsResponse>(StatusCodes.Status200OK);
    }

    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();

    private static ProfileResponse Show(ProfileView v)
        => new(v.PartyKind, v.PartyId, v.Profile?.OwnerId, v.Profile?.LifecycleStage, v.Tags, v.Score, [.. v.Entries.Select(static e => new ScoreEntryResponse(e.RuleId, e.Points, e.TriggerKey, e.CreatedAt, e.ExpiresAt, e.ExpiresAt is null || e.ExpiresAt > DateTimeOffset.UtcNow))], v.Profile?.Version);

    private static async Task<T> BodyAsync<T>(HttpContext context)
    {
        try
        {
            return await context.Request.ReadFromJsonAsync<T>(context.RequestAborted).ConfigureAwait(false) ?? throw Malformed();
        }
        catch (System.Text.Json.JsonException)
        {
            throw Malformed();
        }
    }

    private static EolentValidationException Malformed() => new([new ValidationItem("Eolent.Validation.Malformed")]);

    // Once a profile exists a change needs the version the caller last saw (PRD X1); a first change creates it.
    private static async Task CheckVersionAsync(string partyKind, Guid partyId, HttpContext context, ProfileService service)
    {
        if (await service.FindAsync(partyKind, partyId, context.RequestAborted).ConfigureAwait(false) is { } profile)
        {
            context.Request.CheckIfMatch(profile);
        }
    }

    private static async Task<IResult> ShowWithETagAsync(ProfileView view, HttpContext context)
    {
        if (view.Profile is { } profile)
        {
            context.Response.SetETag(profile);
        }

        return await Task.FromResult(Results.Ok(Show(view))).ConfigureAwait(false);
    }

    private static async Task<IResult> GetAsync(string partyKind, string partyId, HttpContext context, ProfileService service)
        => await ShowWithETagAsync(await service.GetAsync(partyKind, ParseId(partyId), context.RequestAborted).ConfigureAwait(false), context).ConfigureAwait(false);

    private static async Task<IResult> SetOwnerAsync(string partyKind, string partyId, HttpContext context, ProfileService service)
    {
        var id = ParseId(partyId);
        var body = await BodyAsync<SetProfileOwnerBody>(context).ConfigureAwait(false);
        await service.GetAsync(partyKind, id, context.RequestAborted).ConfigureAwait(false);
        await CheckVersionAsync(partyKind, id, context, service).ConfigureAwait(false);
        return await ShowWithETagAsync(await service.SetOwnerAsync(partyKind, id, body.OwnerId, context.RequestAborted).ConfigureAwait(false), context).ConfigureAwait(false);
    }

    private static async Task<IResult> SetStageAsync(string partyKind, string partyId, HttpContext context, ProfileService service)
    {
        var id = ParseId(partyId);
        var body = await BodyAsync<SetProfileStageBody>(context).ConfigureAwait(false);
        await service.GetAsync(partyKind, id, context.RequestAborted).ConfigureAwait(false);
        await CheckVersionAsync(partyKind, id, context, service).ConfigureAwait(false);
        return await ShowWithETagAsync(await service.SetStageAsync(partyKind, id, body.Stage, context.RequestAborted).ConfigureAwait(false), context).ConfigureAwait(false);
    }

    private static async Task<IResult> ChangesAsync(string partyKind, string partyId, HttpContext context, ProfileService service)
    {
        var items = await service.GetChangesAsync(partyKind, ParseId(partyId), context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new StageChangeListResponse([.. items.Select(static c => new StageChangeItemResponse(c.Id, c.FromStage, c.ToStage, c.ChangedAt, c.ChangedBy, c.RuleId, c.SignalId))]));
    }

    private static async Task<IResult> ListTagsAsync(HttpContext context, TagService service)
        => Results.Json(new TagCountListResponse([.. (await service.ListAsync(context.RequestAborted).ConfigureAwait(false)).Select(static t => new TagCountResponse(t.Label, t.Count))]));

    private static async Task<IResult> GetTagsAsync(string recordKind, string recordId, HttpContext context, TagService service)
        => Results.Json(new TagsResponse(await service.GetAsync(recordKind, ParseId(recordId), context.RequestAborted).ConfigureAwait(false)));

    private static async Task<IResult> AddTagAsync(string recordKind, string recordId, HttpContext context, TagService service)
        => Results.Json(new TagsResponse(await service.AddAsync(recordKind, ParseId(recordId), (await BodyAsync<AddTagBody>(context).ConfigureAwait(false)).Label, context.RequestAborted).ConfigureAwait(false)));

    private static async Task<IResult> RemoveTagAsync(string recordKind, string recordId, HttpContext context, TagService service)
        => Results.Json(new TagsResponse(await service.RemoveAsync(recordKind, ParseId(recordId), context.Request.Query["label"].ToString(), context.RequestAborted).ConfigureAwait(false)));
}
