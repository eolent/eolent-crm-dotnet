using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Crm.Tests;

/// <summary>Recording signals (PRD S1, S3, S4).</summary>
public sealed class SignalTests
{
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = CrmHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        return (response, await CrmHost.ReadAsync(response));
    }

    private static async Task<Guid> LeadAsync(HttpClient client, string email)
        => (await PostAsync(client, "/api/v1/crm/leads", new { name = "Eve Adams", email })).Body.GetProperty("id").GetGuid();

    [Fact]
    [Trait("requirement", "S1")]
    public async Task A_signal_is_stored_once_per_kind_and_external_id()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = await LeadAsync(ann, "eve@example.test");
        var (first, one) = await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "e1", leadId = lead, data = new { plan = "free" } });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var (again, two) = await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "e1", leadId = lead, data = new { plan = "paid" } });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(one.GetProperty("id").GetGuid(), two.GetProperty("id").GetGuid());
        Assert.Equal("free", two.GetProperty("data").GetProperty("plan").GetString());
        await PostAsync(ann, "/api/v1/crm/signals", new { kind = "first-deploy", externalId = "e1", leadId = lead });
        var items = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/signals?filter[record]=lead:" + lead))).GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Single((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/signals?filter[kind]=first-deploy"))).GetProperty("items").EnumerateArray());
    }

    [Fact]
    [Trait("requirement", "S1")]
    public async Task An_address_is_attached_to_the_open_lead_or_the_person_or_makes_a_lead_unless_that_is_off()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = await LeadAsync(ann, "eve@example.test");
        var person = await host.CreatePersonAsync("Pat", "Jones", "pat@example.test");
        var byLead = (await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "a", email = "EVE@example.test" })).Body;
        Assert.Equal(lead, byLead.GetProperty("leadId").GetGuid());
        var byPerson = (await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "b", email = "pat@example.test" })).Body;
        Assert.Equal(person, byPerson.GetProperty("personId").GetGuid());
        var (made, byNew) = await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "c", email = "new@example.test" });
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        var created = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads/" + byNew.GetProperty("leadId").GetGuid()));
        Assert.Equal("product", created.GetProperty("source").GetString());
        Assert.Equal("new@example.test", created.GetProperty("email").GetString());
        await host.SetCreateLeadForUnknownAsync(false);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "d", email = "nobody@example.test" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "e", email = "pat@example.test" })).Response.StatusCode);
    }

    [Fact]
    [Trait("requirement", "S4")]
    public async Task A_signal_of_an_unknown_kind_is_refused_and_the_subject_and_data_are_checked()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = await LeadAsync(ann, "eve@example.test");
        var unknown = await PostAsync(ann, "/api/v1/crm/signals", new { kind = "made-up", externalId = "x", leadId = lead });
        Assert.True((int)unknown.Response.StatusCode is >= 400 and < 500);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "x" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "x", leadId = lead, email = "a@example.test" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "x", leadId = lead, data = "text" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "x", leadId = lead, data = new { big = new string('x', 5000) } })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "x", leadId = Guid.NewGuid() })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "x", personId = Guid.NewGuid() })).Response.StatusCode);
    }

    [Fact]
    [Trait("requirement", "S3")]
    public async Task A_service_principal_with_the_permission_records_and_nobody_else_does()
    {
        await using var host = new CrmHost();
        var lead = await LeadAsync(host.Client(CrmHost.Ann), "eve@example.test");
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(host.Client(CrmHost.Robot), "/api/v1/crm/signals", new { kind = "signed-up", externalId = "r", leadId = lead })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(host.Client(CrmHost.Carol), "/api/v1/crm/signals", new { kind = "signed-up", externalId = "r2", leadId = lead })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client(CrmHost.Robot).GetAsync("/api/v1/crm/signals")).StatusCode);
    }

    [Fact]
    [Trait("requirement", "S1")]
    public async Task A_signal_about_a_converted_lead_is_recorded_for_the_person_it_became()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = await LeadAsync(ann, "eve@example.test");
        var current = await ann.GetAsync("/api/v1/crm/leads/" + lead);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/crm/leads/" + lead + "/actions/convert") { Content = CrmHost.Json(new { }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        request.Headers.TryAddWithoutValidation("If-Match", current.Headers.ETag!.ToString());
        var converted = await CrmHost.ReadAsync(await ann.SendAsync(request));
        var (_, signal) = await PostAsync(ann, "/api/v1/crm/signals", new { kind = "first-deploy", externalId = "z", leadId = lead });
        Assert.Equal(converted.GetProperty("convertedPersonId").GetGuid(), signal.GetProperty("personId").GetGuid());
        Assert.Equal(JsonValueKind.Null, signal.GetProperty("leadId").ValueKind);
    }
}
