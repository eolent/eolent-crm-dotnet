using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Crm.Tests;

/// <summary>The requester directory other modules use: a contact for an address, found or made, and the current record of a stored contact id (PRD K1).</summary>
public sealed class ContactDirectoryTests
{
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object? body, string? etag = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = CrmHost.Json(body ?? new { }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        var response = await client.SendAsync(request);
        return (response, response.StatusCode == HttpStatusCode.NoContent ? default : await CrmHost.ReadAsync(response));
    }

    private static async Task<Guid> LeadAsync(HttpClient client, string name, string email)
    {
        var (response, lead) = await PostAsync(client, "/api/v1/crm/leads", new { name, email });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return lead.GetProperty("id").GetGuid();
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> ContactAsync(HttpClient client, string email, string? displayName = null)
        => await PostAsync(client, "/test/crm/contact", new { module = "helpdesk", email, displayName });

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> ResolveAsync(HttpClient client, string kind, Guid id)
        => await PostAsync(client, "/test/crm/contact/resolve", new { module = "helpdesk", kind, id });

    [Fact]
    [Trait("requirement", "K1")]
    public async Task An_address_gets_one_stable_contact_that_is_made_once_and_found_in_any_spelling()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var (first, made) = await ContactAsync(ann, " Eve.Requester@Example.test ", "Eve Requester");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("lead", made.GetProperty("kind").GetString());
        var (_, again) = await ContactAsync(ann, "eve.requester@example.test", "Another Name");
        Assert.Equal(made.GetProperty("id").GetGuid(), again.GetProperty("id").GetGuid());
        var lead = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads/" + made.GetProperty("id").GetGuid()));
        Assert.Equal("Eve Requester", lead.GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await ContactAsync(ann, "not an address")).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ContactAsync(ann, "  ")).Response.StatusCode);
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task A_lead_that_was_merged_leads_to_the_survivor_both_by_id_and_by_address()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var survivor = await LeadAsync(ann, "Eve Adams", "eve@example.test");
        var other = await LeadAsync(ann, "E. Adams", "eve.adams@example.test");
        var version = (await ann.GetAsync("/api/v1/crm/leads/" + survivor)).Headers.ETag!.ToString();
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(ann, $"/api/v1/crm/leads/{survivor}/actions/merge", new { otherLeadId = other }, version)).Response.StatusCode);

        var (_, byAddress) = await ContactAsync(ann, "eve.adams@example.test");
        Assert.Equal((survivor, "lead"), (byAddress.GetProperty("id").GetGuid(), byAddress.GetProperty("kind").GetString()));
        var (_, byId) = await ResolveAsync(ann, "lead", other);
        Assert.Equal(survivor, byId.GetProperty("id").GetGuid());
        var (_, same) = await ResolveAsync(ann, "lead", survivor);
        Assert.Equal(survivor, same.GetProperty("id").GetGuid());
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task A_lead_that_became_a_person_leads_to_the_person_and_an_address_of_a_person_finds_it()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = await LeadAsync(ann, "Eve Adams", "eve@example.test");
        var version = (await ann.GetAsync("/api/v1/crm/leads/" + lead)).Headers.ETag!.ToString();
        var (converted, result) = await PostAsync(ann, $"/api/v1/crm/leads/{lead}/actions/convert", new { }, version);
        Assert.Equal(HttpStatusCode.OK, converted.StatusCode);
        var person = result.GetProperty("convertedPersonId").GetGuid();

        var (_, byAddress) = await ContactAsync(ann, "eve@example.test");
        Assert.Equal(("person", person), (byAddress.GetProperty("kind").GetString(), byAddress.GetProperty("id").GetGuid()));
        var (_, byId) = await ResolveAsync(ann, "lead", lead);
        Assert.Equal(("person", person), (byId.GetProperty("kind").GetString(), byId.GetProperty("id").GetGuid()));
        var (_, mine) = await ResolveAsync(ann, "person", person);
        Assert.Equal(person, mine.GetProperty("id").GetGuid());
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task An_erased_contact_is_refused_by_id_and_an_address_kept_only_as_a_hash_is_refused_too()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var eve = await LeadAsync(ann, "Eve Adams", "eve@example.test");
        await PostAsync(ann, "/api/v1/crm/suppressions", new { address = "eve@example.test", reason = "manual" });
        var plain = await LeadAsync(ann, "Bob Brown", "bob@example.test");
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(ann, $"/api/v1/crm/leads/{eve}/actions/erase", null)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(ann, $"/api/v1/crm/leads/{plain}/actions/erase", null)).Response.StatusCode);

        var (byId, body) = await ResolveAsync(ann, "lead", eve);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, byId.StatusCode);
        Assert.Contains("Crm.Contacts.Erased", body.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ResolveAsync(ann, "lead", plain)).Response.StatusCode);

        var (byAddress, refused) = await ContactAsync(ann, "Eve@example.test");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, byAddress.StatusCode);
        Assert.Contains("Crm.Contacts.Erased", refused.GetRawText(), StringComparison.Ordinal);

        // Erasure keeps nothing readable of an address that was not suppressed (PRD D1): the person who writes again starts as a new contact.
        var (again, fresh) = await ContactAsync(ann, "bob@example.test", "Bob Again");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.NotEqual(plain, fresh.GetProperty("id").GetGuid());
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task Resolving_an_unknown_id_is_not_found_and_a_kind_that_is_no_contact_is_refused()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        Assert.Equal(HttpStatusCode.NotFound, (await ResolveAsync(ann, "lead", Guid.NewGuid())).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ResolveAsync(ann, "person", Guid.NewGuid())).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ResolveAsync(ann, "company", Guid.NewGuid())).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ResolveAsync(ann, "lead", Guid.Empty)).Response.StatusCode);
    }
}
