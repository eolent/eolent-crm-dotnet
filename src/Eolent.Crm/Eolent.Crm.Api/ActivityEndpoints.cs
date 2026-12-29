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

/// <summary>A link as the API shows it.</summary>
public sealed record LinkResponse(string Kind, Guid? RecordId, string? Module, string? EntityType, string? EntityId);

/// <summary>An attendee as the API shows it.</summary>
public sealed record AttendeeResponse(string Kind, Guid Id);

/// <summary>An activity as the API shows it; a list leaves <c>links</c> and <c>attendees</c> out. <c>emailMessageId</c> is the logged message of an e-mail activity (read it with <c>crmEmailMessagesGet</c>).</summary>
public sealed record ActivityResponse(
    Guid Id,
    string Kind,
    string Subject,
    string? Body,
    Guid? OwnerId,
    DateTimeOffset At,
    DateTimeOffset? OccurredAt,
    DateTimeOffset? StartsAt,
    DateTimeOffset? EndsAt,
    DateTimeOffset? DueAt,
    string? Location,
    DateTimeOffset? DoneAt,
    Guid? DoneBy,
    IReadOnlyList<LinkResponse>? Links,
    IReadOnlyList<AttendeeResponse>? Attendees,
    string Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    Guid? EmailMessageId = null);

/// <summary>The envelope of a list of activities.</summary>
public sealed record ActivityListResponse(IReadOnlyList<ActivityResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>Body of <c>crmActivitiesUpdate</c>: every property is optional; links change through <c>crmActivitiesSetLinks</c> and attendees are set when the meeting is created.</summary>
public sealed record UpdateActivityBody(string? Subject, string? Body, Guid? OwnerId, string? Location, DateTimeOffset? OccurredAt, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, DateTimeOffset? DueAt);

/// <summary>Body of <c>crmActivitiesSetLinks</c>.</summary>
public sealed record SetLinksBody(IReadOnlyList<LinkInput>? Links);

/// <summary>Body of <c>crmActivitiesSetDone</c>.</summary>
public sealed record SetDoneBody(bool? Done);

/// <summary>One item of a timeline as the API shows it.</summary>
public sealed record TimelineItemResponse(string Type, Guid Id, DateTimeOffset At, string? Kind, string? Subject, string? From, string? To, string? Reason, Guid? By, string? Module = null, string? SourceKind = null, string? Link = null);

/// <summary>A page of a timeline.</summary>
public sealed record TimelineResponse(IReadOnlyList<TimelineItemResponse> Items, string? NextCursor);

/// <summary>The activity and timeline operations (PRD A1 to A3, A5, A6).</summary>
internal static class ActivityEndpoints
{
    private const string Module = CrmEndpoints.Module;
    private const string Cursor = "crm-activities";
    private const string TimelineCursor = "crm-timeline";

    private static readonly ListQuerySpec Spec = new()
    {
        Filterable = [new ListFilterSpec("kind"), new ListFilterSpec("owner"), new ListFilterSpec("state"), new ListFilterSpec("record")],
        Sortable = ["at"],
        DefaultSort = new ListSort("at", Descending: true),
        Searchable = true,
    };

    private static readonly ListQuerySpec TimelineSpec = new()
    {
        Filterable = [new ListFilterSpec("record")],
        Sortable = ["at"],
        DefaultSort = new ListSort("at", Descending: true),
    };

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/crm/activities", (Func<HttpContext, ActivityService, ListCursorCodec, Task<IResult>>)ListAsync)
            .RequirePermission("Crm.Activities.Read")
            .EolentOperation(Module, "crmActivitiesList", Tenancy.TenantScoped, "Activity", "The activities by time, newest first, or oldest first with sort=at; filter[kind], filter[owner], filter[state] (open or done, tasks only), filter[record] (a linked record: lead:<id>, person:<id>, company:<id>, opportunity:<id> or external:<module>:<entityType>:<entityId>); q searches the subject. My open tasks are filter[kind]=task, filter[state]=open and filter[owner]=<me> with includeTotal.")
            .EolentList(Spec)
            .Produces<ActivityListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/activities", (Func<HttpContext, ActivityService, Task<IResult>>)CreateAsync)
            .RequirePermission("Crm.Activities.Create")
            .EolentOperation(Module, "crmActivitiesCreate", Tenancy.TenantScoped, "Activity", "Create a call, meeting, task or note linked to one to twenty records. A task needs dueAt; a meeting startsAt and a later endsAt and may have attendees; a call or note defaults occurredAt to now.")
            .Idempotent()
            .Accepts<NewActivity>("application/json")
            .EmitsETag()
            .Produces<ActivityResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/crm/activities/{activityId}", (Func<string, HttpContext, ActivityService, Task<IResult>>)GetAsync)
            .RequirePermission("Crm.Activities.Read")
            .EolentOperation(Module, "crmActivitiesGet", Tenancy.TenantScoped, "Activity", "One activity with its links and attendees.")
            .EmitsETag()
            .Produces<ActivityResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/crm/activities/{activityId}", (Func<string, HttpContext, ActivityService, Task<IResult>>)UpdateAsync)
            .RequirePermission("Crm.Activities.Update")
            .EolentOperation(Module, "crmActivitiesUpdate", Tenancy.TenantScoped, "Activity", "Change an activity (JSON Merge Patch); its kind never changes, the links change through the links operation, and a logged e-mail is not changed by hand.")
            .Accepts<UpdateActivityBody>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<ActivityResponse>(StatusCodes.Status200OK);
        endpoints.MapPut("/api/v1/crm/activities/{activityId}/links", (Func<string, HttpContext, ActivityService, Task<IResult>>)SetLinksAsync)
            .RequirePermission("Crm.Activities.Update")
            .EolentOperation(Module, "crmActivitiesSetLinks", Tenancy.TenantScoped, "Activity", "Replace the records an activity is linked to (one to twenty).")
            .Accepts<SetLinksBody>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<ActivityResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/activities/{activityId}/actions/set-done", (Func<string, HttpContext, ActivityService, Task<IResult>>)SetDoneAsync)
            .RequirePermission("Crm.Activities.Update")
            .EolentOperation(Module, "crmActivitiesSetDone", Tenancy.TenantScoped, "Activity", "Mark a task done (done=true, with who and when) or open it again (done=false); only a task can be done.")
            .Accepts<SetDoneBody>("application/json")
            .RequiresIfMatch()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .EmitsETag()
            .Produces<ActivityResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/crm/activities/{activityId}", (Func<string, HttpContext, ActivityService, Task<IResult>>)DeleteAsync)
            .RequirePermission("Crm.Activities.Update")
            .EolentOperation(Module, "crmActivitiesDelete", Tenancy.TenantScoped, "Activity", "Delete an activity with its links and attendees. It needs Crm.Activities.Update, and then either Crm.Activities.Delete or being the owner of the task or note; a logged e-mail is never deleted this way.")
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapGet("/api/v1/crm/timeline", (Func<HttpContext, ActivityService, ListCursorCodec, Eolent.Kernel.Authorization.ICallerAccessor, Eolent.Kernel.Authorization.IPermissionChecker, Task<IResult>>)TimelineAsync)
            .RequirePermission("Crm.Activities.Read")
            .EolentOperation(Module, "crmTimelineList", Tenancy.TenantScoped, "Activity", "The timeline of one record, newest first: its activities, and for a lead its status changes and for an opportunity its stage changes (logged e-mail, signals, lifecycle changes and conversions join the timeline with the steps that build them). filter[record] is required (lead:<id>, person:<id>, company:<id>, opportunity:<id> or external:<module>:<entityType>:<entityId>).")
            .EolentList(TimelineSpec)
            .Produces<TimelineResponse>(StatusCodes.Status200OK);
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

    private static ActivityResponse Show(Activity a, IReadOnlyList<ActivityLink>? links = null, IReadOnlyList<ActivityAttendee>? attendees = null)
        => new(a.Id, a.Kind, a.Subject, a.Body, a.OwnerId, a.At, a.OccurredAt, a.StartsAt, a.EndsAt, a.DueAt, a.Location, a.DoneAt, a.DoneBy,
            links?.Select(static l => new LinkResponse(l.RecordKind, l.RecordId, l.Module, l.EntityType, l.EntityId)).ToList(),
            attendees?.Select(static x => new AttendeeResponse(x.AttendeeKind, x.AttendeeId)).ToList(), a.Version, a.CreatedAt, a.UpdatedAt, a.EmailMessageId);

    private static ActivityResponse Show(ActivityView v) => Show(v.Activity, v.Links, v.Attendees);

    private static string? One(ListRequest request, string name) => request.Equal.TryGetValue(name, out var values) ? Convert.ToString(values[0], CultureInfo.InvariantCulture) : null;

    private static string CheckRecord(string text)
    {
        var parts = text.Split(':');
        var id = parts.Length == 2 && Guid.TryParse(parts[1], out var g) ? g : (Guid?)null;
        var key = parts.Length == 2 ? ActivityService.KeyOf(parts[0], id, null, null, null) : parts.Length == 4 && parts[0] == RecordKinds.External ? ActivityService.KeyOf(RecordKinds.External, null, parts[1], parts[2], parts[3]) : null;
        return key ?? throw new EolentValidationException([ValidationItem.InvalidParameter("filter[record]")]);
    }

    private static ActivityPosition? Position(ListCursorCodec codec, ListRequest request, string name)
    {
        if (request.Cursor is null)
        {
            return null;
        }

        var position = codec.Decode(name, request, request.Cursor);
        var rank = 0;
        return position is null || position.Count is not (2 or 3) || !Guid.TryParse(position[1], out var id) || (position.Count == 3 && !int.TryParse(position[2], NumberStyles.None, CultureInfo.InvariantCulture, out rank))
            || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            ? throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")])
            : new ActivityPosition(at, id, rank);
    }

    private static async Task<IResult> CreateAsync(HttpContext context, ActivityService service)
    {
        var view = await service.CreateAsync(await BodyAsync<NewActivity>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(view.Activity);
        return Results.Created($"/api/v1/crm/activities/{view.Activity.Id}", Show(view));
    }

    private static async Task<IResult> GetAsync(string activityId, HttpContext context, ActivityService service)
    {
        var activity = await service.GetRequiredAsync(ParseId(activityId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(activity);
        return Results.Ok(Show(await service.ViewAsync(activity, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> UpdateAsync(string activityId, HttpContext context, ActivityService service)
    {
        var activity = await service.GetRequiredAsync(ParseId(activityId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(activity);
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

        await service.UpdateAsync(activity, MergePatch.Read(body, ActivityService.PatchNames), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(activity);
        return Results.Ok(Show(await service.ViewAsync(activity, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> SetLinksAsync(string activityId, HttpContext context, ActivityService service)
    {
        var activity = await service.GetRequiredAsync(ParseId(activityId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(activity);
        await service.ReplaceLinksAsync(activity, (await BodyAsync<SetLinksBody>(context).ConfigureAwait(false)).Links, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(activity);
        return Results.Ok(Show(await service.ViewAsync(activity, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> SetDoneAsync(string activityId, HttpContext context, ActivityService service)
    {
        var activity = await service.GetRequiredAsync(ParseId(activityId), context.RequestAborted).ConfigureAwait(false);
        context.Request.CheckIfMatch(activity);
        var body = await BodyAsync<SetDoneBody>(context).ConfigureAwait(false);
        await service.SetDoneAsync(activity, body.Done ?? throw new EolentValidationException([ValidationItem.Required("done")]), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(activity);
        return Results.Ok(Show(await service.ViewAsync(activity, context.RequestAborted).ConfigureAwait(false)));
    }

    private static async Task<IResult> DeleteAsync(string activityId, HttpContext context, ActivityService service)
    {
        await service.DeleteAsync(await service.GetRequiredAsync(ParseId(activityId), context.RequestAborted).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> ListAsync(HttpContext context, ActivityService service, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, Spec);
        if (request.Sort.Count > 1 || request.Sort[0].Property != "at")
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        var kind = One(request, "kind");
        if (kind is not null && kind is not (ActivityKinds.Call or ActivityKinds.Meeting or ActivityKinds.Task or ActivityKinds.Note or ActivityKinds.Email))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("filter[kind]")]);
        }

        var state = One(request, "state");
        if (state is not null && state is not ("open" or "done"))
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("filter[state]")]);
        }

        Guid? owner = One(request, "owner") is { } text ? (Guid.TryParse(text, out var id) ? id : throw new EolentValidationException([ValidationItem.InvalidParameter("filter[owner]")])) : null;
        var filter = new ActivityFilter(kind, owner, state, One(request, "record") is { } record ? CheckRecord(record) : null, request.Search);
        var after = Position(codec, request, Cursor);
        int? total = request.IncludeTotal ? await service.CountAsync(filter, context.RequestAborted).ConfigureAwait(false) : null;
        var page = await service.ListAsync(filter, request.Limit, after, context.RequestAborted, request.Sort[0].Descending).ConfigureAwait(false);
        string? next = page.HasMore ? codec.Encode(Cursor, request, [MergePatch.Stamp(page.Items[^1].At), page.Items[^1].Id.ToString()]) : null;
        return Results.Json(new ActivityListResponse([.. page.Items.Select(static a => Show(a))], next, total));
    }

    private static async Task<IResult> TimelineAsync(HttpContext context, ActivityService service, ListCursorCodec codec, Eolent.Kernel.Authorization.ICallerAccessor callers, Eolent.Kernel.Authorization.IPermissionChecker permissions)
    {
        var request = ListQueryParser.Parse(context.Request, TimelineSpec);
        var record = One(request, "record") is { } r ? CheckRecord(r) : throw new EolentValidationException([ValidationItem.Required("filter[record]")]);
        var after = Position(codec, request, TimelineCursor);
        // Signals need Crm.Signals.Read and the subject of logged e-mail Crm.Email.Read (PRD S2, A5); the facade applies the same rules.
        var access = await TimelineAccess.ForAsync(callers, permissions, context.RequestAborted).ConfigureAwait(false);
        var page = await service.TimelineAsync(record, request.Limit, after, context.RequestAborted, access.Signals).ConfigureAwait(false);
        string? next = page.HasMore ? codec.Encode(TimelineCursor, request, [MergePatch.Stamp(page.Items[^1].At), page.Items[^1].Id.ToString(), page.Items[^1].Rank.ToString(CultureInfo.InvariantCulture)]) : null;
        return Results.Json(new TimelineResponse([.. page.Items.Select(i => new TimelineItemResponse(i.Type, i.Id, i.At, i.Kind, i.Kind == ActivityKinds.Email && !access.Mail ? null : i.Subject, i.From, i.To, i.Reason, i.By, i.Module, i.SourceKind, i.Link))], next));
    }
}
