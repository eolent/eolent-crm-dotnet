using System;
using System.Collections.Generic;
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
    // Every setup call must succeed: a failed call would leave a test checking less than it claims.
    private static async Task<JsonElement> PostAsync(HttpClient client, string url, object? body, System.Net.HttpStatusCode expected = System.Net.HttpStatusCode.Created)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(JsonSerializer.Serialize(body ?? new { }), Encoding.UTF8, "application/json") };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{url}: expected {expected} but got {response.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private sealed record Entry(string Module, string ResourceType, string? ResourceId, string Kind, string? Action, string? ActorId, string Raw);

    // The audit entries written so far. The use cases commit before they answer, so they are there when the call returns; the bounded wait only guards a slow store.
    private static async Task<List<Entry>> EntriesAsync(CrmHost host, int atLeast)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (true)
        {
            var raws = await host.InScopeAsync(async sp =>
            {
                var due = await sp.GetRequiredService<IOutboxStore>().GetDueAsync(5000, DateTimeOffset.UtcNow.AddDays(1), CancellationToken.None);
                return due.Where(static m => m.Type == "audit.entry.recorded").Select(static m => m.Json).ToList();
            });
            var entries = raws.Select(static raw =>
            {
                var root = JsonDocument.Parse(raw).RootElement;
                var data = root.TryGetProperty("data", out var inner) ? inner : root;
                var resource = data.GetProperty("resource");
                var type = resource.GetProperty("type").GetString()!;
                var dot = type.IndexOf('.', StringComparison.Ordinal);
                return new Entry(
                    type[..dot],
                    type[(dot + 1)..],
                    resource.TryGetProperty("id", out var id) ? id.GetString() : null,
                    data.GetProperty("kind").GetString()!,
                    data.TryGetProperty("action", out var action) ? action.GetString() : null,
                    data.TryGetProperty("actor", out var actorObject) && actorObject.ValueKind == JsonValueKind.Object && actorObject.TryGetProperty("id", out var actor) ? actor.GetString() : null,
                    raw);
            }).ToList();
            if (entries.Count >= atLeast || DateTimeOffset.UtcNow > deadline)
            {
                return entries;
            }

            await Task.Delay(100);
        }
    }

    [Fact]
    [Trait("requirement", "AU1")]
    public async Task Changes_of_leads_profiles_tags_consent_suppression_and_erasure_are_audit_entries_without_addresses_or_text()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var person = await host.CreatePersonAsync("Eve", "Adams", "eve@example.test");
        var ok = System.Net.HttpStatusCode.OK;
        var lead = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Zelda Quux", email = "zelda@secret.test", note = "very private note" })).GetProperty("id").GetGuid();
        await PostAsync(ann, $"/api/v1/crm/profiles/person/{person}/actions/set-owner", new { ownerId = CrmHost.Bob }, ok);
        await PostAsync(ann, $"/api/v1/crm/tags/lead/{lead}", new { label = "vip" }, ok);
        await PostAsync(ann, "/api/v1/crm/consent", new { address = "zelda@secret.test", purpose = "newsletter" });
        await PostAsync(ann, "/api/v1/crm/suppressions", new { address = "zelda@secret.test", reason = "manual" });
        await PostAsync(ann, $"/api/v1/crm/leads/{lead}/actions/erase", null, System.Net.HttpStatusCode.NoContent);

        var entries = await EntriesAsync(host, 6);
        Assert.NotEmpty(entries);
        var all = string.Join('\n', entries.Select(static e => e.Raw));

        // No address, name or note ever reaches an audit entry (PRD AU1, E5).
        Assert.DoesNotContain("zelda@secret.test", all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("very private note", all, StringComparison.Ordinal);
        Assert.DoesNotContain("Zelda", all, StringComparison.Ordinal);

        // Each kind of change is there, of the module's own entity, by the person who made it.
        foreach (var (entity, id) in new (string, string?)[] { ("Lead", lead.ToString()), ("CrmProfile", null), ("Tag", null), ("ConsentRecord", null), ("Suppression", null) })
        {
            var mine = entries.Where(e => e.Module == "Crm" && e.ResourceType == entity && (id is null || string.Equals(e.ResourceId, id, StringComparison.OrdinalIgnoreCase))).ToList();
            Assert.True(mine.Count > 0, $"no audit entry for Crm.{entity}");
            Assert.All(mine, e => Assert.Equal(CrmHost.Ann.ToString(), e.ActorId, ignoreCase: true));
        }

        Assert.Contains(entries, e => e.Module == "Crm" && e.ResourceType == "Lead" && e.Action == "erase" && string.Equals(e.ResourceId, lead.ToString(), StringComparison.OrdinalIgnoreCase) && string.Equals(e.ActorId, CrmHost.Ann.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => e.Module == "Crm" && e.ResourceType == "CrmProfile" && e.Action == "set-owner" && string.Equals(e.ActorId, CrmHost.Ann.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => e.Module == "Crm" && e.ResourceType == "Tag" && e.Action == "add" && string.Equals(e.ResourceId, lead.ToString(), StringComparison.OrdinalIgnoreCase) && string.Equals(e.ActorId, CrmHost.Ann.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => e.Module == "Crm" && e.ResourceType == "ConsentRecord" && string.Equals(e.ActorId, CrmHost.Ann.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => e.Module == "Crm" && e.ResourceType == "Suppression" && string.Equals(e.ActorId, CrmHost.Ann.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.All(entries.Where(static e => e.Module == "Crm"), e => Assert.True(e.ActorId is not null, e.Raw));
    }

    [Fact]
    [Trait("requirement", "I3")]
    public async Task The_list_endpoints_answer_with_the_callers_own_permission_and_tenant()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var carol = host.Client(CrmHost.Carol);
        var other = host.ClientOfTenantB();
        var company = await host.CreateCompanyAsync("Acme");
        var lead = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve Adams", email = "eve@example.test" })).GetProperty("id").GetGuid();
        var deal = (await PostAsync(ann, "/api/v1/crm/opportunities", new { name = "Deal", companyId = company })).GetProperty("id").GetGuid();
        var activity = (await PostAsync(ann, "/api/v1/crm/activities", new { kind = "note", subject = "Hello", links = new[] { new { kind = "lead", recordId = lead } } })).GetProperty("id").GetGuid();

        foreach (var (url, id) in new[] { ("/api/v1/crm/leads", lead), ("/api/v1/crm/opportunities", deal), ("/api/v1/crm/activities", activity) })
        {
            // The caller with the permission sees the row, the one without is refused, and the other tenant never sees it.
            var mine = await ann.GetAsync(url);
            Assert.Equal(System.Net.HttpStatusCode.OK, mine.StatusCode);
            Assert.Contains((await CrmHost.ReadAsync(mine)).GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetGuid() == id);
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await carol.GetAsync(url)).StatusCode);
            var theirs = await other.GetAsync(url);
            Assert.Equal(System.Net.HttpStatusCode.OK, theirs.StatusCode);
            Assert.DoesNotContain((await CrmHost.ReadAsync(theirs)).GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetGuid() == id);
        }
    }
}
