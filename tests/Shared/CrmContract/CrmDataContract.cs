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
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Modules;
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

    private sealed class Callers : ICallerAccessor
    {
        public Caller? Current { get; } = new Caller(PrincipalKind.User, Ann, TenantA);
    }

    private ServiceProvider NewHost()
    {
        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ITenantDirectory, ActiveTenants>();
        services.AddEolent(m => m.AddModule(new Eolent.Audit.Api.AuditModule()).AddModule(new Eolent.Identity.Api.IdentityModule()).AddModule(new Eolent.Settings.Api.SettingsModule()).AddModule(new CrmModule()));
        services.AddEolentTenancy();
        services.AddEolentAuthorization();
        services.AddEolentData<Context>((_, options) => UseProvider(options, database));
        services.AddEolentAudit();
        services.AddEolentSettings();
        services.AddSingleton<IPrincipalDirectory>(new Directory());
        services.AddSingleton<ICallerAccessor>(new Callers());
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

        // The first use installs the tenant's default lists; a race on that moment is answered 409 (repeat), so the lists are installed first.
        await InScopeAsync(host, s => s.CreateAsync(new NewLead("Warm", "warm@example.test"), CancellationToken.None));
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            try
            {
                return (await InScopeAsync(host, s => s.CreateAsync(new NewLead("Race", "Race@Example.test"), CancellationToken.None))).Id;
            }
            catch (EolentException e)
            {
                Assert.True(e.Code == CrmErrors.LeadDuplicate, e.Code + " " + e.Message + " " + e.InnerException?.Message);
                return Guid.Empty;
            }
        }));
        Assert.Single(results, static id => id != Guid.Empty);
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
}
