using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Crm.Application;
using Eolent.Crm.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Manifests;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Crm.Api;

/// <summary>A consent record as the API shows it.</summary>
public sealed record ConsentResponse(Guid Id, string Address, string Purpose, string Basis, DateTimeOffset GivenAt, string? Source, DateTimeOffset? WithdrawnAt);

/// <summary>The consent records of one address.</summary>
public sealed record ConsentListResponse(IReadOnlyList<ConsentResponse> Items);

/// <summary>Body of <c>crmConsentWithdraw</c>.</summary>
public sealed record WithdrawBody(string? Address, string? Purpose);

/// <summary>How many records a withdrawal changed.</summary>
public sealed record WithdrawResponse(int Withdrawn);

/// <summary>A suppressed address as the API shows it.</summary>
public sealed record SuppressionResponse(Guid Id, string Address, string Reason, DateTimeOffset AddedAt, Guid? AddedBy);

/// <summary>A page of suppressions.</summary>
public sealed record SuppressionListResponse(IReadOnlyList<SuppressionResponse> Items, string? NextCursor);

/// <summary>Body of <c>crmSuppressionsAdd</c>.</summary>
public sealed record AddSuppressionBody(string? Address, string? Reason);

/// <summary>Makes and reads the signed token of the unsubscribe link (PRD C4): it names the tenant and the address, needs no sign-in and cannot be forged.</summary>
public sealed class UnsubscribeTokens(IDataProtectionProvider provider) : IUnsubscribeLinks
{
    private readonly IDataProtector _protector = provider.CreateProtector("Eolent.Crm.Unsubscribe.v1");

    /// <summary>The token for an address of a tenant.</summary>
    public string Create(Guid tenantId, string addressKey) => _protector.Protect($"{tenantId:N}|{addressKey}");

    /// <inheritdoc />
    public string CreateToken(Guid tenantId, string addressKey) => Create(tenantId, addressKey);

    /// <summary>The tenant and the address a token names, or null when it is not one of ours.</summary>
    public (Guid TenantId, string AddressKey)? Read(string token)
    {
        try
        {
            var parts = _protector.Unprotect(token).Split('|', 2);
            return parts.Length == 2 && Guid.TryParseExact(parts[0], "N", out var tenant) ? (tenant, parts[1]) : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }
}

/// <summary>The consent and suppression operations (PRD C1 to C4).</summary>
internal static class ConsentEndpoints
{
    private const string Module = CrmEndpoints.Module;
    private const string Cursor = "crm-suppressions";

    private static readonly ListQuerySpec SuppressionSpec = new()
    {
        Filterable = [new ListFilterSpec("address")],
        Sortable = ["addedAt"],
        DefaultSort = new ListSort("addedAt", Descending: true),
    };

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/crm/consent", (Func<HttpContext, ConsentService, Task<IResult>>)RecordAsync)
            .RequirePermission("Crm.Consent.Manage")
            .EolentOperation(Module, "crmConsentRecord", Tenancy.TenantScoped, "ConsentRecord", "Record that an address consented, or that another lawful basis applies, for a purpose (newsletter, product-updates, sales or any lower-case name) with the time and where it came from. A record is never edited: a withdrawal marks it and a new consent is a new record.")
            .Idempotent()
            .Accepts<NewConsent>("application/json")
            .Produces<ConsentResponse>(StatusCodes.Status201Created);
        endpoints.MapPost("/api/v1/crm/consent/actions/withdraw", (Func<HttpContext, ConsentService, Task<IResult>>)WithdrawAsync)
            .RequirePermission("Crm.Consent.Manage")
            .EolentOperation(Module, "crmConsentWithdraw", Tenancy.TenantScoped, "ConsentRecord", "Withdraw what is in force for an address, for one purpose or (with no purpose) all of them.")
            .Accepts<WithdrawBody>("application/json")
            .Produces<WithdrawResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/crm/consent", (Func<HttpContext, ConsentService, Task<IResult>>)ListAsync)
            .RequirePermission("Crm.Consent.Read")
            .EolentOperation(Module, "crmConsentList", Tenancy.TenantScoped, "ConsentRecord", "The consent records of one address, newest first: the query parameter address is required.")
            .WithQueryParameter("address", "string", "The address to read the consent records of.", required: true)
            .Produces<ConsentListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/crm/suppressions", (Func<HttpContext, ConsentService, ListCursorCodec, Task<IResult>>)ListSuppressionsAsync)
            .RequirePermission("Crm.Consent.Read")
            .EolentOperation(Module, "crmSuppressionsList", Tenancy.TenantScoped, "Suppression", "The addresses that must not receive messages that are not one-to-one, newest first; filter[address] looks one up (the composer uses it to warn before a one-to-one message).")
            .EolentList(SuppressionSpec)
            .Produces<SuppressionListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/suppressions", (Func<HttpContext, ConsentService, Task<IResult>>)AddSuppressionAsync)
            .RequirePermission("Crm.Email.Send")
            .EolentOperation(Module, "crmSuppressionsAdd", Tenancy.TenantScoped, "Suppression", "Add an address to the suppression list with a reason (unsubscribed, bounced, complained or manual); audited. An address that is there already answers 200 with its first entry.")
            .Idempotent()
            .Accepts<AddSuppressionBody>("application/json")
            .Produces<SuppressionResponse>(StatusCodes.Status201Created)
            .Produces<SuppressionResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/crm/suppressions/{suppressionId}", (Func<string, HttpContext, ConsentService, Task<IResult>>)RemoveSuppressionAsync)
            .RequirePermission("Crm.Consent.Manage")
            .EolentOperation(Module, "crmSuppressionsRemove", Tenancy.TenantScoped, "Suppression", "Remove an address from the suppression list; needs Crm.Consent.Manage; audited.")
            .Produces(StatusCodes.Status204NoContent);
    }

    private static ConsentResponse Show(ConsentRecord r) => new(r.Id, r.AddressKey, r.Purpose, r.Basis, r.GivenAt, r.Source, r.WithdrawnAt);

    private static SuppressionResponse Show(Suppression s) => new(s.Id, SuppressionHasher.IsHash(s.AddressKey) ? "[erased]" : s.AddressKey, s.Reason, s.AddedAt, s.AddedBy);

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

    private static async Task<IResult> RecordAsync(HttpContext context, ConsentService service)
    {
        var record = await service.RecordAsync(await BodyAsync<NewConsent>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        return Results.Created("/api/v1/crm/consent?address=" + Uri.EscapeDataString(record.AddressKey), Show(record));
    }

    private static async Task<IResult> WithdrawAsync(HttpContext context, ConsentService service)
    {
        var body = await BodyAsync<WithdrawBody>(context).ConfigureAwait(false);
        return Results.Json(new WithdrawResponse(await service.WithdrawAsync(body.Address, body.Purpose, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> ListAsync(HttpContext context, ConsentService service)
    {
        var address = context.Request.Query["address"].ToString();
        return Results.Json(new ConsentListResponse([.. (await service.ListAsync(string.IsNullOrEmpty(address) ? null : address, context.RequestAborted).ConfigureAwait(false)).Select(static r => Show(r))]));
    }

    private static async Task<IResult> ListSuppressionsAsync(HttpContext context, ConsentService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, SuppressionSpec);
        if (request.Sort.Count > 1 || request.Sort[0].Property != "addedAt" || !request.Sort[0].Descending)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        var address = request.Equal.TryGetValue("address", out var values) ? Convert.ToString(values[0], CultureInfo.InvariantCulture) : null;
        ActivityPosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(Cursor, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id) || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new ActivityPosition(at, id);
        }

        var page = await service.ListSuppressionsAsync(address, request.Limit, after, context.RequestAborted).ConfigureAwait(false);
        string? next = page.HasMore ? codec.Encode(Cursor, request, [MergePatch.Stamp(page.Items[^1].AddedAt), page.Items[^1].Id.ToString()]) : null;
        return Results.Json(new SuppressionListResponse([.. page.Items.Select(static s => Show(s))], next));
    }

    private static async Task<IResult> AddSuppressionAsync(HttpContext context, ConsentService service)
    {
        var body = await BodyAsync<AddSuppressionBody>(context).ConfigureAwait(false);
        var (suppression, created) = await service.SuppressAsync(body.Address, body.Reason, context.RequestAborted).ConfigureAwait(false);
        return created ? Results.Created($"/api/v1/crm/suppressions?filter[address]={Uri.EscapeDataString(suppression.AddressKey)}", Show(suppression)) : Results.Ok(Show(suppression));
    }

    private static async Task<IResult> RemoveSuppressionAsync(string suppressionId, HttpContext context, ConsentService service)
    {
        await service.RemoveSuppressionAsync(Guid.TryParse(suppressionId, out var id) ? id : throw EolentException.NotFound(), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }
}

/// <summary>Maps the unsubscribe link of messages that are not one-to-one (PRD C4).</summary>
public static class CrmUnsubscribeEndpoints
{
    /// <summary>
    /// Maps <c>GET</c> and <c>POST /hooks/crm/unsubscribe/{token}</c>: the signed token names the tenant and the address; it needs no sign-in. The address is added to the tenant's suppression list and every purpose it
    /// consented to is withdrawn; a repeat changes nothing. <c>POST</c> serves the one-click unsubscribe of mail clients. The endpoint lives outside <c>/api</c>, is not part of the API description and the application
    /// does not have to call it when it sends no such messages.
    /// </summary>
    public static IEndpointConventionBuilder MapEolentCrmUnsubscribe(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapMethods("/hooks/crm/unsubscribe/{token}", ["GET", "POST"], async (string token, HttpContext context) =>
        {
            var tokens = context.RequestServices.GetRequiredService<UnsubscribeTokens>();
            if (tokens.Read(token) is not var (tenant, key))
            {
                return Results.NotFound();
            }

            using var scope = AmbientTenantContext.Use(tenant);
            await context.RequestServices.GetRequiredService<ConsentService>().UnsubscribeAsync(key, context.RequestAborted).ConfigureAwait(false);
            return Results.Text("<!doctype html><meta charset=\"utf-8\"><title>Unsubscribed</title><p>You have been unsubscribed.</p>", "text/html", System.Text.Encoding.UTF8);
        }).WithMetadata(new EolentTenancyAttribute(Tenancy.None)).ExcludeFromDescription();
    }
}
