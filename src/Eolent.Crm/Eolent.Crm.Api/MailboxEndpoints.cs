using System;
using System.Collections.Generic;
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

/// <summary>A mailbox as the API shows it. The password is never part of it: <c>passwordSetAt</c> says when it was set.</summary>
public sealed record MailboxResponse(Guid Id, string Name, string Host, int Port, string UserName, IReadOnlyList<string> Folders, string Status, DateTimeOffset PasswordSetAt, int FailureCount, DateTimeOffset? FailedAt, DateTimeOffset? LastPolledAt, string Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>The tenant's mailboxes.</summary>
public sealed record MailboxListResponse(IReadOnlyList<MailboxResponse> Items);

/// <summary>The mailbox operations (PRD E4, D3): an administrator registers, changes and removes the mailboxes whose mail the module logs.</summary>
internal static class MailboxEndpoints
{
    private const string Module = CrmEndpoints.Module;

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/crm/mailboxes", (Func<HttpContext, MailboxService, Task<IResult>>)ListAsync)
            .RequirePermission("Crm.Mailboxes.Manage")
            .EolentOperation(Module, "crmMailboxesList", Tenancy.TenantScoped, "Mailbox", "The registered mailboxes by name, with their status. The password is never shown.")
            .Produces<MailboxListResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/crm/mailboxes", (Func<HttpContext, MailboxService, Task<IResult>>)CreateAsync)
            .RequirePermission("Crm.Mailboxes.Manage")
            .EolentOperation(Module, "crmMailboxesCreate", Tenancy.TenantScoped, "Mailbox", "Register a mailbox to read over IMAP with TLS: name, host, port (993 is TLS from the start, another port needs STARTTLS), user name, password (a secret of the record, never returned) and the folders to read (INBOX when none). The job Crm.Mailboxes.Poll then logs the matching messages as inbound mail; it takes the end of each folder as its starting point, so mail that is already there is not read, and it changes nothing on the server.")
            .Idempotent()
            .Accepts<NewMailbox>("application/json")
            .EmitsETag()
            .Produces<MailboxResponse>(StatusCodes.Status201Created);
        endpoints.MapGet("/api/v1/crm/mailboxes/{mailboxId}", (Func<string, HttpContext, MailboxService, Task<IResult>>)GetAsync)
            .RequirePermission("Crm.Mailboxes.Manage")
            .EolentOperation(Module, "crmMailboxesGet", Tenancy.TenantScoped, "Mailbox", "One mailbox, with its status, its folders and when it was last read. The password is never shown.")
            .EmitsETag()
            .Produces<MailboxResponse>(StatusCodes.Status200OK);
        endpoints.MapPatch("/api/v1/crm/mailboxes/{mailboxId}", (Func<string, HttpContext, MailboxService, Task<IResult>>)UpdateAsync)
            .RequirePermission("Crm.Mailboxes.Manage")
            .EolentOperation(Module, "crmMailboxesUpdate", Tenancy.TenantScoped, "Mailbox", "Change a mailbox (a property that is left out stays): folders is the whole new list; active=true turns a failed or paused mailbox on again and active=false pauses it. A new host, port, user name or password takes the folders' positions away, so reading starts again from the end of each folder.")
            .Accepts<MailboxChange>("application/merge-patch+json", "application/json")
            .RequiresIfMatch()
            .EmitsETag()
            .Produces<MailboxResponse>(StatusCodes.Status200OK);
        endpoints.MapDelete("/api/v1/crm/mailboxes/{mailboxId}", (Func<string, HttpContext, MailboxService, Task<IResult>>)RemoveAsync)
            .RequirePermission("Crm.Mailboxes.Manage")
            .EolentOperation(Module, "crmMailboxesRemove", Tenancy.TenantScoped, "Mailbox", "Remove a mailbox with the messages that were read from it, their addresses, their email activities on the records and the threads that are left empty; audited. A repeat after an interruption goes on where it stopped.")
            .Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<MailboxResponse> ShowAsync(Mailbox m, MailboxService service, System.Threading.CancellationToken cancellationToken)
        => new(m.Id, m.Name, m.Host, m.Port, m.UserName, await service.FolderNamesAsync(m.Id, cancellationToken).ConfigureAwait(false), m.Status, m.PasswordSetAt, m.FailureCount, m.FailedAt, m.LastPolledAt, m.Version, m.CreatedAt, m.UpdatedAt);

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

    private static async Task<IResult> ListAsync(HttpContext context, MailboxService service)
    {
        var items = new List<MailboxResponse>();
        foreach (var mailbox in await service.ListAsync(context.RequestAborted).ConfigureAwait(false))
        {
            items.Add(await ShowAsync(mailbox, service, context.RequestAborted).ConfigureAwait(false));
        }

        return Results.Json(new MailboxListResponse(items));
    }

    private static async Task<IResult> CreateAsync(HttpContext context, MailboxService service)
    {
        var mailbox = await service.CreateAsync(await BodyAsync<NewMailbox>(context).ConfigureAwait(false), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(mailbox);
        return Results.Created($"/api/v1/crm/mailboxes/{mailbox.Id}", await ShowAsync(mailbox, service, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> GetAsync(string mailboxId, HttpContext context, MailboxService service)
    {
        var mailbox = await service.GetRequiredAsync(ParseId(mailboxId), context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(mailbox);
        return Results.Ok(await ShowAsync(mailbox, service, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> UpdateAsync(string mailboxId, HttpContext context, MailboxService service)
    {
        var id = ParseId(mailboxId);
        var change = await BodyAsync<MailboxChange>(context).ConfigureAwait(false);
        var mailbox = await service.UpdateAsync(id, change, context.Request.CheckIfMatch, context.RequestAborted).ConfigureAwait(false);
        context.Response.SetETag(mailbox);
        return Results.Ok(await ShowAsync(mailbox, service, context.RequestAborted).ConfigureAwait(false));
    }

    private static async Task<IResult> RemoveAsync(string mailboxId, HttpContext context, MailboxService service)
    {
        await service.RemoveAsync(ParseId(mailboxId), context.RequestAborted).ConfigureAwait(false);
        return Results.NoContent();
    }
}
