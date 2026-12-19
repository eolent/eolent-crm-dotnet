using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Crm.Tests;

/// <summary>Converting a lead through IPartyWriter (PRD L5, X3).</summary>
public sealed class ConversionTests
{
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object body, string? etag = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = CrmHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        var response = await client.SendAsync(request);
        return (response, await CrmHost.ReadAsync(response));
    }

    private static async Task<(Guid Id, string ETag)> LeadAsync(HttpClient client, object body)
    {
        var (response, lead) = await PostAsync(client, "/api/v1/crm/leads", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (lead.GetProperty("id").GetGuid(), response.Headers.ETag!.ToString());
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> ConvertAsync(HttpClient client, Guid lead, object body)
    {
        var current = await client.GetAsync("/api/v1/crm/leads/" + lead);
        return await PostAsync(client, "/api/v1/crm/leads/" + lead + "/actions/convert", body, current.Headers.ETag!.ToString());
    }

    private static async Task<Guid> NoteAsync(HttpClient client, params string[] links)
    {
        var (response, note) = await PostAsync(client, "/api/v1/crm/activities", new { kind = "note", subject = "Hello", links = links.Select(static l => new { kind = l.Split(':')[0], recordId = Guid.Parse(l.Split(':')[1]) }).ToArray() });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return note.GetProperty("id").GetGuid();
    }

    [Fact]
    [Trait("requirement", "L5")]
    public async Task A_lead_becomes_a_person_a_company_a_membership_and_an_opportunity_and_its_activities_move()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var (lead, _) = await LeadAsync(ann, new { name = "Eve Adams", email = "eve@example.test", companyName = "Acme", country = "CZ" });
        var note = await NoteAsync(ann, "lead:" + lead);
        var (response, converted) = await ConvertAsync(ann, lead, new { company = new { }, opportunity = new { value = 1000, currency = "EUR" } });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("converted", converted.GetProperty("status").GetString());
        var person = converted.GetProperty("convertedPersonId").GetGuid();
        var company = converted.GetProperty("convertedCompanyId").GetGuid();
        var opportunity = converted.GetProperty("convertedOpportunityId").GetGuid();
        Assert.Equal(1, await host.CountPeopleByEmailAsync("eve@example.test"));
        var opp = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/opportunities/" + opportunity));
        Assert.Equal("Acme", opp.GetProperty("name").GetString());
        Assert.Equal(person, opp.GetProperty("personId").GetGuid());
        Assert.Equal(company, opp.GetProperty("companyId").GetGuid());
        var moved = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/activities/" + note));
        var link = Assert.Single(moved.GetProperty("links").EnumerateArray());
        Assert.Equal("person", link.GetProperty("kind").GetString());
        Assert.Equal(person, link.GetProperty("recordId").GetGuid());
        var history = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads/" + lead + "/history"))).GetProperty("items");
        Assert.Equal("converted", history[history.GetArrayLength() - 1].GetProperty("to").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await ConvertAsync(ann, lead, new { })).Response.StatusCode);
    }

    [Fact]
    [Trait("requirement", "L5")]
    public async Task An_activity_already_linked_to_the_existing_person_keeps_its_one_link()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var person = await host.CreatePersonAsync("Eve", "Adams", "other@example.test");
        var (lead, _) = await LeadAsync(ann, new { name = "Eve Adams", email = "eve@example.test" });
        var both = await NoteAsync(ann, "lead:" + lead, "person:" + person);
        var leadOnly = await NoteAsync(ann, "lead:" + lead);
        var (response, converted) = await ConvertAsync(ann, lead, new { person = new { id = person } });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(person, converted.GetProperty("convertedPersonId").GetGuid());
        Assert.Equal(JsonValueKind.Null, converted.GetProperty("convertedCompanyId").ValueKind);
        Assert.Equal(0, await host.CountPeopleByEmailAsync("eve@example.test"));
        foreach (var id in new[] { both, leadOnly })
        {
            var activity = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/activities/" + id));
            var link = Assert.Single(activity.GetProperty("links").EnumerateArray());
            Assert.Equal(person, link.GetProperty("recordId").GetGuid());
        }
    }

    [Fact]
    [Trait("requirement", "X3")]
    public async Task A_conversion_that_Parties_refused_half_way_is_finished_by_repeating_it_and_creates_nothing_twice()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        await host.CreateCompanyAsync("Taken", "12345678", "CZ");
        var (lead, _) = await LeadAsync(ann, new { name = "Eve Adams", email = "eve@example.test", country = "CZ" });
        var (refused, _) = await ConvertAsync(ann, lead, new { company = new { name = "Acme", registrationNumber = "12345678" } });
        Assert.True((int)refused.StatusCode is >= 400 and < 500);
        Assert.Equal(1, await host.CountPeopleByEmailAsync("eve@example.test"));
        var half = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads/" + lead));
        Assert.Equal("new", half.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, half.GetProperty("convertedPersonId").ValueKind);
        var (response, converted) = await ConvertAsync(ann, lead, new { company = new { name = "Acme", registrationNumber = "87654321" } });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("converted", converted.GetProperty("status").GetString());
        Assert.Equal(half.GetProperty("convertedPersonId").GetGuid(), converted.GetProperty("convertedPersonId").GetGuid());
        Assert.Equal(1, await host.CountPeopleByEmailAsync("eve@example.test"));
    }

    [Fact]
    [Trait("requirement", "L5")]
    public async Task Converting_needs_the_permission_and_active_existing_records()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var (lead, _) = await LeadAsync(ann, new { name = "Eve Adams", email = "eve@example.test" });
        Assert.Equal(HttpStatusCode.Forbidden, (await ConvertAsync(host.Client(CrmHost.Bob), lead, new { })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ConvertAsync(ann, lead, new { person = new { id = Guid.NewGuid() } })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ConvertAsync(ann, lead, new { company = new { id = Guid.NewGuid() } })).Response.StatusCode);
        Assert.Equal(0, await host.CountPeopleByEmailAsync("eve@example.test"));
    }

    [Fact]
    [Trait("requirement", "L5")]
    public async Task What_can_be_checked_locally_is_refused_before_anything_is_created_in_Parties()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var (lead, _) = await LeadAsync(ann, new { name = "Eve Adams", email = "eve@example.test" });
        Assert.Equal(HttpStatusCode.BadRequest, (await ConvertAsync(ann, lead, new { company = new { } })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ConvertAsync(ann, lead, new { company = new { name = "Acme", kind = "club" } })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ConvertAsync(ann, lead, new { company = new { name = "Acme", registrationNumber = "123" } })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ConvertAsync(ann, lead, new { opportunity = new { value = 5 } })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ConvertAsync(ann, lead, new { opportunity = new { stageId = Guid.NewGuid() } })).Response.StatusCode);
        Assert.Equal(0, await host.CountPeopleByEmailAsync("eve@example.test"));
        var untouched = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads/" + lead));
        Assert.Equal(JsonValueKind.Null, untouched.GetProperty("convertedPersonId").ValueKind);
    }

    [Fact]
    [Trait("requirement", "L5")]
    public async Task An_existing_person_and_company_are_linked_unless_the_call_says_not_to()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var person = await host.CreatePersonAsync("Pat", "Jones", "pat@example.test");
        var company = await host.CreateCompanyAsync("Acme");
        var (lead, _) = await LeadAsync(ann, new { name = "Eve Adams", email = "eve@example.test" });
        var (response, _) = await ConvertAsync(ann, lead, new { person = new { id = person }, company = new { id = company }, relationshipCode = "contact" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, await host.CountMembershipsAsync(company, person));
        var (second, _) = await LeadAsync(ann, new { name = "Eve Adams", email = "eve2@example.test" });
        Assert.Equal(HttpStatusCode.OK, (await ConvertAsync(ann, second, new { person = new { id = person }, company = new { id = company }, membership = false })).Response.StatusCode);
        Assert.Equal(1, await host.CountMembershipsAsync(company, person));
    }

    [Fact]
    [Trait("requirement", "L5")]
    public async Task A_lead_source_deactivated_since_the_lead_was_made_does_not_stop_the_conversion()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var (lead, _) = await LeadAsync(ann, new { name = "Eve Adams", email = "eve@example.test", source = "referral" });
        var options = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/options/lead-source"))).GetProperty("items");
        var referral = options.EnumerateArray().Single(static o => o.GetProperty("code").GetString() == "referral");
        using var patch = new HttpRequestMessage(HttpMethod.Patch, "/api/v1/crm/option-values/" + referral.GetProperty("id").GetGuid()) { Content = CrmHost.Json(new { active = false }) };
        patch.Headers.TryAddWithoutValidation("If-Match", "\"" + referral.GetProperty("version").GetString() + "\"");
        Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(patch)).StatusCode);
        var (response, converted) = await ConvertAsync(ann, lead, new { opportunity = new { name = "Deal" }, company = new { name = "Acme" } });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual(JsonValueKind.Null, converted.GetProperty("convertedOpportunityId").ValueKind);
    }
}
