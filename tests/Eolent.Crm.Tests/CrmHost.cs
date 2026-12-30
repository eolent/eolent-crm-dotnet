using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Api;
using Eolent.Crm.Application;
using Eolent.Identity.Contracts;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Eolent.Crm.Tests;

/// <summary>
/// The CRM module in a real pipeline (tenancy, authentication, permissions, errors, the data layer on the in-memory provider): what the endpoints do over HTTP. The in-memory provider enforces no unique
/// index and has no transactions, so what the database enforces is tested on PostgreSQL and SQL Server in the data contract. People and roles are a fake directory; mail is a recording sender.
/// </summary>
public sealed class CrmHost : IAsyncDisposable
{
    public static readonly Guid Ann = Guid.Parse("a0000000-0000-4000-8000-000000000001");
    public static readonly Guid Bob = Guid.Parse("b0000000-0000-4000-8000-000000000002");
    public static readonly Guid Carol = Guid.Parse("c0000000-0000-4000-8000-000000000003");
    public static readonly Guid Ghost = Guid.Parse("9d000000-0000-4000-8000-00000000000d");
    public static readonly Guid Dan = Guid.Parse("d0000000-0000-4000-8000-000000000007");
    public static readonly Guid NoMail = Guid.Parse("e0000000-0000-4000-8000-000000000008");
    public static readonly Guid OpportunitiesOnly = Guid.Parse("a1000000-0000-4000-8000-000000000009");
    public static readonly Guid Robot = Guid.Parse("f0000000-0000-4000-8000-000000000006");

    /// <summary>The IMAP server of the tests: a folder of messages the mailbox job reads.</summary>
    public FakeImap Imap { get; } = new();

    private readonly WebApplication _app;
    private readonly TestTokenIssuer _issuer = new();

    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class Tenants : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken)
            => Task.FromResult<TenantInfo?>(id == ConformanceFixture.TenantA ? new(id, "alpha", TenantStatus.Active) : id == ConformanceFixture.TenantB ? new(id, "beta", TenantStatus.Active) : null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private sealed class Directory : IPrincipalDirectory
    {
        public Task<IReadOnlyList<Guid>> GetRoleHolderIdsAsync(string roleName, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Guid>>(roleName == "sales" ? [Ann, Bob, Ghost] : []);

        public Task<IReadOnlyList<PrincipalContact>> GetContactsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<PrincipalContact>>([.. ids.Where(static id => id != Ghost && id != Robot).Select(static id => new PrincipalContact(id, id == NoMail ? string.Empty : id.ToString("N")[..8] + "@example.test", null))]);
    }

    public sealed class Mailbox : IMailSender
    {
        public ConcurrentQueue<MailMessage> Sent { get; } = new();

        public Task<MailQueueResult> QueueAsync(MailMessage message, CancellationToken cancellationToken)
        {
            Sent.Enqueue(message);
            return Task.FromResult(MailQueueResult.Queued);
        }
    }

    private sealed class NoTransformation : Microsoft.AspNetCore.Authentication.IClaimsTransformation
    {
        public Task<System.Security.Claims.ClaimsPrincipal> TransformAsync(System.Security.Claims.ClaimsPrincipal principal) => Task.FromResult(principal);
    }

    public const string InboundUser = "sender";
    public const string InboundSecret = "inbound-secret-for-tests";

    private readonly string _files = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "crm-test-files-" + Guid.NewGuid().ToString("N"));
    private readonly string _keys = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "crm-test-keys-" + Guid.NewGuid().ToString("N"));

    private sealed class Registrations : Eolent.Kernel.AspNetCore.IIncomingWebhookRegistrations
    {
        public Task<Guid?> FindTenantAsync(string endpoint, string segment, CancellationToken cancellationToken)
            => Task.FromResult<Guid?>(segment == "alpha" ? ConformanceFixture.TenantA : null);
    }

    public Mailbox Mail { get; } = new();

    /// <summary>Sets the inbound endpoint's secret for the tenant, as an administrator would.</summary>
    public Task SetInboundSecretAsync() => InScopeAsync(async sp =>
    {
        await sp.GetRequiredService<Eolent.Kernel.Settings.ISettings>().SetAsync(CrmMailSettings.InboundSecret, Eolent.Kernel.Settings.SettingLevel.Tenant, InboundSecret, new Eolent.Kernel.Settings.SettingContext(ConformanceFixture.TenantA));
        return 0;
    });

    /// <summary>Sets the secret of the capture endpoint for the tenant.</summary>
    public Task SetCaptureSecretAsync() => InScopeAsync(async sp =>
    {
        await sp.GetRequiredService<Eolent.Kernel.Settings.ISettings>().SetAsync(CrmCaptureSettings.Secret, Eolent.Kernel.Settings.SettingLevel.Tenant, InboundSecret, new Eolent.Kernel.Settings.SettingContext(ConformanceFixture.TenantA));
        return 0;
    });

    /// <summary>Switches the tenant setting that makes a signal about an unknown address create a lead.</summary>
    public Task SetCreateLeadForUnknownAsync(bool value) => InScopeAsync(async sp =>
    {
        await sp.GetRequiredService<Eolent.Kernel.Settings.ISettings>().SetAsync(CrmSignalSettings.CreateLeadForUnknown, Eolent.Kernel.Settings.SettingLevel.Tenant, value, new Eolent.Kernel.Settings.SettingContext(ConformanceFixture.TenantA));
        return 0;
    });

    /// <summary>Whether a message that is not one-to-one may go to the address, and the reason when not.</summary>
    public Task<(bool Allowed, string? Reason)> CanSendBulkAsync(string address, string purpose) => InScopeAsync(async sp =>
    {
        var verdict = await sp.GetRequiredService<ConsentService>().CanSendBulkAsync(address, purpose, CancellationToken.None);
        return (verdict.Allowed, verdict.Reason);
    });

    /// <summary>Stores a score entry for a target such as <c>person:&lt;id&gt;</c>, as a score rule would.</summary>
    public Task AddScoreEntryAsync(string targetKey, int points, DateTimeOffset? expiresAt) => InScopeAsync(async sp =>
    {
        sp.GetRequiredService<IRuleStore>().Add(new Eolent.Crm.Domain.ScoreEntry { Id = Guid.NewGuid(), TargetKey = targetKey, RuleId = Guid.NewGuid(), Points = points, TriggerKey = "test", CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = expiresAt });
        await sp.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None);
        return 0;
    });

    /// <summary>Suppresses and unsubscribes an address again; whether either wrote a new suppression.</summary>
    public Task<bool> SuppressAgainAsync(string address) => InScopeAsync(async sp =>
    {
        var consent = sp.GetRequiredService<ConsentService>();
        var created = (await consent.SuppressAsync(address, "manual", CancellationToken.None)).Created;
        await consent.UnsubscribeAsync(address.ToLowerInvariant(), CancellationToken.None);
        return created;
    });

    /// <summary>A client with no credentials, as the mail provider's.</summary>
    public HttpClient Anonymous() => _app.GetTestClient();

    public CrmHost(Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddEolent(modules => modules
            .AddModule(new Eolent.Audit.Api.AuditModule())
            .AddModule(new Eolent.Identity.Api.IdentityModule())
            .AddModule(new Eolent.Settings.Api.SettingsModule())
            .AddModule(new Eolent.Jobs.Api.JobsModule())
            .AddModule(new Eolent.Files.Api.FilesModule(new Eolent.Files.Application.FilesOptions { Folder = _files }))
            .AddModule(new Eolent.Parties.Api.PartiesModule())
            .AddModule(new CrmModule()));
        builder.Services.AddEolentTenancy();
        builder.Services.AddSingleton<ITenantDirectory>(new Tenants());
        builder.Services.AddEolentAuthorization();
        var grants = new InMemoryGrantStore();
        grants.Set(Ann, ConformanceFixture.TenantA, false, "Crm.Profiles", "Crm.Profiles.Read", "Crm.Profiles.Update", "Crm.Leads", "Crm.Leads.Read", "Crm.Leads.Create", "Crm.Leads.Update", "Crm.Leads.Convert", "Crm.Leads.Merge", "Crm.Leads.Import", "Crm.Reports", "Crm.Reports.Read", "Crm.Signals", "Crm.Signals.Record", "Crm.Signals.Read", "Crm.Rules", "Crm.Rules.Manage", "Crm.Erase", "Crm.Consent", "Crm.Consent.Read", "Crm.Consent.Manage", "Crm.Options", "Crm.Options.Manage", "Crm.Opportunities", "Crm.Opportunities.Read", "Crm.Opportunities.Create", "Crm.Opportunities.Update", "Crm.Opportunities.Reopen", "Crm.Pipelines", "Crm.Pipelines.Manage", "Crm.Activities", "Crm.Activities.Read", "Crm.Activities.Create", "Crm.Activities.Update", "Crm.Activities.Delete", "Crm.Email", "Crm.Email.Send", "Crm.Email.Read", "Crm.Email.Templates", "Crm.Email.Templates.Manage", "Crm.Mailboxes", "Crm.Mailboxes.Manage");
        grants.Set(Ann, ConformanceFixture.TenantB, false, "Crm.Profiles", "Crm.Profiles.Read", "Crm.Profiles.Update", "Crm.Leads", "Crm.Leads.Read", "Crm.Leads.Create", "Crm.Leads.Update", "Crm.Leads.Convert", "Crm.Leads.Merge", "Crm.Leads.Import", "Crm.Reports", "Crm.Reports.Read", "Crm.Signals", "Crm.Signals.Record", "Crm.Signals.Read", "Crm.Rules", "Crm.Rules.Manage", "Crm.Erase", "Crm.Consent", "Crm.Consent.Read", "Crm.Consent.Manage", "Crm.Options", "Crm.Options.Manage", "Crm.Opportunities", "Crm.Opportunities.Read", "Crm.Opportunities.Create", "Crm.Opportunities.Update", "Crm.Opportunities.Reopen", "Crm.Pipelines", "Crm.Pipelines.Manage", "Crm.Activities", "Crm.Activities.Read", "Crm.Activities.Create", "Crm.Activities.Update", "Crm.Activities.Delete", "Crm.Email", "Crm.Email.Send", "Crm.Email.Read", "Crm.Email.Templates", "Crm.Email.Templates.Manage", "Crm.Mailboxes", "Crm.Mailboxes.Manage");
        grants.Set(Bob, ConformanceFixture.TenantA, false, "Crm.Profiles", "Crm.Profiles.Read", "Crm.Leads", "Crm.Leads.Read", "Crm.Opportunities", "Crm.Opportunities.Read", "Crm.Opportunities.Create", "Crm.Opportunities.Update", "Crm.Activities", "Crm.Activities.Read", "Crm.Activities.Create", "Crm.Activities.Update", "Crm.Email", "Crm.Email.Send");
        grants.Set(Carol, ConformanceFixture.TenantA, false);
        grants.Set(Dan, ConformanceFixture.TenantA, false, "Crm.Activities", "Crm.Activities.Read", "Crm.Email", "Crm.Email.Read");
        grants.Set(OpportunitiesOnly, ConformanceFixture.TenantA, false, "Crm.Opportunities", "Crm.Opportunities.Read");
        grants.Set(Robot, ConformanceFixture.TenantA, false, "Crm.Leads", "Crm.Leads.Create", "Crm.Signals", "Crm.Signals.Record");
        builder.Services.AddSingleton<IGrantStore>(grants);
        builder.Services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
        builder.Services.AddEolentSettings();
        builder.Services.AddEolentDataProtection(new EolentDataProtectionOptions { ApplicationName = "crm-tests", KeysPath = _keys });
        builder.Services.AddSingleton<Eolent.Kernel.AspNetCore.IIncomingWebhookRegistrations>(new Registrations());
        builder.Services.AddEolentListQueries();
        var database = Guid.NewGuid().ToString();
        builder.Services.AddEolentData<Context>((_, options) => options.UseInMemoryDatabase(database));
        builder.Services.AddEolentAudit();
        builder.Services.AddSingleton<IPrincipalDirectory>(new Directory());
        builder.Services.AddSingleton<IMailSender>(Mail);
        builder.Services.AddSingleton<IMailboxReader>(Imap);
        configure?.Invoke(builder.Services);
        builder.Services.AddEolentTestAuthentication(_issuer);
        // The identity module maps tokens to principals in its database; here the principals are the test tokens themselves.
        builder.Services.Replace(ServiceDescriptor.Transient<Microsoft.AspNetCore.Authentication.IClaimsTransformation, NoTransformation>());
        _app = builder.Build();
        _app.UseEolentProblemDetails();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.UseEolentAuthenticationCheck();
        _app.UseEolentTenancy();
        _app.UseEolentAuthorization();
        _app.MapEolentCrm();
        _app.MapEolentCrmInboundMail(new NeutralInboundMailAdapter(), InboundUser);
        _app.MapEolentCrmUnsubscribe();
        _app.MapEolentCrmLeadCapture(InboundUser);
        _app.MapPost("/test/crm/log", async (HttpContext context, Eolent.Crm.Contracts.ICrm crm) =>
        {
            var body = await context.Request.ReadFromJsonAsync<JsonElement>();
            var id = await crm.LogActivityAsync(new Eolent.Crm.Contracts.CrmRecordRef(body.GetProperty("kind").GetString()!, body.GetProperty("id").GetGuid()), body.GetProperty("activityKind").GetString()!, body.GetProperty("subject").GetString()!, null, context.RequestAborted);
            return Results.Json(new { id });
        }).WithMetadata(new EolentTenancyAttribute(Eolent.Kernel.Manifests.Tenancy.TenantScoped)).RequirePermission("Crm.Activities.Create");
        _app.MapPost("/test/crm/render", async (HttpContext context, Eolent.Crm.Contracts.ICrm crm) =>
        {
            var body = await context.Request.ReadFromJsonAsync<JsonElement>();
            var fields = body.GetProperty("fields").EnumerateObject().ToDictionary(static p => p.Name, static p => p.Value.GetString()!);
            var rendered = await crm.ForModule(body.GetProperty("module").GetString()!).RenderTemplateAsync(body.GetProperty("templateId").GetGuid(), new Eolent.Crm.Contracts.CrmRecordRef(body.GetProperty("kind").GetString()!, body.GetProperty("id").GetGuid()), fields, context.RequestAborted);
            return Results.Json(new { rendered.Subject, rendered.Body, rendered.Language });
        }).WithMetadata(new EolentTenancyAttribute(Eolent.Kernel.Manifests.Tenancy.TenantScoped));
        _app.MapPost("/test/crm/contact", async (HttpContext context, Eolent.Crm.Contracts.ICrm crm) =>
        {
            var body = await context.Request.ReadFromJsonAsync<JsonElement>();
            var contact = await crm.ForModule(body.GetProperty("module").GetString()!).FindOrCreateContactByEmailAsync(body.GetProperty("email").GetString()!, body.TryGetProperty("displayName", out var name) ? name.GetString() : null, context.RequestAborted);
            return Results.Json(new { contact.Kind, contact.Id });
        }).WithMetadata(new EolentTenancyAttribute(Eolent.Kernel.Manifests.Tenancy.TenantScoped));
        _app.MapPost("/test/crm/contact/resolve", async (HttpContext context, Eolent.Crm.Contracts.ICrm crm) =>
        {
            var body = await context.Request.ReadFromJsonAsync<JsonElement>();
            var contact = await crm.ForModule(body.GetProperty("module").GetString()!).ResolveContactAsync(new Eolent.Crm.Contracts.CrmRecordRef(body.GetProperty("kind").GetString()!, body.GetProperty("id").GetGuid()), context.RequestAborted);
            return Results.Json(new { contact.Kind, contact.Id });
        }).WithMetadata(new EolentTenancyAttribute(Eolent.Kernel.Manifests.Tenancy.TenantScoped));
        _app.MapPost("/test/crm/timeline/append", async (HttpContext context, Eolent.Crm.Contracts.ICrm crm) =>
        {
            var body = await context.Request.ReadFromJsonAsync<JsonElement>();
            string? Text(string name) => body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var entry = new Eolent.Crm.Contracts.CrmTimelineAppend(Text("recordId")!, Text("eventId")!, Text("entryKind")!, Text("title")!, Text("link"), body.TryGetProperty("occurredAt", out var at) ? at.GetDateTimeOffset() : null);
            var id = await crm.ForModule(Text("module")!).AppendTimelineEntryAsync(new Eolent.Crm.Contracts.CrmRecordRef(Text("kind")!, body.GetProperty("id").GetGuid()), entry, context.RequestAborted);
            return Results.Json(new { id });
        }).WithMetadata(new EolentTenancyAttribute(Eolent.Kernel.Manifests.Tenancy.TenantScoped));
        _app.MapGet("/test/crm/profile", async (string kind, Guid id, Eolent.Crm.Contracts.ICrm crm, HttpContext context)
            => Results.Json(await crm.GetProfileAsync(kind, id, context.RequestAborted))).WithMetadata(new EolentTenancyAttribute(Eolent.Kernel.Manifests.Tenancy.TenantScoped)).RequirePermission("Crm.Profiles.Read");
        _app.MapGet("/test/crm/timeline", async (string kind, Guid id, int limit, Eolent.Crm.Contracts.ICrm crm, HttpContext context)
            => Results.Json(await crm.GetTimelineAsync(new Eolent.Crm.Contracts.CrmRecordRef(kind, id), limit, context.RequestAborted))).WithMetadata(new EolentTenancyAttribute(Eolent.Kernel.Manifests.Tenancy.TenantScoped)).RequirePermission("Crm.Activities.Read");
        // Only the operations of this module are described: the other modules are hosted for their services, not their endpoints.
        _app.MapEolentOpenApi(options =>
        {
            options.Title = "Eolent CRM";
            options.CheckManifests = false;
        });
        _app.StartAsync().GetAwaiter().GetResult();
    }

    /// <summary>Runs work with the services of the host in the test tenant, as a user would (for example to create Parties records).</summary>
    public async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
        await using var scope = _app.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    /// <summary>Prepares a template for a recipient as the system would (no caller: a webhook, a job or an event handler).</summary>
    public Task<Eolent.Crm.Contracts.CrmRenderedTemplate> RenderAsSystemAsync(string module, Guid templateId, string kind, Guid id, IReadOnlyDictionary<string, string> fields) => InScopeAsync(sp
        => sp.GetRequiredService<Eolent.Crm.Contracts.ICrm>().ForModule(module).RenderTemplateAsync(templateId, new Eolent.Crm.Contracts.CrmRecordRef(kind, id), fields, CancellationToken.None));

    public Task<Guid> CreateCompanyAsync(string name) => InScopeAsync(async sp => (await sp.GetRequiredService<Eolent.Parties.Contracts.IPartyWriter>().CreateCompanyAsync(Guid.NewGuid(), new Eolent.Parties.Contracts.NewCompany(name, "legalEntity"), CancellationToken.None)).Id);

    public Task<Guid> CreateCompanyAsync(string name, string registrationNumber, string country) => InScopeAsync(async sp => (await sp.GetRequiredService<Eolent.Parties.Contracts.IPartyWriter>().CreateCompanyAsync(Guid.NewGuid(), new Eolent.Parties.Contracts.NewCompany(name, "legalEntity", registrationNumber, null, country), CancellationToken.None)).Id);

    public Task<int> CountMembershipsAsync(Guid company, Guid person) => InScopeAsync(async sp => (await sp.GetRequiredService<Eolent.Parties.Contracts.IMembershipLookup>().GetForCompanyAsync(company, null, CancellationToken.None)).Count(m => m.PersonId == person));

    /// <summary>Stores a rule the API would refuse (hand-edited data), as a stored rule that can no longer be read.</summary>
    public Task AddBrokenRuleAsync(string kind, string condition, string action) => InScopeAsync(async sp =>
    {
        sp.GetRequiredService<IRuleStore>().Add(new Eolent.Crm.Domain.Rule { Id = Guid.NewGuid(), Kind = kind, Name = "broken", Condition = condition, Action = action, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        await sp.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None);
        return 0;
    });

    public Task<int> CountPeopleByEmailAsync(string email) => InScopeAsync(async sp => (await sp.GetRequiredService<Eolent.Parties.Contracts.IPersonLookup>().SearchAsync(email, 20, true, CancellationToken.None)).Count(p => string.Equals(p.Email, email, StringComparison.OrdinalIgnoreCase)));

    public Task<Guid> CreatePersonAsync(string first, string last, string? email = null) => InScopeAsync(async sp => (await sp.GetRequiredService<Eolent.Parties.Contracts.IPartyWriter>().CreatePersonAsync(Guid.NewGuid(), new Eolent.Parties.Contracts.NewPerson(first, last, null, email), CancellationToken.None)).Id);

    /// <summary>Stores a logged message (with an email activity linked to the leads) that two leads are on, as a mailbox import would.</summary>
    public Task<Guid> AddSharedMessageAsync(Guid leadA, string addressA, Guid leadB, string addressB) => InScopeAsync(async sp =>
    {
        var store = sp.GetRequiredService<IEmailStore>();
        var activities = sp.GetRequiredService<IActivityStore>();
        var thread = new Eolent.Crm.Domain.EmailThread { Id = Guid.NewGuid(), ThreadKey = "t-" + Guid.NewGuid().ToString("N") };
        store.Add(thread);
        var activity = new Eolent.Crm.Domain.Activity { Id = Guid.NewGuid(), Kind = "email", Subject = "Offer", SearchKey = "offer", Body = "Secret body", At = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        var messageId = Guid.NewGuid();
        var message = new Eolent.Crm.Domain.EmailMessage { Id = messageId, ThreadId = thread.Id, MessageId = "<" + Guid.NewGuid().ToString("N") + "@x>", Direction = "outbound", SentAt = DateTimeOffset.UtcNow, Subject = "Offer", BodyFileId = await sp.GetRequiredService<MailBodies>().StoreAsync(messageId, "Secret body", CancellationToken.None), AttachmentsJson = "[\"plan.pdf\"]", ParticipantCount = 2, ActivityId = activity.Id };
        activity.EmailMessageId = message.Id;
        store.Add(message);
        store.Add(new Eolent.Crm.Domain.EmailParticipant { Id = Guid.NewGuid(), MessageId = message.Id, Role = "to", Address = addressA, AddressKey = addressA, LeadId = leadA });
        store.Add(new Eolent.Crm.Domain.EmailParticipant { Id = Guid.NewGuid(), MessageId = message.Id, Role = "to", Address = addressB, AddressKey = addressB, LeadId = leadB });
        activities.Add(activity);
        foreach (var lead in new[] { leadA, leadB })
        {
            activities.Add(new Eolent.Crm.Domain.ActivityLink { Id = Guid.NewGuid(), ActivityId = activity.Id, RecordKind = "lead", RecordId = lead, RecordKey = "lead:" + lead.ToString("D") });
        }

        await sp.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None);
        return message.Id;
    });

    public Task<(string? Subject, string? Body, int Participants)> ReadMessageAsync(Guid id) => InScopeAsync(async sp =>
    {
        var store = sp.GetRequiredService<IEmailStore>();
        var message = await store.GetMessageAsync(id, CancellationToken.None);
        return (message?.Subject, message is null ? null : await sp.GetRequiredService<MailBodies>().ReadAsync(message, CancellationToken.None), (await store.GetParticipantsAsync(id, CancellationToken.None)).Count);
    });

    /// <summary>The id of the logged message with this raw Message-ID.</summary>
    public Task<Guid> MessageIdAsync(string rawMessageId) => InScopeAsync(async sp => (await sp.GetRequiredService<EolentDbContext>().Set<Eolent.Crm.Domain.EmailMessage>().AsNoTracking().SingleAsync(m => m.MessageId == rawMessageId)).Id);

    /// <summary>What the row of a message holds of its body: the legacy column and the file.</summary>
    public Task<(string? Column, Guid? FileId)> BodyOfRowAsync(Guid id) => InScopeAsync(async sp =>
    {
        var message = await sp.GetRequiredService<IEmailStore>().GetMessageAsync(id, CancellationToken.None);
        return (message!.Body, message.BodyFileId);
    });

    /// <summary>The files the files module holds for a message.</summary>
    public Task<int> BodyFileCountAsync(Guid id) => InScopeAsync(sp => sp.GetRequiredService<Eolent.Files.Contracts.IRecordFiles>().CountAsync(new Eolent.Files.Contracts.FileOwner(MailBodies.OwnerType, id), CancellationToken.None));

    /// <summary>Stores a message whose body is still in its row, as one logged before bodies went to files.</summary>
    public Task<Guid> AddLegacyMessageAsync(string body) => InScopeAsync(async sp =>
    {
        var store = sp.GetRequiredService<IEmailStore>();
        var thread = new Eolent.Crm.Domain.EmailThread { Id = Guid.NewGuid(), ThreadKey = "t-" + Guid.NewGuid().ToString("N") };
        store.Add(thread);
        var message = new Eolent.Crm.Domain.EmailMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, MessageId = "<" + Guid.NewGuid().ToString("N") + "@x>", Direction = "inbound", SentAt = DateTimeOffset.UtcNow, Subject = "Old", Body = body, ParticipantCount = 0, ReviewState = "pending" };
        store.Add(message);
        await sp.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None);
        return message.Id;
    });

    public Task<int> RunMoveBodiesAsync() => InScopeAsync(sp => sp.GetRequiredService<MailBodyMoveService>().RunAsync(TimeSpan.FromMinutes(1), CancellationToken.None));

    public Task<string?> ReadBodyAsync(Guid id) => InScopeAsync(async sp => await sp.GetRequiredService<MailBodies>().ReadAsync((await sp.GetRequiredService<IEmailStore>().GetMessageAsync(id, CancellationToken.None))!, CancellationToken.None));

    public Task<(string Subject, string? Body)> ReadActivityOfMessageAsync(Guid messageId) => InScopeAsync(async sp =>
    {
        var message = await sp.GetRequiredService<IEmailStore>().GetMessageAsync(messageId, CancellationToken.None);
        var activity = await sp.GetRequiredService<IActivityStore>().GetAsync(message!.ActivityId!.Value, CancellationToken.None);
        return (activity!.Subject, activity.Body);
    });

    /// <summary>Runs what the subscriber of <c>parties.person.erased</c> and <c>parties.company.erased</c> runs.</summary>
    /// <summary>Erases a company in Parties itself (as its erase endpoint does), without touching this module's rows.</summary>
    public Task ErasePartiesCompanyAsync(Guid id) => InScopeAsync(async sp =>
    {
        var company = await sp.GetRequiredService<Eolent.Parties.Application.ICompanyStore>().GetAsync(id, CancellationToken.None);
        await sp.GetRequiredService<Eolent.Parties.Application.ErasureService>().EraseCompanyAsync(company!, CancellationToken.None);
        await sp.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None);
        return 0;
    });

    public Task ErasePartyAsync(string kind, Guid id) => InScopeAsync(async sp =>
    {
        await sp.GetRequiredService<ErasureService>().ErasePartyAsync(kind, id, CancellationToken.None);
        return 0;
    });

    /// <summary>Sets the public address the unsubscribe links start with.</summary>
    public Task SetUnsubscribeBaseUrlAsync(string url) => InScopeAsync(async sp =>
    {
        await sp.GetRequiredService<Eolent.Kernel.Settings.ISettings>().SetAsync(CrmNurtureSettings.UnsubscribeBaseUrl, Eolent.Kernel.Settings.SettingLevel.Tenant, url, new Eolent.Kernel.Settings.SettingContext(ConformanceFixture.TenantA));
        return 0;
    });

    /// <summary>Runs the nurture job once and returns how many messages it sent.</summary>
    public Task<int> RunNurtureAsync() => InScopeAsync(sp => sp.GetRequiredService<NurtureService>().RunDueAsync(100, CancellationToken.None));

    /// <summary>The state and reason of every nurture step, oldest first.</summary>
    public Task<IReadOnlyList<(string State, string? Reason)>> NurtureStepsAsync() => InScopeAsync(async sp =>
        (IReadOnlyList<(string, string?)>)(await sp.GetRequiredService<EolentDbContext>().Set<Eolent.Crm.Domain.NurtureStep>().OrderBy(static x => x.CreatedAt).ToListAsync()).Select(static x => (x.State, x.Reason)).ToList());

    public Task<int> RunRemindersAsync() => InScopeAsync(sp => sp.GetRequiredService<ActivityService>().RunRemindersAsync(sp.GetRequiredService<IActivityReminders>(), 100, CancellationToken.None));

    /// <summary>Runs the reminders with a sender that throws on the second message and returns how many were reminded.</summary>
    public Task<int> RunFailingRemindersAsync() => InScopeAsync(sp => sp.GetRequiredService<ActivityService>().RunRemindersAsync(new FailingReminders(), 100, CancellationToken.None));

    private sealed class FailingReminders : IActivityReminders
    {
        private int _sent;

        public Task<bool> SendAsync(Eolent.Crm.Domain.Activity task, CancellationToken cancellationToken)
            => ++_sent == 2 ? throw new InvalidOperationException("mail failed") : Task.FromResult(true);
    }

    public Task<int> DueTaskCountAsync() => InScopeAsync(async sp => (await sp.GetRequiredService<IActivityStore>().GetDueTasksAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None)).Count);

    /// <summary>The next assignee of a module's pool; <paramref name="commit"/> false rolls the turn back by never saving it.</summary>
    public Task<Guid?> NextAssigneeAsync(string module, string pool, IReadOnlyCollection<Guid> candidates, bool commit = true) => InScopeAsync(async sp =>
    {
        var next = await sp.GetRequiredService<Eolent.Crm.Contracts.ICrm>().ForModule(module).NextAssigneeAsync(pool, candidates, CancellationToken.None);
        if (commit)
        {
            await sp.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        return next;
    });

    /// <summary>Several turns of a pool in one unit of work, saved once.</summary>
    public Task<IReadOnlyList<Guid?>> NextAssigneesInOneUnitAsync(string module, string pool, IReadOnlyCollection<Guid> candidates, int count) => InScopeAsync(async sp =>
    {
        var client = sp.GetRequiredService<Eolent.Crm.Contracts.ICrm>().ForModule(module);
        var turns = new List<Guid?>();
        for (var i = 0; i < count; i++)
        {
            turns.Add(await client.NextAssigneeAsync(pool, candidates, CancellationToken.None));
        }

        await sp.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None);
        return (IReadOnlyList<Guid?>)turns;
    });

    /// <summary>The tables the CRM's own entity types are mapped to.</summary>
    public Task<IReadOnlyList<string>> CrmTablesAsync() => InScopeAsync(sp => Task.FromResult((IReadOnlyList<string>)[.. sp.GetRequiredService<EolentDbContext>().Model.GetEntityTypes().Where(static t => t.ClrType.Namespace?.StartsWith("Eolent.Crm", StringComparison.Ordinal) == true).Select(static t => t.GetTableName() ?? string.Empty)]));

    public Eolent.Crm.Contracts.ICrmModuleClient ClientOf(string module)
    {
        using var scope = _app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<Eolent.Crm.Contracts.ICrm>().ForModule(module);
    }

    public Task<int> RunMailboxPollAsync() => InScopeAsync(sp => sp.GetRequiredService<MailboxPollService>().RunAsync(20, CancellationToken.None));

    public Task<(string Status, int Failures, long? LastUid, long? Validity)> MailboxStateAsync(Guid id, string folder) => InScopeAsync(async sp =>
    {
        var store = sp.GetRequiredService<IMailboxStore>();
        var mailbox = (await store.GetAsync(id, CancellationToken.None))!;
        var f = (await store.GetFoldersAsync(id, CancellationToken.None)).Single(x => x.Name == folder);
        return (mailbox.Status, mailbox.FailureCount, f.LastUid, f.UidValidity);
    });

    public Task<bool> MailboxExistsAsync(Guid id) => InScopeAsync(async sp => await sp.GetRequiredService<IMailboxStore>().GetAsync(id, CancellationToken.None) is not null);

    public Task<int> FolderCountAsync(Guid id) => InScopeAsync(async sp => (await sp.GetRequiredService<IMailboxStore>().GetFoldersAsync(id, CancellationToken.None)).Count);

    public Task<int> CountMailboxMessagesAsync(Guid id) => InScopeAsync(async sp => (await sp.GetRequiredService<IEmailStore>().GetTrackedMessagesOfMailboxAsync(id, 1000, CancellationToken.None)).Count);

    public Task<int> CountParticipantsAsync(Guid messageId) => InScopeAsync(async sp => (await sp.GetRequiredService<IEmailStore>().GetParticipantsAsync(messageId, CancellationToken.None)).Count);

    public Task<bool> MessageExistsAsync(string messageId) => InScopeAsync(sp => sp.GetRequiredService<IEmailStore>().MessageExistsAsync(messageId, CancellationToken.None));

    public Task<Guid?> MessageIdOfAsync(Guid mailboxId) => InScopeAsync(async sp => (await sp.GetRequiredService<IEmailStore>().GetTrackedMessagesOfMailboxAsync(mailboxId, 1000, CancellationToken.None)).Select(static m => (Guid?)m.Id).FirstOrDefault());

    public Task<string> StoredPasswordAsync(Guid id) => InScopeAsync(async sp => (await sp.GetRequiredService<IMailboxStore>().GetAsync(id, CancellationToken.None))!.ProtectedPassword);

    /// <summary>Every message the outbox holds (events and audit entries) as JSON text.</summary>
    public Task<IReadOnlyList<(string Type, string Json)>> OutboxAsync() => InScopeAsync(async sp =>
    {
        var due = await sp.GetRequiredService<Eolent.Kernel.Outbox.IOutboxStore>().GetDueAsync(5000, DateTimeOffset.UtcNow.AddDays(1), CancellationToken.None);
        return (IReadOnlyList<(string, string)>)[.. due.Select(static m => (m.Type, m.Json))];
    });

    public Task ReceiveAsync(Eolent.Kernel.Mail.InboundMailMessage message) => InScopeAsync(async sp =>
    {
        await sp.GetRequiredService<Eolent.Kernel.Mail.IInboundMailHandler>().HandleAsync(message, CancellationToken.None);
        await sp.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None);
        return 0;
    });

    public Task<int> FindThreadSizeAsync(string messageId) => InScopeAsync(async sp =>
    {
        var store = sp.GetRequiredService<IEmailStore>();
        var thread = await store.FindThreadAsync([messageId], CancellationToken.None);
        return (await store.GetThreadAsync(thread!.Value, CancellationToken.None)).Count;
    });

    public Task<bool> ThreadKeyExistsAsync(string key) => InScopeAsync(sp => sp.GetRequiredService<IEmailStore>().ThreadKeyExistsAsync(key, CancellationToken.None));

    public Task<int> PurgeUnmatchedAsync() => InScopeAsync(sp => sp.GetRequiredService<MailReviewService>().PurgeAsync(100, CancellationToken.None));

    /// <summary>A client of the other tenant, with the same rights as Ann has in the first.</summary>
    public HttpClient ClientOfTenantB()
    {
        var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.Issue(new TestPrincipal("tenantB", Ann, ConformanceFixture.TenantB)));
        return client;
    }

    public HttpClient Client(Guid subject, Guid? onBehalfOf = null)
    {
        var client = _app.GetTestClient();
        var principal = onBehalfOf is { } user
            ? new TestPrincipal("test", subject, ConformanceFixture.TenantA, user)
            : new TestPrincipal("test", subject, ConformanceFixture.TenantA);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.Issue(principal));
        return client;
    }

    public static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _issuer.Dispose();
        if (System.IO.Directory.Exists(_keys))
        {
            System.IO.Directory.Delete(_keys, recursive: true);
        }

        if (System.IO.Directory.Exists(_files))
        {
            System.IO.Directory.Delete(_files, recursive: true);
        }
    }
}

/// <summary>An IMAP server of the tests (the port the mailbox job reads through): folders of numbered messages. It can only be read.</summary>
public sealed class FakeImap : IMailboxReader
{
    private readonly Dictionary<string, (long Validity, List<(long Uid, Eolent.Kernel.Mail.InboundMailMessage? Message)> Messages)> _folders = [];
    private long _next = 1;

    /// <summary>When set, every read fails as a broken connection would.</summary>
    public bool Fail { get; set; }

    /// <summary>The password of the last read; the tests compare it with the one they registered.</summary>
    public string? LastPassword { get; private set; }

    /// <summary>The server and the folder of every read.</summary>
    public List<(string Host, int Port, string User, string Folder)> Reads { get; } = [];

    public void AddFolder(string name, long validity = 1) => _folders[name] = (validity, []);

    public long Add(string folder, Eolent.Kernel.Mail.InboundMailMessage? message)
    {
        var uid = _next++;
        _folders[folder].Messages.Add((uid, message));
        return uid;
    }

    public void ChangeValidity(string folder, long validity) => _folders[folder] = (validity, _folders[folder].Messages);

    public Task<MailboxRead> ReadAsync(MailboxConnection connection, string folder, long? knownUidValidity, long? afterUid, int max, CancellationToken cancellationToken)
    {
        Reads.Add((connection.Host, connection.Port, connection.UserName, folder));
        LastPassword = connection.Password;
        if (Fail)
        {
            throw new System.IO.IOException("The server is down.");
        }

        var (validity, messages) = _folders[folder];
        var end = messages.Count == 0 ? 0 : messages.Max(static m => m.Uid);
        if (knownUidValidity != validity || afterUid is null)
        {
            return Task.FromResult(new MailboxRead(validity, end, Reset: true, [], More: false));
        }

        var found = messages.Where(m => m.Uid > afterUid.Value).OrderBy(static m => m.Uid).ToList();
        var items = found.Take(max).Select(static m => new MailboxItem(m.Uid, m.Message)).ToList();
        return Task.FromResult(new MailboxRead(validity, items.Count > 0 ? items[^1].Uid : afterUid.Value, Reset: false, items, found.Count > max));
    }
}
