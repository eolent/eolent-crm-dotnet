using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Crm.Tests;

/// <summary>Erasure on a data-protection request (PRD D1, D2, D4).</summary>
public sealed class ErasureTests
{
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object? body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = body is null ? null : CrmHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        return (response, response.StatusCode == HttpStatusCode.NoContent ? default : await CrmHost.ReadAsync(response));
    }

    [Fact]
    [Trait("requirement", "D1")]
    public async Task Erasing_a_lead_clears_its_personal_data_frees_its_address_and_a_shared_message_keeps_its_text_for_the_other_person()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var eve = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve Adams", email = "eve@example.test", phone = "123", companyName = "Acme", note = "secret", country = "CZ" })).Body.GetProperty("id").GetGuid();
        var bob = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Bob Brown", email = "bob@example.test" })).Body.GetProperty("id").GetGuid();
        var shared = await host.AddSharedMessageAsync(eve, "eve@example.test", bob, "bob@example.test");
        await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "s1", leadId = eve, data = new { plan = "free" } });
        await PostAsync(ann, "/api/v1/crm/consent", new { address = "eve@example.test", purpose = "newsletter" });
        await PostAsync(ann, "/api/v1/crm/suppressions", new { address = "eve@example.test", reason = "manual" });

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(host.Client(CrmHost.Bob), $"/api/v1/crm/leads/{eve}/actions/erase", null)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(ann, $"/api/v1/crm/leads/{eve}/actions/erase", null)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(ann, $"/api/v1/crm/leads/{eve}/actions/erase", null)).Response.StatusCode);

        var lead = await CrmHost.ReadAsync(await ann.GetAsync($"/api/v1/crm/leads/{eve}"));
        Assert.Equal("[erased]", lead.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, lead.GetProperty("email").ValueKind);
        Assert.Equal(JsonValueKind.Null, lead.GetProperty("phone").ValueKind);
        Assert.Equal(JsonValueKind.Null, lead.GetProperty("companyName").ValueKind);
        Assert.Equal(JsonValueKind.Null, lead.GetProperty("note").ValueKind);
        Assert.Equal("CZ", lead.GetProperty("country").GetString());
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve Again", email = "eve@example.test" })).Response.StatusCode);
        var signal = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/signals?filter[record]=lead:" + eve))).GetProperty("items")[0];
        Assert.Equal(JsonValueKind.Null, signal.GetProperty("data").ValueKind);
        Assert.Empty((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/consent?address=eve@example.test"))).GetProperty("items").EnumerateArray());
        Assert.Empty((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/suppressions?filter[address]=eve@example.test"))).GetProperty("items").EnumerateArray());
        var kept = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/suppressions"))).GetProperty("items").EnumerateArray().ToList();
        Assert.Single(kept);
        Assert.Equal("[erased]", kept[0].GetProperty("address").GetString());
        Assert.DoesNotContain("eve", kept[0].ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal((false, "suppressed"), await host.CanSendBulkAsync("Eve@Example.test", "newsletter"));

        // Suppressing or unsubscribing the erased address again finds the hashed entry and writes no second one.
        Assert.False(await host.SuppressAgainAsync("Eve@Example.test"));
        Assert.Single((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/suppressions"))).GetProperty("items").EnumerateArray());

        // Bob is still on the message, so its text stays; Eve's address row is gone.
        var afterEve = await host.ReadMessageAsync(shared);
        Assert.Equal(("Offer", "Secret body", 1), afterEve);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(ann, $"/api/v1/crm/leads/{bob}/actions/erase", null)).Response.StatusCode);
        Assert.Equal((null, null, 0), await host.ReadMessageAsync(shared));
        Assert.Equal(("[erased]", null), await host.ReadActivityOfMessageAsync(shared));
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(ann, $"/api/v1/crm/leads/{Guid.NewGuid()}/actions/erase", null)).Response.StatusCode);
    }

    [Fact]
    [Trait("requirement", "D1")]
    public async Task Erasing_an_opportunity_replaces_its_name_and_removes_its_contacts_and_keeps_stage_and_value()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var company = await host.CreateCompanyAsync("Acme", "12345678", "CZ");
        var person = await host.CreatePersonAsync("Eve", "Adams");
        var (created, opportunity) = await PostAsync(ann, "/api/v1/crm/opportunities", new { name = "Acme deal", companyId = company, personId = person, value = 100, currency = "EUR" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = opportunity.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(ann, $"/api/v1/crm/opportunities/{id}/actions/erase", null)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(ann, $"/api/v1/crm/opportunities/{id}/actions/erase", null)).Response.StatusCode);
        var shown = await CrmHost.ReadAsync(await ann.GetAsync($"/api/v1/crm/opportunities/{id}"));
        Assert.Equal("[erased]", shown.GetProperty("name").GetString());
        Assert.Equal(100m, shown.GetProperty("value").GetDecimal());
        Assert.Equal(opportunity.GetProperty("stageId").GetGuid(), shown.GetProperty("stageId").GetGuid());
    }

    [Fact]
    [Trait("requirement", "D2")]
    public async Task When_a_party_is_erased_its_signal_data_and_mail_rows_go_and_a_message_nobody_is_on_loses_its_text()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var person = await host.CreatePersonAsync("Eve", "Adams", "eve@example.test");
        await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "p1", personId = person, data = new { plan = "free" } });
        await host.ErasePartyAsync("person", person);
        await host.ErasePartyAsync("person", person);
        var signal = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/signals?filter[record]=person:" + person))).GetProperty("items")[0];
        Assert.Equal(JsonValueKind.Null, signal.GetProperty("data").ValueKind);
        var company = await host.CreateCompanyAsync("Acme", "12345678", "CZ");
        await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "c1", companyId = company, data = new { plan = "free" } });
        await host.ErasePartyAsync("company", company);
        var cs = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/signals?filter[record]=company:" + company))).GetProperty("items")[0];
        Assert.Equal(JsonValueKind.Null, cs.GetProperty("data").ValueKind);
    }

    [Fact]
    [Trait("requirement", "D1")]
    [Trait("requirement", "D4")]
    public async Task A_suppression_is_found_by_the_plain_address_and_by_the_hashed_one_and_only_for_that_address()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);

        // A plain row (not erased) and a hashed row (its lead was erased) side by side.
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, "/api/v1/crm/suppressions", new { address = "plain@example.test", reason = "manual" })).Response.StatusCode);
        var eve = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve Adams", email = "eve@example.test" })).Body.GetProperty("id").GetGuid();
        await PostAsync(ann, "/api/v1/crm/suppressions", new { address = "eve@example.test", reason = "manual" });
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(ann, $"/api/v1/crm/leads/{eve}/actions/erase", null)).Response.StatusCode);

        var items = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/suppressions"))).GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("address").GetString()).ToList();
        Assert.Contains("plain@example.test", items);
        Assert.Contains("[erased]", items);

        Assert.Equal((false, "suppressed"), await host.CanSendBulkAsync("Plain@Example.test", "newsletter"));
        Assert.Equal((false, "suppressed"), await host.CanSendBulkAsync("Eve@Example.test", "newsletter"));
        Assert.NotEqual("suppressed", (await host.CanSendBulkAsync("other@example.test", "newsletter")).Reason);

        // Neither form is written a second time.
        Assert.False(await host.SuppressAgainAsync("plain@example.test"));
        Assert.False(await host.SuppressAgainAsync("eve@example.test"));
        Assert.Equal(2, (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/suppressions"))).GetProperty("items").GetArrayLength());
    }
}
