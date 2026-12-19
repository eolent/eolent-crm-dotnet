using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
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

/// <summary>A signal as the API shows it.</summary>
public sealed record SignalResponse(Guid Id, string Kind, DateTimeOffset OccurredAt, string ExternalId, Guid? LeadId, Guid? PersonId, Guid? CompanyId, JsonElement? Data, DateTimeOffset RecordedAt);

/// <summary>The envelope of a list of signals.</summary>
public sealed record SignalListResponse(IReadOnlyList<SignalResponse> Items, string? NextCursor);

/// <summary>The signal operations (PRD S1 to S4).</summary>
internal static class SignalEndpoints
{
    private const string Module = CrmEndpoints.Module;
    private const string Cursor = "crm-signals";

    private static readonly ListQuerySpec Spec = new()
    {
        Filterable = [new ListFilterSpec("kind"), new ListFilterSpec("record")],
        Sortable = ["occurredAt"],
        DefaultSort = new ListSort("occurredAt", Descending: true),
    };

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/crm/signals", (Func<HttpContext, SignalService, Task<IResult>>)RecordAsync)
            .RequirePermission("Crm.Signals.Record")
            .EolentOperation(Module, "crmSignalsRecord", Tenancy.TenantScoped, "Signal", "Record a fact about a lead, a person, a company or an e-mail address: a kind from the tenant's list, an externalId (unique per kind: a repeat answers 200 with the signal recorded first and writes nothing), when it happened and a small data object (up to 4 KiB; keep personal data out of it). An address is attached to the open lead or the person that has it, or creates a lead with source product when Crm.Signals.CreateLeadForUnknown is on (default) and is refused with 422 Crm.Signals.UnknownSubject when it is off. A signal about a converted lead is recorded for the person it became. Needs Crm.Signals.Record; an agent or a service principal may hold it.")
            .Idempotent()
            .Accepts<NewSignal>("application/json")
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .Produces<SignalResponse>(StatusCodes.Status201Created)
            .Produces<SignalResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/crm/signals", (Func<HttpContext, SignalService, ListCursorCodec, Task<IResult>>)ListAsync)
            .RequirePermission("Crm.Signals.Read")
            .EolentOperation(Module, "crmSignalsList", Tenancy.TenantScoped, "Signal", "The signals by the time they happened, newest first; filter[kind] and filter[record] (lead:<id>, person:<id> or company:<id>).")
            .EolentList(Spec)
            .Produces<SignalListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/crm/signals/{signalId}", (Func<string, HttpContext, SignalService, Task<IResult>>)GetAsync)
            .RequirePermission("Crm.Signals.Read")
            .EolentOperation(Module, "crmSignalsGet", Tenancy.TenantScoped, "Signal", "One signal.")
            .Produces<SignalResponse>(StatusCodes.Status200OK);
    }

    private static SignalResponse Show(Signal s)
        => new(s.Id, s.Kind, s.OccurredAt, s.ExternalId, s.LeadId, s.PersonId, s.CompanyId, s.Data is null ? null : JsonDocument.Parse(s.Data).RootElement.Clone(), s.RecordedAt);

    private static async Task<IResult> RecordAsync(HttpContext context, SignalService service)
    {
        NewSignal body;
        try
        {
            body = await context.Request.ReadFromJsonAsync<NewSignal>(context.RequestAborted).ConfigureAwait(false) ?? throw Malformed();
        }
        catch (JsonException)
        {
            throw Malformed();
        }

        var result = await service.RecordAsync(body, context.RequestAborted).ConfigureAwait(false);
        return result.Created ? Results.Created($"/api/v1/crm/signals/{result.Signal.Id}", Show(result.Signal)) : Results.Ok(Show(result.Signal));
    }

    private static async Task<IResult> GetAsync(string signalId, HttpContext context, SignalService service)
        => Results.Ok(Show(await service.GetRequiredAsync(Guid.TryParse(signalId, out var id) ? id : throw EolentException.NotFound(), context.RequestAborted).ConfigureAwait(false)));

    private static async Task<IResult> ListAsync(HttpContext context, SignalService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, Spec);
        if (request.Sort.Count > 1 || request.Sort[0].Property != "occurredAt" || !request.Sort[0].Descending)
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        string? One(string name) => request.Equal.TryGetValue(name, out var values) ? Convert.ToString(values[0], CultureInfo.InvariantCulture) : null;
        string? recordKind = null;
        Guid? recordId = null;
        if (One("record") is { } record)
        {
            var parts = record.Split(':');
            if (parts.Length != 2 || parts[0] is not (RecordKinds.Lead or RecordKinds.Person or RecordKinds.Company) || !Guid.TryParse(parts[1], out var id))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("filter[record]")]);
            }

            (recordKind, recordId) = (parts[0], id);
        }

        ActivityPosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(Cursor, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var afterId) || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new ActivityPosition(at, afterId);
        }

        var page = await service.ListAsync(new SignalFilter(One("kind"), recordKind, recordId), request.Limit, after, context.RequestAborted).ConfigureAwait(false);
        string? next = page.HasMore ? codec.Encode(Cursor, request, [MergePatch.Stamp(page.Items[^1].OccurredAt), page.Items[^1].Id.ToString()]) : null;
        return Results.Json(new SignalListResponse([.. page.Items.Select(static s => Show(s))], next));
    }

    private static EolentValidationException Malformed() => new([new ValidationItem("Eolent.Validation.Malformed")]);
}
