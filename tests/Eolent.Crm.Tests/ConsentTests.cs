using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Crm.Api;
using Eolent.Kernel.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Crm.Tests;

/// <summary>Consent, the suppression list and the unsubscribe link (PRD C1 to C4).</summary>
public sealed class ConsentTests
{
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = CrmHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        return (response, await CrmHost.ReadAsync(response));
    }

    [Fact]
    [Trait("requirement", "C1")]
    public async Task Consent_is_recorded_per_address_and_purpose_and_withdrawn_without_losing_history()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var (created, record) = await PostAsync(ann, "/api/v1/crm/consent", new { address = "Eve@Example.test", purpose = "newsletter", source = "signup form" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("eve@example.test", record.GetProperty("address").GetString());
        Assert.Equal("consent", record.GetProperty("basis").GetString());
        await PostAsync(ann, "/api/v1/crm/consent", new { address = "eve@example.test", purpose = "product-updates", basis = "legitimateInterest" });
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/consent", new { address = "eve@example.test", purpose = "Bad Purpose" })).Response.StatusCode);
        var (withdrawn, result) = await PostAsync(ann, "/api/v1/crm/consent/actions/withdraw", new { address = "eve@example.test", purpose = "newsletter" });
        Assert.Equal(HttpStatusCode.OK, withdrawn.StatusCode);
        Assert.Equal(1, result.GetProperty("withdrawn").GetInt32());
        var items = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/consent?address=eve@example.test"))).GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal(1, result.GetProperty("withdrawn").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync("/api/v1/crm/consent")).StatusCode);
    }

    [Fact]
    [Trait("requirement", "C2")]
    public async Task An_address_is_suppressed_once_and_a_listed_address_can_be_looked_up_and_removed()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var (first, one) = await PostAsync(ann, "/api/v1/crm/suppressions", new { address = "bounce@example.test", reason = "bounced" });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var (again, two) = await PostAsync(ann, "/api/v1/crm/suppressions", new { address = "BOUNCE@example.test", reason = "manual" });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(one.GetProperty("id").GetGuid(), two.GetProperty("id").GetGuid());
        Assert.Equal("bounced", two.GetProperty("reason").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/suppressions", new { address = "x@example.test", reason = "nope" })).Response.StatusCode);
        var found = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/suppressions?filter[address]=bounce@example.test"))).GetProperty("items");
        Assert.Single(found.EnumerateArray());
        Assert.Equal(HttpStatusCode.NoContent, (await ann.DeleteAsync("/api/v1/crm/suppressions/" + one.GetProperty("id").GetGuid())).StatusCode);
        Assert.Empty((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/suppressions"))).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await ann.DeleteAsync("/api/v1/crm/suppressions/" + one.GetProperty("id").GetGuid())).StatusCode);
    }

    [Fact]
    [Trait("requirement", "C4")]
    public async Task The_unsubscribe_link_suppresses_the_address_and_withdraws_every_purpose_and_a_forged_token_does_nothing()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        await PostAsync(ann, "/api/v1/crm/consent", new { address = "eve@example.test", purpose = "newsletter" });
        await PostAsync(ann, "/api/v1/crm/consent", new { address = "eve@example.test", purpose = "sales" });
        var token = await host.InScopeAsync(sp => Task.FromResult(sp.GetRequiredService<UnsubscribeTokens>().Create(ConformanceFixture.TenantA, "eve@example.test")));
        var anonymous = host.Anonymous();
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync("/hooks/crm/unsubscribe/not-a-token")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/hooks/crm/unsubscribe/" + Uri.EscapeDataString(token))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.PostAsync("/hooks/crm/unsubscribe/" + Uri.EscapeDataString(token), null)).StatusCode);
        var suppressed = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/suppressions?filter[address]=eve@example.test"))).GetProperty("items");
        Assert.Equal("unsubscribed", Assert.Single(suppressed.EnumerateArray()).GetProperty("reason").GetString());
        var records = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/consent?address=eve@example.test"))).GetProperty("items");
        Assert.All(records.EnumerateArray(), static r => Assert.NotEqual(JsonValueKind.Null, r.GetProperty("withdrawnAt").ValueKind));
    }
}
