using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Outbox;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Crm.Tests;

/// <summary>Audit of the module's changes (PRD AU1, E5).</summary>
public sealed class AuditTests
{
    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object? body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(JsonSerializer.Serialize(body ?? new { }), Encoding.UTF8, "application/json") };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await client.SendAsync(request);
    }

    [Fact]
    [Trait("requirement", "AU1")]
    public async Task Changes_of_leads_profiles_tags_consent_suppression_and_erasure_are_audit_entries_without_addresses_or_text()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var person = await host.CreatePersonAsync("Eve", "Adams", "eve@example.test");
        var lead = JsonDocument.Parse(await (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Zelda Quux", email = "zelda@secret.test", note = "very private note" })).Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        await PostAsync(ann, $"/api/v1/crm/profiles/person/{person}/actions/set-owner", new { ownerId = CrmHost.Bob });
        await PostAsync(ann, $"/api/v1/crm/tags/lead/{lead}", new { label = "vip" });
        await PostAsync(ann, "/api/v1/crm/consent", new { address = "zelda@secret.test", purpose = "newsletter" });
        await PostAsync(ann, "/api/v1/crm/suppressions", new { address = "zelda@secret.test", reason = "manual" });
        await PostAsync(ann, $"/api/v1/crm/leads/{lead}/actions/erase", null);

        var entries = await host.InScopeAsync(async sp =>
        {
            var due = await sp.GetRequiredService<IOutboxStore>().GetDueAsync(5000, DateTimeOffset.UtcNow.AddDays(1), CancellationToken.None);
            return due.Where(static m => m.Type == "audit.entry.recorded").Select(static m => m.Json).ToList();
        });
        Assert.NotEmpty(entries);
        var all = string.Join('\n', entries);

        // No address, name or note ever reaches an audit entry (PRD AU1, E5).
        Assert.DoesNotContain("zelda@secret.test", all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("very private note", all, StringComparison.Ordinal);
        Assert.DoesNotContain("Zelda", all, StringComparison.Ordinal);

        // Each kind of change is there, with the person who made it.
        foreach (var needle in new[] { "Crm.Lead", "Crm.CrmProfile", "Crm.Tag", "Crm.ConsentRecord", "Crm.Suppression", "erase" })
        {
            Assert.Contains(needle, all, StringComparison.Ordinal);
        }

        Assert.Contains(CrmHost.Ann.ToString(), all, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("requirement", "I3")]
    public async Task The_lists_an_export_runs_answer_with_their_own_permission_and_tenant()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve Adams", email = "eve@example.test" });
        var carol = host.Client(CrmHost.Carol);
        var other = host.ClientOfTenantB();
        foreach (var url in new[] { "/api/v1/crm/leads", "/api/v1/crm/opportunities", "/api/v1/crm/activities" })
        {
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await carol.GetAsync(url)).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.OK, (await ann.GetAsync(url)).StatusCode);
            Assert.Empty((await CrmHost.ReadAsync(await other.GetAsync(url))).GetProperty("items").EnumerateArray());
        }
    }
}
