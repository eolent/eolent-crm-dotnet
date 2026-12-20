using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Api;
using Eolent.Crm.Application;
using Eolent.Crm.Contracts;
using Eolent.Crm.Domain;
using Eolent.Identity.Contracts;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Crm.DataContract;

/// <summary>What the database does for the CRM, run on each real provider: one open lead per address even when two requests race, and a lead that is no longer open frees its address.</summary>
public abstract class CrmDataContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000a1");
    private static readonly Guid Ann = Guid.Parse("a0000000-0000-4000-8000-000000000001");

    /// <summary>Configures the provider for the database called <paramref name="database"/>, creating the database and its schema when the provider needs it.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    private sealed class ActiveTenants : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(new(id, "t", TenantStatus.Active));

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult<TenantInfo?>(null);
    }

    private sealed class Directory : IPrincipalDirectory
    {
        public Task<IReadOnlyList<Guid>> GetRoleHolderIdsAsync(string roleName, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Guid>>([]);

        public Task<IReadOnlyList<PrincipalContact>> GetContactsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<PrincipalContact>>([.. ids.Select(static id => new PrincipalContact(id, "x@example.test", null))]);
    }

    private sealed class HostEnvironment : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "crm-contract";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private sealed class Callers : ICallerAccessor
    {
        public Caller? Current { get; } = new Caller(PrincipalKind.User, Ann, TenantA);
    }

    private Eolent.Crm.Tests.FakeImap Imap { get; } = new();

    private ServiceProvider NewHost(TimeProvider? time = null)
    {
        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ITenantDirectory, ActiveTenants>();
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostEnvironment>(new HostEnvironment());
        if (time is not null)
        {
            services.AddSingleton(time);
        }

        services.AddEolent(m => m.AddModule(new Eolent.Audit.Api.AuditModule()).AddModule(new Eolent.Identity.Api.IdentityModule()).AddModule(new Eolent.Settings.Api.SettingsModule()).AddModule(new Eolent.Jobs.Api.JobsModule()).AddModule(new Eolent.Files.Api.FilesModule(new Eolent.Files.Application.FilesOptions { Folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "crm-contract-files-" + Guid.NewGuid().ToString("N")) })).AddModule(new Eolent.Parties.Api.PartiesModule()).AddModule(new CrmModule()));
        services.AddEolentTenancy();
        services.AddEolentAuthorization();
        services.AddEolentData<Context>((_, options) => UseProvider(options, database));
        services.AddEolentAudit();
        services.AddEolentSettings();
        services.AddEolentDataProtection(new EolentDataProtectionOptions { ApplicationName = "crm-contract" });
        services.AddSingleton<IPrincipalDirectory>(new Directory());
        services.AddSingleton<ICallerAccessor>(new Callers());
        services.AddSingleton<IMailboxReader>(Imap);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<T> InScopeAsync<T>(ServiceProvider host, Func<LeadService, Task<T>> work)
    {
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<LeadService>());
    }

    [Fact]
    [Trait("requirement", "L4")]
    [Trait("requirement", "X4")]
    public async Task Two_requests_racing_for_one_address_create_one_lead_and_the_other_gets_the_duplicate_error()
    {
        await using var host = NewHost();

        // Nothing is installed beforehand: the racers also race on the first use of the tenant's default lists, and the repeat of a lost request settles both.
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            try
            {
                return (await InScopeAsync(host, s => s.CreateAsync(new NewLead("Race", "Race@Example.test"), CancellationToken.None))).Id;
            }
            catch (EolentException e)
            {
                Assert.Equal(CrmErrors.LeadDuplicate, e.Code);
                return (Guid)e.Arguments["existingId"]!;
            }
        }));

        // One lead won, and every loser was told the id of that lead.
        Assert.Single(results.Distinct());
        Assert.NotEqual(Guid.Empty, results[0]);
    }

    private sealed class MutableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    }

    [Fact]
    [Trait("requirement", "L1")]
    public async Task Paging_by_cursor_visits_every_lead_once_even_when_they_share_a_creation_time()
    {
        await using var host = NewHost(new FixedClock());
        var created = new List<Guid>();
        for (var i = 0; i < 8; i++)
        {
            created.Add((await InScopeAsync(host, s => s.CreateAsync(new NewLead("L" + i, null), CancellationToken.None))).Id);
        }

        // Every lead has the same creation time, so the position after a page is decided by the id alone; the database orders and compares it the same way in both the sort and the condition.
        var seen = new List<Guid>();
        LeadPosition? after = null;
        for (var guard = 0; guard < 10; guard++)
        {
            var page = await InScopeAsync(host, s => s.ListAsync(new LeadFilter(null, null, false, null, null), 3, after, CancellationToken.None));
            seen.AddRange(page.Items.Select(static l => l.Id));
            if (!page.HasMore)
            {
                break;
            }

            after = new LeadPosition(page.Items[^1].CreatedAt, page.Items[^1].Id);
        }

        Assert.Equal(8, seen.Count);
        Assert.Equal(created.Order(), seen.Order());
        Assert.Equal(8, seen.Distinct().Count());
    }

    [Fact]
    [Trait("requirement", "OL1")]
    public async Task First_reads_of_an_option_list_racing_install_the_defaults_once()
    {
        await using var host = NewHost();
        var counts = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            using var tenant = AmbientTenantContext.Use(TenantA);
            await using var scope = host.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<OptionService>().ListAsync(OptionKinds.LeadSource, true, CancellationToken.None)).Count;
        }));
        Assert.All(counts, static c => Assert.Equal(6, c));
    }

    [Fact]
    [Trait("requirement", "L4")]
    public async Task Many_leads_that_are_not_open_share_a_tenant_without_a_false_duplicate()
    {
        await using var host = NewHost();

        // Two disqualified leads and two without an address: none is open, so none holds an address, and none collides with another (a unique index that counted empty markers as equal would refuse the second).
        foreach (var email in new[] { "one@example.test", "two@example.test", null, null })
        {
            var lead = await InScopeAsync(host, s => s.CreateAsync(new NewLead("N", email), CancellationToken.None));
            if (email is not null)
            {
                await InScopeAsync(host, async s =>
                {
                    await s.SetStatusAsync(await s.GetRequiredAsync(lead.Id, CancellationToken.None), LeadStatuses.Disqualified, "not-a-fit", CancellationToken.None);
                    return 0;
                });
            }
        }

        var page = await InScopeAsync(host, s => s.ListAsync(new LeadFilter(null, null, false, null, null), 50, null, CancellationToken.None));
        Assert.Equal(4, page.Items.Count);
    }

    [Fact]
    [Trait("requirement", "L4")]
    [Trait("requirement", "L2")]
    public async Task A_disqualified_lead_frees_its_address_and_cannot_return_while_another_is_open()
    {
        await using var host = NewHost();
        var first = await InScopeAsync(host, s => s.CreateAsync(new NewLead("A", "same@example.test"), CancellationToken.None));
        await InScopeAsync(host, async s =>
        {
            var lead = await s.GetRequiredAsync(first.Id, CancellationToken.None);
            await s.SetStatusAsync(lead, LeadStatuses.Disqualified, "not-a-fit", CancellationToken.None);
            return 0;
        });
        var second = await InScopeAsync(host, s => s.CreateAsync(new NewLead("B", "SAME@example.test"), CancellationToken.None));
        var error = await Assert.ThrowsAsync<EolentException>(() => InScopeAsync(host, async s =>
        {
            var lead = await s.GetRequiredAsync(first.Id, CancellationToken.None);
            await s.SetStatusAsync(lead, LeadStatuses.Working, null, CancellationToken.None);
            return 0;
        }));
        Assert.Equal(CrmErrors.LeadDuplicate, error.Code);
        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    [Trait("requirement", "O1")]
    public async Task First_reads_of_the_pipelines_racing_install_the_default_pipeline_once()
    {
        await using var host = NewHost();
        var counts = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            using var tenant = AmbientTenantContext.Use(TenantA);
            await using var scope = host.CreateAsyncScope();
            var pipelines = await scope.ServiceProvider.GetRequiredService<PipelineService>().ListAsync(true, CancellationToken.None);
            return (pipelines.Count, pipelines[0].Stages.Count);
        }));
        Assert.All(counts, static c => Assert.Equal((1, 6), c));
    }

    [Fact]
    [Trait("requirement", "O1")]
    [Trait("requirement", "X4")]
    public async Task Two_pipelines_with_one_name_racing_leave_one_and_the_other_is_told_the_name_is_taken()
    {
        await using var host = NewHost();
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var tenant = AmbientTenantContext.Use(TenantA);
            await using var scope = host.CreateAsyncScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<PipelineService>().CreateAsync(new NewPipeline("Partners", [new NewStage("a", "open"), new NewStage("b", "won"), new NewStage("c", "lost")]), CancellationToken.None);
                return "created";
            }
            catch (EolentException e)
            {
                return e.Code;
            }
        }));
        Assert.Equal(1, outcomes.Count(static o => o == "created"));
        Assert.All(outcomes.Where(static o => o != "created"), static o => Assert.Equal(CrmErrors.PipelineNameTaken, o));
    }

    [Fact]
    [Trait("requirement", "O5")]
    public async Task Replacing_a_contact_with_the_same_person_and_a_new_role_edits_the_row()
    {
        await using var host = NewHost();
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var parties = scope.ServiceProvider.GetRequiredService<Eolent.Parties.Contracts.IPartyWriter>();
        var company = (await parties.CreateCompanyAsync(Guid.NewGuid(), new Eolent.Parties.Contracts.NewCompany("Acme", "legalEntity"), CancellationToken.None)).Id;
        var person = (await parties.CreatePersonAsync(Guid.NewGuid(), new Eolent.Parties.Contracts.NewPerson("Eve", "Adams"), CancellationToken.None)).Id;
        var service = scope.ServiceProvider.GetRequiredService<OpportunityService>();
        var view = await service.CreateAsync(new NewOpportunity("Deal", CompanyId: company, Contacts: [new ContactInput(person, "buyer")]), CancellationToken.None);
        await service.ReplaceContactsAsync(view.Opportunity, [new ContactInput(person, "sponsor")], CancellationToken.None);
        var after = await service.ViewAsync(await service.GetRequiredAsync(view.Opportunity.Id, CancellationToken.None), CancellationToken.None);
        Assert.Equal("sponsor", Assert.Single(after.Contacts).Role);
    }

    [Fact]
    [Trait("requirement", "A2")]
    [Trait("requirement", "A5")]
    public async Task Links_are_unique_per_activity_and_the_timeline_pages_through_equal_times()
    {
        await using var host = NewHost();
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var service = scope.ServiceProvider.GetRequiredService<ActivityService>();
        var at = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var link = new LinkInput("external", null, "orders", "Order", "7");
        for (var i = 0; i < 5; i++)
        {
            await service.CreateAsync(new NewActivity("note", "n" + i, OwnerId: owner, OccurredAt: at, Links: [link, link]), CancellationToken.None);
        }

        var seen = new HashSet<Guid>();
        ActivityPosition? after = null;
        while (true)
        {
            var page = await service.TimelineAsync("external:orders:Order:7", 2, after, CancellationToken.None);
            foreach (var item in page.Items)
            {
                Assert.True(seen.Add(item.Id));
            }

            if (!page.HasMore)
            {
                break;
            }

            after = new ActivityPosition(page.Items[^1].At, page.Items[^1].Id, page.Items[^1].Rank);
        }

        Assert.Equal(5, seen.Count);
    }

    [Fact]
    [Trait("requirement", "E3")]
    public async Task A_long_subject_and_a_long_message_id_are_logged_once_and_a_redelivery_changes_nothing()
    {
        await using var host = NewHost();
        var subject = new string('s', 480);
        var id = "<" + new string('i', 300) + "@x>";
        for (var i = 0; i < 2; i++)
        {
            using var tenant = AmbientTenantContext.Use(TenantA);
            await using var scope = host.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<Eolent.Kernel.Mail.IInboundMailHandler>().HandleAsync(
                new Eolent.Kernel.Mail.InboundMailMessage(id, new Eolent.Kernel.Mail.InboundMailAddress("who@example.test"), [new Eolent.Kernel.Mail.InboundMailAddress("log@example.test")], subject, DateTimeOffset.UtcNow, []),
                CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        using var check = AmbientTenantContext.Use(TenantA);
        await using var verify = host.CreateAsyncScope();
        var page = await verify.ServiceProvider.GetRequiredService<MailReviewService>().ListAsync(10, null, CancellationToken.None);
        Assert.Single(page.Items);
    }

    [Fact]
    [Trait("requirement", "L5")]
    public async Task Converting_a_lead_with_a_company_an_opportunity_and_a_colliding_activity_works_and_repeats()
    {
        await using var host = NewHost();
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var leadId = await sp.GetRequiredService<LeadService>().CreateLeadAsync(new NewLead("Eve Adams", "eve@example.test", CompanyName: "Acme"), CancellationToken.None);
        var existing = (await sp.GetRequiredService<Eolent.Parties.Contracts.IPartyWriter>().CreatePersonAsync(Guid.NewGuid(), new Eolent.Parties.Contracts.NewPerson("Eve", "Adams", null, "other@example.test"), CancellationToken.None)).Id;
        var activities = sp.GetRequiredService<ActivityService>();
        var activity = await activities.CreateAsync(new NewActivity("note", "Hello", Links: [new LinkInput(RecordKinds.Lead, leadId), new LinkInput(RecordKinds.Person, existing)]), CancellationToken.None);
        var leads = sp.GetRequiredService<LeadService>();
        var lead = await leads.GetRequiredAsync(leadId, CancellationToken.None);
        var conversion = sp.GetRequiredService<LeadConversionService>();
        var request = new ConvertLead(new ConvertPersonInput(existing), new ConvertCompanyInput(), new ConvertOpportunityInput(Value: 10, Currency: "EUR"));
        var converted = await conversion.ConvertAsync(lead, request, CancellationToken.None);
        Assert.Equal(LeadStatuses.Converted, converted.Status);
        Assert.Equal(existing, converted.ConvertedPersonId);
        Assert.NotNull(converted.ConvertedCompanyId);
        Assert.NotNull(converted.ConvertedOpportunityId);
        var links = await sp.GetRequiredService<IActivityStore>().GetLinksAsync(activity.Activity.Id, CancellationToken.None);
        Assert.Equal(RecordKinds.Key(RecordKinds.Person, existing, null, null, null), Assert.Single(links).RecordKey);
    }

    [Fact]
    [Trait("requirement", "S1")]
    public async Task A_signal_is_stored_once_per_kind_and_external_id_and_pages_by_time()
    {
        await using var host = NewHost();
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var leadId = await sp.GetRequiredService<LeadService>().CreateLeadAsync(new NewLead("Eve Adams", "eve@example.test"), CancellationToken.None);
        var signals = sp.GetRequiredService<SignalService>();
        var at = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var first = await signals.RecordAsync(new NewSignal("signed-up", "e1", at, LeadId: leadId), CancellationToken.None);
        var again = await signals.RecordAsync(new NewSignal("signed-up", "e1", at.AddDays(1), LeadId: leadId), CancellationToken.None);
        Assert.True(first.Created);
        Assert.False(again.Created);
        Assert.Equal(first.Signal.Id, again.Signal.Id);
        for (var i = 0; i < 3; i++)
        {
            await signals.RecordAsync(new NewSignal("first-deploy", "d" + i, at.AddHours(i), LeadId: leadId), CancellationToken.None);
        }

        var page = await signals.ListAsync(new SignalFilter(null, RecordKinds.Lead, leadId), 2, null, CancellationToken.None);
        Assert.True(page.HasMore);
        var next = await signals.ListAsync(new SignalFilter(null, RecordKinds.Lead, leadId), 2, new ActivityPosition(page.Items[^1].OccurredAt, page.Items[^1].Id), CancellationToken.None);
        Assert.Equal(2, next.Items.Count);
        Assert.Equal(4, page.Items.Concat(next.Items).Select(static s => s.Id).Distinct().Count());
    }

    [Fact]
    [Trait("requirement", "RL3")]
    public async Task A_score_adds_points_once_per_trigger_and_decayed_points_stop_counting()
    {
        var clock = new MutableClock();
        await using var host = NewHost(clock);
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var rule = await sp.GetRequiredService<RuleService>().CreateAsync(new NewRule("score", "Deployed", Condition: System.Text.Json.JsonDocument.Parse("{\"trigger\":\"signal\",\"signalKind\":\"first-deploy\"}").RootElement, Action: System.Text.Json.JsonDocument.Parse("{\"points\":7,\"decayDays\":1}").RootElement), CancellationToken.None);
        var leadId = await sp.GetRequiredService<LeadService>().CreateLeadAsync(new NewLead("Eve Adams", "eve@example.test"), CancellationToken.None);
        var signals = sp.GetRequiredService<SignalService>();
        await signals.RecordAsync(new NewSignal("first-deploy", "d1", LeadId: leadId), CancellationToken.None);
        await signals.RecordAsync(new NewSignal("first-deploy", "d1", LeadId: leadId), CancellationToken.None);
        var score = sp.GetRequiredService<ScoreService>();
        Assert.Equal(7, (await score.GetAsync(leadId, CancellationToken.None)).Score);
        Assert.Equal(rule.Id, Assert.Single((await score.GetAsync(leadId, CancellationToken.None)).Entries).RuleId);
        clock.Now = clock.Now.AddDays(2);
        Assert.Equal(1, await score.ExpireAsync(10, CancellationToken.None));
        Assert.Equal(0, (await score.GetAsync(leadId, CancellationToken.None)).Score);
        Assert.Equal(0, await score.ExpireAsync(10, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "C3")]
    public async Task A_message_that_is_not_one_to_one_needs_a_consent_in_force_and_no_suppression_and_an_address_is_suppressed_once()
    {
        await using var host = NewHost();
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var consent = scope.ServiceProvider.GetRequiredService<ConsentService>();
        Assert.Equal("noConsent", (await consent.CanSendBulkAsync("eve@example.test", "newsletter", CancellationToken.None)).Reason);
        await consent.RecordAsync(new NewConsent("eve@example.test", "newsletter"), CancellationToken.None);
        Assert.True((await consent.CanSendBulkAsync("EVE@example.test", "newsletter", CancellationToken.None)).Allowed);
        Assert.Equal("noConsent", (await consent.CanSendBulkAsync("eve@example.test", "sales", CancellationToken.None)).Reason);
        var first = await consent.SuppressAsync("eve@example.test", "complained", CancellationToken.None);
        var second = await consent.SuppressAsync("eve@example.test", "manual", CancellationToken.None);
        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Suppression.Id, second.Suppression.Id);
        Assert.Equal("suppressed", (await consent.CanSendBulkAsync("eve@example.test", "newsletter", CancellationToken.None)).Reason);
        await consent.UnsubscribeAsync("eve@example.test", CancellationToken.None);
        Assert.Single((await consent.ListSuppressionsAsync(null, 10, null, CancellationToken.None)).Items);
    }

    [Fact]
    [Trait("requirement", "D4")]
    public async Task Erasing_two_leads_that_share_a_message_removes_their_rows_and_then_the_text_and_frees_the_address()
    {
        await using var host = NewHost();
        using var tenant = AmbientTenantContext.Use(TenantA);
        Guid eve;
        Guid bob;
        Guid message;
        await using (var scope = host.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            var leads = sp.GetRequiredService<LeadService>();
            eve = await leads.CreateLeadAsync(new NewLead("Eve Adams", "eve@example.test"), CancellationToken.None);
            bob = await leads.CreateLeadAsync(new NewLead("Bob Brown", "bob@example.test"), CancellationToken.None);
            var mail = sp.GetRequiredService<IEmailStore>();
            var activities = sp.GetRequiredService<IActivityStore>();
            var now = DateTimeOffset.UtcNow;
            var thread = new EmailThread { Id = Guid.NewGuid(), ThreadKey = "t-" + Guid.NewGuid().ToString("N") };
            mail.Add(thread);
            var activity = new Activity { Id = Guid.NewGuid(), Kind = "email", Subject = "Offer", SearchKey = "offer", Body = "Secret", At = now, CreatedAt = now, UpdatedAt = now };
            var logged = new EmailMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, MessageId = "<" + Guid.NewGuid().ToString("N") + "@x>", Direction = "outbound", SentAt = now, Subject = "Offer", Body = "Secret", ParticipantCount = 2, ActivityId = activity.Id };
            activity.EmailMessageId = logged.Id;
            message = logged.Id;
            mail.Add(logged);
            mail.Add(new EmailParticipant { Id = Guid.NewGuid(), MessageId = message, Role = "to", Address = "eve@example.test", AddressKey = "eve@example.test", LeadId = eve });
            mail.Add(new EmailParticipant { Id = Guid.NewGuid(), MessageId = message, Role = "to", Address = "bob@example.test", AddressKey = "bob@example.test", LeadId = bob });
            activities.Add(activity);
            foreach (var lead in new[] { eve, bob })
            {
                activities.Add(new ActivityLink { Id = Guid.NewGuid(), ActivityId = activity.Id, RecordKind = RecordKinds.Lead, RecordId = lead, RecordKey = RecordKinds.Key(RecordKinds.Lead, lead, null, null, null) });
            }

            await sp.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        await Scoped(host, async s =>
        {
            await s.GetRequiredService<ErasureService>().EraseLeadAsync(eve, CancellationToken.None);
            return 0;
        });
        await Scoped(host, async s =>
        {
            var stored = await s.GetRequiredService<IEmailStore>().GetMessageAsync(message, CancellationToken.None);
            Assert.Equal("Secret", stored!.Body);
            Assert.Equal(1, stored.ParticipantCount);
            return 0;
        });
        await Scoped(host, async s =>
        {
            await s.GetRequiredService<ErasureService>().EraseLeadAsync(bob, CancellationToken.None);
            return 0;
        });
        await Scoped(host, async s =>
        {
            var email = s.GetRequiredService<IEmailStore>();
            var stored = await email.GetMessageAsync(message, CancellationToken.None);
            Assert.Null(stored!.Body);
            Assert.Null(stored.Subject);
            Assert.Empty(await email.GetParticipantsAsync(message, CancellationToken.None));
            Assert.Equal("[erased]", (await s.GetRequiredService<ILeadStore>().GetAsync(bob, CancellationToken.None))!.Name);
            return 0;
        });
        Assert.NotEqual(Guid.Empty, await Scoped(host, s => s.GetRequiredService<LeadService>().CreateLeadAsync(new NewLead("Eve Again", "eve@example.test"), CancellationToken.None)));
    }

    private static async Task<T> Scoped<T>(ServiceProvider host, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = host.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    [Fact]
    [Trait("requirement", "RL6")]
    public async Task A_nurture_step_exists_once_per_rule_and_recipient_and_only_due_pending_steps_are_listed()
    {
        await using var host = NewHost();
        using var tenant = AmbientTenantContext.Use(TenantA);
        var rule = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
        var due = Guid.NewGuid();
        var later = Guid.NewGuid();
        await using (var scope = host.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IRuleStore>();
            store.Add(new NurtureStep { Id = Guid.NewGuid(), RuleId = rule, TargetKey = "lead:" + due, LeadId = due, TriggerKey = "signal:1", DueAt = now.AddMinutes(-1), CreatedAt = now });
            store.Add(new NurtureStep { Id = Guid.NewGuid(), RuleId = rule, TargetKey = "lead:" + later, LeadId = later, TriggerKey = "signal:2", DueAt = now.AddDays(1), CreatedAt = now });
            store.Add(new NurtureStep { Id = Guid.NewGuid(), RuleId = rule, TargetKey = "lead:" + Guid.NewGuid(), TriggerKey = "signal:3", DueAt = now.AddDays(-1), CreatedAt = now, State = NurtureStates.Sent });
            await scope.ServiceProvider.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IRuleStore>();
            Assert.Equal(due, Assert.Single(await store.GetDueNurtureAsync(now, 10, CancellationToken.None)).LeadId);
            Assert.True(await store.NurtureStepExistsAsync(rule, "lead:" + later, CancellationToken.None));
            Assert.False(await store.NurtureStepExistsAsync(Guid.NewGuid(), "lead:" + later, CancellationToken.None));
            store.Add(new NurtureStep { Id = Guid.NewGuid(), RuleId = rule, TargetKey = "lead:" + later, LeadId = later, TriggerKey = "signal:9", DueAt = now, CreatedAt = now });
            await Assert.ThrowsAsync<Eolent.Kernel.Persistence.UniqueViolationException>(() => scope.ServiceProvider.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None));
        }
    }

    [Fact]
    [Trait("requirement", "RL3")]
    public async Task The_expiry_run_works_through_a_backlog_in_batches_and_never_looks_at_a_settled_lead_again()
    {
        var clock = new MutableClock();
        await using var host = NewHost(clock);
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        await sp.GetRequiredService<RuleService>().CreateAsync(new NewRule("score", "Deployed", Condition: System.Text.Json.JsonDocument.Parse("{\"trigger\":\"signal\",\"signalKind\":\"first-deploy\"}").RootElement, Action: System.Text.Json.JsonDocument.Parse("{\"points\":7,\"decayDays\":1}").RootElement), CancellationToken.None);
        var signals = sp.GetRequiredService<SignalService>();
        var leadIds = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var id = await sp.GetRequiredService<LeadService>().CreateLeadAsync(new NewLead("Eve Adams", "eve" + i + "@example.test"), CancellationToken.None);
            leadIds.Add(id);
            await signals.RecordAsync(new NewSignal("first-deploy", "d" + i, LeadId: id), CancellationToken.None);
        }

        clock.Now = clock.Now.AddDays(30);
        var score = sp.GetRequiredService<ScoreService>();
        await score.ExpireAsync(2, CancellationToken.None);
        await score.ExpireAsync(2, CancellationToken.None);
        foreach (var id in leadIds)
        {
            Assert.Equal(0, (await score.GetAsync(id, CancellationToken.None)).Score);
        }

        Assert.Equal(0, await score.ExpireAsync(2, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "S2")]
    public async Task A_timeline_with_signals_status_changes_and_activities_of_one_time_pages_exactly()
    {
        await using var host = NewHost(new FixedClock());
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var lead = await sp.GetRequiredService<LeadService>().CreateLeadAsync(new NewLead("Eve Adams", "eve@example.test"), CancellationToken.None);
        var signals = sp.GetRequiredService<SignalService>();
        for (var i = 0; i < 4; i++)
        {
            await signals.RecordAsync(new NewSignal("first-deploy", "t" + i, LeadId: lead, OccurredAt: new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero)), CancellationToken.None);
        }

        await sp.GetRequiredService<ActivityService>().CreateAsync(new NewActivity("note", "A note", Links: [new LinkInput("lead", lead)]), CancellationToken.None);
        await sp.GetRequiredService<LeadService>().SetStatusAsync((await sp.GetRequiredService<ILeadStore>().GetAsync(lead, CancellationToken.None))!, "working", null, CancellationToken.None);
        var seen = new List<Guid>();
        ActivityPosition? after = null;
        while (true)
        {
            var page = await sp.GetRequiredService<ActivityService>().TimelineAsync("lead:" + lead, 2, after, CancellationToken.None);
            seen.AddRange(page.Items.Select(static i => i.Id));
            if (!page.HasMore)
            {
                break;
            }

            var last = page.Items[^1];
            after = new ActivityPosition(last.At, last.Id, last.Rank);
        }

        Assert.Equal(seen.Count, seen.Distinct().Count());
        Assert.Equal(7, seen.Count);
    }

    [Fact]
    [Trait("requirement", "A4")]
    public async Task The_flagged_filter_and_the_next_steps_translate_on_the_database_and_agree_with_each_other()
    {
        await using var host = NewHost(new FixedClock());
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var now = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
        var company = (await sp.GetRequiredService<Eolent.Parties.Contracts.IPartyWriter>().CreateCompanyAsync(Guid.NewGuid(), new Eolent.Parties.Contracts.NewCompany("Acme", "legalEntity"), CancellationToken.None)).Id;
        var opportunities = sp.GetRequiredService<OpportunityService>();
        var activities = sp.GetRequiredService<ActivityService>();
        var owner = Guid.NewGuid();
        async Task<Opportunity> NewOpportunityAsync(string name) => (await opportunities.CreateAsync(new NewOpportunity(name, CompanyId: company), CancellationToken.None)).Opportunity;
        var planned = await NewOpportunityAsync("Planned");
        var overdue = await NewOpportunityAsync("Overdue");
        var meeting = await NewOpportunityAsync("Meeting");
        var bare = await NewOpportunityAsync("Bare");
        var closed = await NewOpportunityAsync("Closed");
        LinkInput[] On(Opportunity o) => [new LinkInput("opportunity", o.Id)];
        await activities.CreateAsync(new NewActivity("task", "Call", OwnerId: owner, DueAt: now.AddDays(2), Links: On(planned)), CancellationToken.None);
        await activities.CreateAsync(new NewActivity("task", "Late", OwnerId: owner, DueAt: now.AddDays(-2), Links: On(overdue)), CancellationToken.None);
        await activities.CreateAsync(new NewActivity("meeting", "Demo", OwnerId: owner, StartsAt: now.AddDays(3), EndsAt: now.AddDays(3).AddHours(1), Links: On(meeting)), CancellationToken.None);
        var pipelines = sp.GetRequiredService<IPipelineStore>();
        var lost = (await pipelines.GetStagesAsync(closed.PipelineId, CancellationToken.None)).First(static s => s.Kind == StageKinds.Lost);
        await opportunities.SetStageAsync(closed, lost.Id, "price", CancellationToken.None);

        var flagged = await opportunities.ListAsync(new OpportunityFilter(null, null, null, null, null, null, null, true, now), 50, null, CancellationToken.None);
        Assert.Equal(new[] { overdue.Id, bare.Id }.OrderBy(static g => g), flagged.Items.Select(static o => o.Id).OrderBy(static g => g));

        var keys = new[] { planned, overdue, meeting, bare, closed }.Select(static o => "opportunity:" + o.Id).ToList();
        var steps = await sp.GetRequiredService<IActivityStore>().GetNextStepsAsync(keys, now, CancellationToken.None);
        Assert.Equal(now.AddDays(2), steps["opportunity:" + planned.Id]);
        Assert.Equal(now.AddDays(3), steps["opportunity:" + meeting.Id]);
        Assert.Equal(2, steps.Count);
    }

    [Fact]
    [Trait("requirement", "P3")]
    [Trait("requirement", "P4")]
    public async Task Profiles_keep_every_stage_change_and_tags_are_unique_per_record_and_key_on_the_database()
    {
        await using var host = NewHost();
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var person = (await sp.GetRequiredService<Eolent.Parties.Contracts.IPartyWriter>().CreatePersonAsync(Guid.NewGuid(), new Eolent.Parties.Contracts.NewPerson("Eve", "Adams"), CancellationToken.None)).Id;
        var profiles = sp.GetRequiredService<ProfileService>();
        await profiles.SetStageAsync("person", person, "qualified", CancellationToken.None);
        await profiles.SetStageAsync("person", person, "qualified", CancellationToken.None);
        var view = await profiles.SetStageAsync("person", person, "customer", CancellationToken.None);
        Assert.Equal("customer", view.Profile!.LifecycleStage);
        Assert.Equal(2, (await profiles.GetChangesAsync("person", person, CancellationToken.None)).Count);

        var tags = sp.GetRequiredService<TagService>();
        await tags.AddAsync("person", person, "Café", CancellationToken.None);
        await tags.AddAsync("person", person, "CAFE", CancellationToken.None);
        await tags.AddAsync("person", person, "vip", CancellationToken.None);
        Assert.Equal(2, (await tags.GetAsync("person", person, CancellationToken.None)).Count);
        Assert.Equal(2, (await tags.ListAsync(CancellationToken.None)).Count);
        await tags.RemoveAsync("person", person, "vip", CancellationToken.None);
        Assert.Single(await tags.GetAsync("person", person, CancellationToken.None));

        await sp.GetRequiredService<ErasureService>().ErasePartyAsync("person", person, CancellationToken.None);
        Assert.Empty(await tags.GetAsync("person", person, CancellationToken.None));
        Assert.Empty(await profiles.GetChangesAsync("person", person, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "P1")]
    public async Task Two_first_changes_of_one_party_at_once_make_one_profile_and_both_succeed()
    {
        await using var host = NewHost();
        using var tenant = AmbientTenantContext.Use(TenantA);
        Guid person;
        await using (var scope = host.CreateAsyncScope())
        {
            person = (await scope.ServiceProvider.GetRequiredService<Eolent.Parties.Contracts.IPartyWriter>().CreatePersonAsync(Guid.NewGuid(), new Eolent.Parties.Contracts.NewPerson("Eve", "Adams"), CancellationToken.None)).Id;
        }

        async Task<string> SetAsync(string stage)
        {
            using var inner = AmbientTenantContext.Use(TenantA);
            await using var scope = host.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<ProfileService>().SetStageAsync("person", person, stage, CancellationToken.None)).Profile!.LifecycleStage!;
        }

        var results = await Task.WhenAll(SetAsync("qualified"), SetAsync("customer"), SetAsync("active"));
        Assert.Equal(3, results.Length);
        await using var check = host.CreateAsyncScope();
        Assert.Equal(3, (await check.ServiceProvider.GetRequiredService<ProfileService>().GetChangesAsync("person", person, CancellationToken.None)).Count);
    }

    [Fact]
    [Trait("requirement", "X1")]
    public async Task Two_changes_with_the_same_expected_version_let_one_through_and_refuse_the_other()
    {
        await using var host = NewHost();
        using var tenant = AmbientTenantContext.Use(TenantA);
        Guid person;
        await using (var scope = host.CreateAsyncScope())
        {
            person = (await scope.ServiceProvider.GetRequiredService<Eolent.Parties.Contracts.IPartyWriter>().CreatePersonAsync(Guid.NewGuid(), new Eolent.Parties.Contracts.NewPerson("Eve", "Adams"), CancellationToken.None)).Id;
            await scope.ServiceProvider.GetRequiredService<ProfileService>().SetStageAsync("person", person, "qualified", CancellationToken.None);
        }

        string version;
        await using (var scope = host.CreateAsyncScope())
        {
            version = (await scope.ServiceProvider.GetRequiredService<ProfileService>().GetAsync("person", person, CancellationToken.None)).Profile!.Version;
        }

        // Both callers saw the same version; the check runs inside the write, so the second one sees the first one's change.
        async Task<int> ChangeAsync(string stage)
        {
            using var inner = AmbientTenantContext.Use(TenantA);
            await using var scope = host.CreateAsyncScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<ProfileService>().SetStageAsync("person", person, stage, CancellationToken.None, current =>
                {
                    if (!string.Equals(current.Version, version, StringComparison.Ordinal))
                    {
                        throw Eolent.Kernel.Errors.EolentException.PreconditionFailed();
                    }
                });
                return 200;
            }
            catch (Eolent.Kernel.Errors.EolentException ex)
            {
                return ex.Status;
            }
        }

        var results = await Task.WhenAll(ChangeAsync("customer"), ChangeAsync("active"));
        Assert.Equal(1, results.Count(static r => r == 200));
        Assert.Equal(1, results.Count(static r => r == 412));
    }

    [Fact]
    [Trait("requirement", "I2")]
    public async Task A_merge_keeps_one_of_each_colliding_tag_and_score_entry_and_two_crossing_merges_let_one_win_on_the_database()
    {
        await using var host = NewHost();
        using var tenant = AmbientTenantContext.Use(TenantA);
        Guid a;
        Guid b;
        var rule = Guid.NewGuid();
        await using (var scope = host.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            a = await sp.GetRequiredService<LeadService>().CreateLeadAsync(new NewLead("Eve Adams", "eve@example.test"), CancellationToken.None);
            b = await sp.GetRequiredService<LeadService>().CreateLeadAsync(new NewLead("E. Adams", "eve2@example.test"), CancellationToken.None);
            var open = await sp.GetRequiredService<LeadService>().FindOpenByEmailKeysAsync(["eve@example.test", "eve2@example.test", "nobody@example.test"], CancellationToken.None);
            Assert.Equal(2, open.Count);
            Assert.Equal(a, open["eve@example.test"]);
            var tags = sp.GetRequiredService<TagService>();
            await tags.AddAsync("lead", a, "vip", CancellationToken.None);
            await tags.AddAsync("lead", b, "VIP", CancellationToken.None);
            await tags.AddAsync("lead", b, "partner", CancellationToken.None);
            var rules = sp.GetRequiredService<IRuleStore>();
            rules.Add(new Eolent.Crm.Domain.ScoreEntry { Id = Guid.NewGuid(), TargetKey = "lead:" + a, LeadId = a, RuleId = rule, TriggerKey = "t1", Points = 5, CreatedAt = DateTimeOffset.UtcNow });
            rules.Add(new Eolent.Crm.Domain.ScoreEntry { Id = Guid.NewGuid(), TargetKey = "lead:" + b, LeadId = b, RuleId = rule, TriggerKey = "t1", Points = 7, CreatedAt = DateTimeOffset.UtcNow });
            rules.Add(new Eolent.Crm.Domain.ScoreEntry { Id = Guid.NewGuid(), TargetKey = "lead:" + b, LeadId = b, RuleId = rule, TriggerKey = "t2", Points = 3, CreatedAt = DateTimeOffset.UtcNow });
            await sp.GetRequiredService<Eolent.Kernel.Persistence.IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        async Task<int> MergeAsync(Guid into, Guid from)
        {
            using var inner = AmbientTenantContext.Use(TenantA);
            await using var scope = host.CreateAsyncScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<LeadMergeService>().MergeAsync(into, from, CancellationToken.None);
                return 200;
            }
            catch (Eolent.Kernel.Errors.EolentException ex)
            {
                return ex.Status;
            }
        }

        var crossing = await Task.WhenAll(MergeAsync(a, b), MergeAsync(b, a));
        Assert.Equal(1, crossing.Count(static r => r == 200));
        Assert.Equal(1, crossing.Count(static r => r is 409 or 412));

        await using var check = host.CreateAsyncScope();
        var leads = check.ServiceProvider.GetRequiredService<LeadService>();
        var (first, second) = (await leads.GetRequiredAsync(a, CancellationToken.None), await leads.GetRequiredAsync(b, CancellationToken.None));
        var (survivor, merged) = first.Status == "merged" ? (second, first) : (first, second);
        Assert.Equal("merged", merged.Status);
        Assert.Equal(survivor.Id, merged.MergedIntoId);
        Assert.Equal(["partner", "vip"], (await check.ServiceProvider.GetRequiredService<TagService>().GetAsync("lead", survivor.Id, CancellationToken.None)).Select(static t => t.ToLowerInvariant()).Order(StringComparer.Ordinal));
        var entries = await check.ServiceProvider.GetRequiredService<IRuleStore>().GetEntriesAsync("lead:" + survivor.Id, CancellationToken.None);
        Assert.Equal(2, entries.Count);
        Assert.Equal(survivor.Id == a ? 8 : 10, survivor.Score);
    }

    [Fact]
    [Trait("requirement", "Q1")]
    [Trait("requirement", "Q6")]
    public async Task The_report_queries_translate_on_the_database_and_find_the_seeded_rows()
    {
        await using var host = NewHost();
        using var tenant = AmbientTenantContext.Use(TenantA);
        await using var scope = host.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var company = (await sp.GetRequiredService<Eolent.Parties.Contracts.IPartyWriter>().CreateCompanyAsync(Guid.NewGuid(), new Eolent.Parties.Contracts.NewCompany("Acme", "legalEntity"), CancellationToken.None)).Id;
        var deal = (await sp.GetRequiredService<OpportunityService>().CreateAsync(new NewOpportunity("Deal", CompanyId: company, Value: 100, Currency: "EUR"), CancellationToken.None)).Opportunity;
        await sp.GetRequiredService<ActivityService>().CreateAsync(new NewActivity("note", "Hello", Links: [new LinkInput("opportunity", deal.Id)]), CancellationToken.None);
        await sp.GetRequiredService<LeadService>().CreateLeadAsync(new NewLead("Eve Adams", "eve@example.test"), CancellationToken.None);
        var person = (await sp.GetRequiredService<Eolent.Parties.Contracts.IPartyWriter>().CreatePersonAsync(Guid.NewGuid(), new Eolent.Parties.Contracts.NewPerson("Eve", "Adams"), CancellationToken.None)).Id;
        await sp.GetRequiredService<ProfileService>().SetStageAsync("person", person, "qualified", CancellationToken.None);

        var reports = sp.GetRequiredService<ReportService>();
        var filter = new ReportFilter(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        Assert.Equal(1, (await reports.PipelineAsync(filter, CancellationToken.None)).Sum(static s => s.Count));
        Assert.Equal(1, (await reports.ConversionBySourceAsync(filter, CancellationToken.None)).Sum(static s => s.Leads));
        Assert.Equal(1, (await reports.SalesAsync(filter, CancellationToken.None)).Open);
        _ = await reports.ActivityAsync(filter, CancellationToken.None);
        var stale = await reports.StaleAsync(filter, CancellationToken.None);
        Assert.Equal(deal.Id, Assert.Single(stale.Items).Id);
        Assert.False(stale.Truncated);
        Assert.True(stale.Items[0].NoNextStep);
        Assert.False(stale.Items[0].NoRecentActivity);
        Assert.Equal(1, (await reports.FunnelAsync(filter, CancellationToken.None)).Stages.Single().Entered);
    }

    [Fact]
    [Trait("requirement", "E5")]
    public async Task A_body_logged_before_files_moves_out_of_its_row_into_a_file_of_the_message_on_the_database()
    {
        await using var host = NewHost();
        using var tenant = AmbientTenantContext.Use(TenantA);
        Guid id;
        await using (var scope = host.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IEmailStore>();
            var thread = new EmailThread { Id = Guid.NewGuid(), ThreadKey = "t-" + Guid.NewGuid().ToString("N") };
            store.Add(thread);
            var message = new EmailMessage { Id = Guid.NewGuid(), ThreadId = thread.Id, MessageId = "<old@x>", Direction = "inbound", SentAt = DateTimeOffset.UtcNow, Subject = "Old", Body = "Příliš žluťoučký kůň", ReviewState = "pending" };
            store.Add(message);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
            id = message.Id;
        }

        for (var round = 0; round < 2; round++)
        {
            await using var scope = host.CreateAsyncScope();
            Assert.Equal(round == 0 ? 1 : 0, await scope.ServiceProvider.GetRequiredService<MailBodyMoveService>().RunAsync(TimeSpan.FromMinutes(1), CancellationToken.None));
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var message = (await scope.ServiceProvider.GetRequiredService<IEmailStore>().GetMessageAsync(id, CancellationToken.None))!;
            Assert.Null(message.Body);
            Assert.NotNull(message.BodyFileId);
            Assert.Equal("Příliš žluťoučký kůň", await scope.ServiceProvider.GetRequiredService<MailBodies>().ReadAsync(message, CancellationToken.None));
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<Eolent.Files.Contracts.IRecordFiles>().CountAsync(new Eolent.Files.Contracts.FileOwner(MailBodies.OwnerType, id), CancellationToken.None));
        }
    }

    [Fact]
    [Trait("requirement", "E4")]
    [Trait("requirement", "D3")]
    public async Task Mailboxes_are_read_once_even_when_two_runs_race_and_a_removal_erases_everything_of_the_mailbox_on_the_database()
    {
        await using var host = NewHost();
        using var tenant = AmbientTenantContext.Use(TenantA);
        Imap.AddFolder("INBOX");
        Guid mailboxId;
        await using (var scope = host.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            await sp.GetRequiredService<LeadService>().CreateLeadAsync(new NewLead("Lena", "lena@example.test"), CancellationToken.None);
            mailboxId = (await sp.GetRequiredService<MailboxService>().CreateAsync(new NewMailbox("Sales", "imap.example.test", 993, "sales@example.test", "Pa55-word", null), CancellationToken.None)).Id;
        }

        async Task<int> RunAsync()
        {
            await using var scope = host.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<MailboxPollService>().RunAsync(20, CancellationToken.None);
        }

        await RunAsync();
        for (var i = 0; i < 5; i++)
        {
            Imap.Add("INBOX", new Eolent.Kernel.Mail.InboundMailMessage($"<m{i}@x>", new Eolent.Kernel.Mail.InboundMailAddress("lena@example.test"), [new Eolent.Kernel.Mail.InboundMailAddress("sales@example.test")], "Offer", DateTimeOffset.UtcNow, [], Text: "Body"));
        }

        // Two runs at once read the same five messages: each message is logged once, whichever run gets there first.
        await Task.WhenAll(RunAsync(), RunAsync());
        await using (var scope = host.CreateAsyncScope())
        {
            var emails = scope.ServiceProvider.GetRequiredService<IEmailStore>();
            var messages = await emails.GetTrackedMessagesOfMailboxAsync(mailboxId, 100, CancellationToken.None);
            Assert.Equal(5, messages.Count);
            Assert.Equal(5, messages.Select(static m => m.MessageId).Distinct().Count());
            Assert.All(messages, static m => Assert.NotNull(m.ActivityId));
            var folder = Assert.Single(await scope.ServiceProvider.GetRequiredService<IMailboxStore>().GetFoldersAsync(mailboxId, CancellationToken.None));
            Assert.Equal(5L, folder.LastUid);
        }

        await using (var scope = host.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<MailboxService>().RemoveAsync(mailboxId, CancellationToken.None);
        }

        await using (var scope = host.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            Assert.Empty(await sp.GetRequiredService<IEmailStore>().GetTrackedMessagesOfMailboxAsync(mailboxId, 100, CancellationToken.None));
            Assert.Null(await sp.GetRequiredService<IMailboxStore>().GetAsync(mailboxId, CancellationToken.None));
            Assert.Empty(await sp.GetRequiredService<IMailboxStore>().GetFoldersAsync(mailboxId, CancellationToken.None));
            Assert.False(await sp.GetRequiredService<IEmailStore>().MessageExistsAsync("<m0@x>", CancellationToken.None));
        }
    }

    [Fact]
    [Trait("requirement", "D3")]
    public async Task A_removal_and_a_poll_at_the_same_time_leave_no_message_that_carries_the_removed_mailboxs_id()
    {
        await using var host = NewHost();
        using var tenant = AmbientTenantContext.Use(TenantA);
        Imap.AddFolder("INBOX");
        for (var round = 0; round < 6; round++)
        {
            Guid mailboxId;
            await using (var scope = host.CreateAsyncScope())
            {
                mailboxId = (await scope.ServiceProvider.GetRequiredService<MailboxService>().CreateAsync(new NewMailbox("Box" + round, "imap" + round + ".example.test", 993, "u@example.test", "Pa55-word", null), CancellationToken.None)).Id;
            }

            async Task PollAsync()
            {
                await using var scope = host.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<MailboxPollService>().RunAsync(20, CancellationToken.None);
            }

            async Task RemoveAsync()
            {
                // A removal that lost against the job answers 503 and is repeated, as a client does.
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    await using var scope = host.CreateAsyncScope();
                    try
                    {
                        await scope.ServiceProvider.GetRequiredService<MailboxService>().RemoveAsync(mailboxId, CancellationToken.None);
                        return;
                    }
                    catch (EolentUnavailableException)
                    {
                    }
                    catch (EolentException)
                    {
                        // Not found: the mailbox is already gone.
                        return;
                    }
                }
            }

            await PollAsync();
            for (var i = 0; i < 30; i++)
            {
                Imap.Add("INBOX", new Eolent.Kernel.Mail.InboundMailMessage($"<r{round}-{i}@x>", new Eolent.Kernel.Mail.InboundMailAddress("someone@example.test"), [new Eolent.Kernel.Mail.InboundMailAddress("u@example.test")], "Hi", DateTimeOffset.UtcNow, [], Text: "Body"));
            }

            await Task.WhenAll(PollAsync(), RemoveAsync());
            await RemoveAsync();
            await using var check = host.CreateAsyncScope();
            Assert.Empty(await check.ServiceProvider.GetRequiredService<IEmailStore>().GetTrackedMessagesOfMailboxAsync(mailboxId, 1000, CancellationToken.None));
            Assert.Null(await check.ServiceProvider.GetRequiredService<IMailboxStore>().GetAsync(mailboxId, CancellationToken.None));
        }
    }
}
