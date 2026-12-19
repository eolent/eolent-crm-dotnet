using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Crm.Tests;

/// <summary>Profiles, lifecycle stages and tags (PRD P1 to P5).</summary>
public sealed class ProfileTests
{
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> SendAsync(HttpClient client, HttpMethod method, string url, object? body, string? version = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        if (version is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", "\"" + version + "\"");
        }

        var response = await client.SendAsync(request);
        return (response, response.StatusCode == HttpStatusCode.NoContent ? default : await CrmHost.ReadAsync(response));
    }

    [Fact]
    [Trait("requirement", "P1")]
    [Trait("requirement", "P2")]
    [Trait("requirement", "P3")]
    [Trait("requirement", "K1")]
    public async Task A_party_without_a_profile_reads_as_empty_and_the_first_change_creates_it_with_the_owner_and_every_stage_change_kept()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var person = await host.CreatePersonAsync("Eve", "Adams", "eve@example.test");
        var url = $"/api/v1/crm/profiles/person/{person}";
        var (empty, none) = await SendAsync(ann, HttpMethod.Get, url, null);
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        Assert.Equal(JsonValueKind.Null, none.GetProperty("ownerId").ValueKind);
        Assert.Equal(JsonValueKind.Null, none.GetProperty("version").ValueKind);
        Assert.Equal(0, none.GetProperty("score").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(ann, HttpMethod.Get, $"/api/v1/crm/profiles/person/{Guid.NewGuid()}", null)).Response.StatusCode);

        var (owned, first) = await SendAsync(ann, HttpMethod.Post, url + "/actions/set-owner", new { ownerId = CrmHost.Bob });
        Assert.Equal(HttpStatusCode.OK, owned.StatusCode);
        Assert.Equal(CrmHost.Bob, first.GetProperty("ownerId").GetGuid());
        var version = first.GetProperty("version").GetString();
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, HttpMethod.Post, url + "/actions/set-owner", new { ownerId = CrmHost.Ghost }, version)).Response.StatusCode);

        // Once the profile exists a change needs its version.
        Assert.True((int)(await SendAsync(ann, HttpMethod.Post, url + "/actions/set-stage", new { stage = "qualified" })).Response.StatusCode is 412 or 428);
        var (staged, second) = await SendAsync(ann, HttpMethod.Post, url + "/actions/set-stage", new { stage = "qualified" }, version);
        Assert.Equal(HttpStatusCode.OK, staged.StatusCode);
        Assert.Equal("qualified", second.GetProperty("lifecycleStage").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, HttpMethod.Post, url + "/actions/set-stage", new { stage = "nonsense" }, second.GetProperty("version").GetString())).Response.StatusCode);
        var (_, third) = await SendAsync(ann, HttpMethod.Post, url + "/actions/set-stage", new { stage = "customer" }, second.GetProperty("version").GetString());
        var (sameStatus, same) = await SendAsync(ann, HttpMethod.Post, url + "/actions/set-stage", new { stage = "customer" }, third.GetProperty("version").GetString());
        Assert.Equal(HttpStatusCode.OK, sameStatus.StatusCode);
        Assert.Equal("customer", same.GetProperty("lifecycleStage").GetString());

        var changes = (await CrmHost.ReadAsync(await ann.GetAsync(url + "/stage-changes"))).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, changes.Count);
        Assert.Equal("qualified", changes[0].GetProperty("toStage").GetString());
        Assert.Equal("customer", changes[1].GetProperty("toStage").GetString());
        Assert.Equal(JsonValueKind.Null, changes[0].GetProperty("fromStage").ValueKind);
        Assert.Equal("qualified", changes[1].GetProperty("fromStage").GetString());

        // Another module reads it through the Contracts.
        var viaFacade = await CrmHost.ReadAsync(await ann.GetAsync($"/test/crm/profile?kind=person&id={person}"));
        Assert.Equal("customer", viaFacade.GetProperty("lifecycleStage").GetString());
        Assert.Equal(CrmHost.Bob, viaFacade.GetProperty("ownerId").GetGuid());

        // Reading needs Crm.Profiles.Read, changing Crm.Profiles.Update.
        var bob = host.Client(CrmHost.Bob);
        Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(bob, HttpMethod.Post, url + "/actions/set-owner", new { ownerId = CrmHost.Bob }, same.GetProperty("version").GetString())).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client(CrmHost.Carol).GetAsync(url)).StatusCode);
    }

    [Fact]
    [Trait("requirement", "P4")]
    public async Task Tags_are_created_by_use_matched_without_case_and_accents_limited_and_listed_per_tenant()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = (await SendAsync(ann, HttpMethod.Post, "/api/v1/crm/leads", new { name = "Eve Adams", email = "eve@example.test" })).Body.GetProperty("id").GetGuid();
        var company = await host.CreateCompanyAsync("Acme");
        var url = $"/api/v1/crm/tags/lead/{lead}";
        await SendAsync(ann, HttpMethod.Post, url, new { label = "Café" });
        var (_, again) = await SendAsync(ann, HttpMethod.Post, url, new { label = "CAFE" });
        Assert.Equal("Café", Assert.Single(again.GetProperty("tags").EnumerateArray()).GetString());
        await SendAsync(ann, HttpMethod.Post, $"/api/v1/crm/tags/company/{company}", new { label = "cafe" });
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, HttpMethod.Post, url, new { label = new string('x', 51) })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, HttpMethod.Post, url, new { label = "  " })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/crm/tags/lead/{Guid.NewGuid()}", new { label = "x" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/crm/tags/nonsense/{lead}", new { label = "x" })).Response.StatusCode);

        var labels = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/tags"))).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, labels.Single().GetProperty("count").GetInt32());
        Assert.Empty((await CrmHost.ReadAsync(await host.ClientOfTenantB().GetAsync("/api/v1/crm/tags"))).GetProperty("items").EnumerateArray());

        for (var i = 0; i < 49; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, HttpMethod.Post, url, new { label = "t" + i })).Response.StatusCode);
        }

        Assert.Equal((HttpStatusCode)422, (await SendAsync(ann, HttpMethod.Post, url, new { label = "one-too-many" })).Response.StatusCode);
        var (_, removed) = await SendAsync(ann, HttpMethod.Delete, url + "?label=cafe", null);
        Assert.Equal(49, removed.GetProperty("tags").GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, HttpMethod.Delete, url + "?label=cafe", null)).Response.StatusCode);
    }

    [Fact]
    [Trait("requirement", "P5")]
    public async Task A_profile_shows_its_score_as_the_sum_of_live_entries_and_leaves_out_the_expired()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var person = await host.CreatePersonAsync("Eve", "Adams");
        var url = $"/api/v1/crm/profiles/person/{person}";
        var shown = await CrmHost.ReadAsync(await ann.GetAsync(url));
        Assert.Equal(0, shown.GetProperty("score").GetInt32());
        await host.AddScoreEntryAsync("person:" + person, 10, null);
        await host.AddScoreEntryAsync("person:" + person, 5, DateTimeOffset.UtcNow.AddDays(1));
        await host.AddScoreEntryAsync("person:" + person, 100, DateTimeOffset.UtcNow.AddDays(-1));
        shown = await CrmHost.ReadAsync(await ann.GetAsync(url));
        Assert.Equal(15, shown.GetProperty("score").GetInt32());
        Assert.Equal(3, shown.GetProperty("scoreEntries").GetArrayLength());
        Assert.Equal(2, shown.GetProperty("scoreEntries").EnumerateArray().Count(static e => e.GetProperty("live").GetBoolean()));
    }

    [Fact]
    [Trait("requirement", "P4")]
    public async Task A_label_is_counted_in_characters_not_in_utf16_units()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var company = await host.CreateCompanyAsync("Acme");
        var url = $"/api/v1/crm/tags/company/{company}";
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, HttpMethod.Post, url, new { label = string.Concat(Enumerable.Repeat("\U0001F600", 50)) })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, HttpMethod.Post, url, new { label = string.Concat(Enumerable.Repeat("\U0001F601", 51)) })).Response.StatusCode);
    }

    [Fact]
    [Trait("requirement", "D2")]
    public async Task An_erased_party_gets_no_new_owner_stage_or_tag()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var person = await host.CreatePersonAsync("Eve", "Adams", "eve@example.test");
        var url = $"/api/v1/crm/profiles/person/{person}";
        var (_, created) = await SendAsync(ann, HttpMethod.Post, url + "/actions/set-owner", new { ownerId = CrmHost.Bob });
        await host.ErasePartyAsync("person", person);
        var erased = await CrmHost.ReadAsync(await ann.GetAsync(url));
        Assert.Equal((HttpStatusCode)422, (await SendAsync(ann, HttpMethod.Post, url + "/actions/set-owner", new { ownerId = CrmHost.Bob }, erased.GetProperty("version").GetString())).Response.StatusCode);
        Assert.Equal((HttpStatusCode)422, (await SendAsync(ann, HttpMethod.Post, url + "/actions/set-stage", new { stage = "customer" }, erased.GetProperty("version").GetString())).Response.StatusCode);
        Assert.Equal((HttpStatusCode)422, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/crm/tags/person/{person}", new { label = "vip" })).Response.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await CrmHost.ReadAsync(await ann.GetAsync(url))).GetProperty("ownerId").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, created.GetProperty("version").ValueKind);

        // A company erased in Parties with no profile yet, and one that had a profile.
        var bare = await host.CreateCompanyAsync("Acme");
        var known = await host.CreateCompanyAsync("Globex");
        var knownUrl = $"/api/v1/crm/profiles/company/{known}";
        await SendAsync(ann, HttpMethod.Post, knownUrl + "/actions/set-owner", new { ownerId = CrmHost.Bob });
        await host.ErasePartiesCompanyAsync(bare);
        await host.ErasePartiesCompanyAsync(known);
        foreach (var id in new[] { bare, known })
        {
            var companyUrl = $"/api/v1/crm/profiles/company/{id}";
            var version = id == known ? (await CrmHost.ReadAsync(await ann.GetAsync(companyUrl))).GetProperty("version").GetString() : null;
            Assert.Equal((HttpStatusCode)422, (await SendAsync(ann, HttpMethod.Post, companyUrl + "/actions/set-owner", new { ownerId = CrmHost.Bob }, version)).Response.StatusCode);
            Assert.Equal((HttpStatusCode)422, (await SendAsync(ann, HttpMethod.Post, companyUrl + "/actions/set-stage", new { stage = "customer" }, version)).Response.StatusCode);
            Assert.Equal((HttpStatusCode)422, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/crm/tags/company/{id}", new { label = "vip" })).Response.StatusCode);
        }

        // An erased lead and an erased opportunity take no new tag either.
        var lead = (await SendAsync(ann, HttpMethod.Post, "/api/v1/crm/leads", new { name = "Bob Brown", email = "bob@example.test" })).Body.GetProperty("id").GetGuid();
        var deal = (await SendAsync(ann, HttpMethod.Post, "/api/v1/crm/opportunities", new { name = "Deal", companyId = await host.CreateCompanyAsync("Initech") })).Body.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/crm/tags/lead/{lead}", new { label = "vip" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/crm/tags/opportunity/{deal}", new { label = "vip" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/crm/leads/{lead}/actions/erase", null)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/crm/opportunities/{deal}/actions/erase", null)).Response.StatusCode);
        Assert.Equal((HttpStatusCode)422, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/crm/tags/lead/{lead}", new { label = "vip" })).Response.StatusCode);
        Assert.Equal((HttpStatusCode)422, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/crm/tags/opportunity/{deal}", new { label = "vip" })).Response.StatusCode);
        Assert.Empty((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/tags"))).GetProperty("items").EnumerateArray());
    }

    [Fact]
    [Trait("requirement", "D2")]
    public async Task Erasing_a_party_clears_its_profile_tags_and_stage_changes_and_erasing_a_lead_removes_its_tags()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var person = await host.CreatePersonAsync("Eve", "Adams", "eve@example.test");
        var url = $"/api/v1/crm/profiles/person/{person}";
        var (_, created) = await SendAsync(ann, HttpMethod.Post, url + "/actions/set-owner", new { ownerId = CrmHost.Bob });
        await SendAsync(ann, HttpMethod.Post, url + "/actions/set-stage", new { stage = "qualified" }, created.GetProperty("version").GetString());
        await SendAsync(ann, HttpMethod.Post, $"/api/v1/crm/tags/person/{person}", new { label = "vip" });
        var lead = (await SendAsync(ann, HttpMethod.Post, "/api/v1/crm/leads", new { name = "Bob Brown", email = "bob@example.test" })).Body.GetProperty("id").GetGuid();
        await SendAsync(ann, HttpMethod.Post, $"/api/v1/crm/tags/lead/{lead}", new { label = "vip" });

        await host.ErasePartyAsync("person", person);
        await host.ErasePartyAsync("person", person);
        var after = await CrmHost.ReadAsync(await ann.GetAsync(url));
        Assert.Equal(JsonValueKind.Null, after.GetProperty("ownerId").ValueKind);
        Assert.Equal(JsonValueKind.Null, after.GetProperty("lifecycleStage").ValueKind);
        Assert.Equal(0, after.GetProperty("tags").GetArrayLength());
        Assert.Empty((await CrmHost.ReadAsync(await ann.GetAsync(url + "/stage-changes"))).GetProperty("items").EnumerateArray());

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(ann, HttpMethod.Post, $"/api/v1/crm/leads/{lead}/actions/erase", null)).Response.StatusCode);
        Assert.Empty((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/tags"))).GetProperty("items").EnumerateArray());
    }
}
