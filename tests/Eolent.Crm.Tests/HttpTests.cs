using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace Eolent.Crm.Tests;

/// <summary>The lead and option operations over HTTP.</summary>
public sealed class HttpTests
{
    private static async Task<(HttpResponseMessage Response, System.Text.Json.JsonElement Body)> PostAsync(HttpClient client, string url, object body, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = CrmHost.Json(body) };
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        return (response, await CrmHost.ReadAsync(response));
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, string? etag, string json, string type = "application/json")
    {
        using var request = new HttpRequestMessage(method, url) { Content = new StringContent(json, Encoding.UTF8, type) };
        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        return await client.SendAsync(request);
    }

    [Fact]
    [Trait("requirement", "L1")]
    [Trait("requirement", "L6")]
    public async Task A_lead_needs_a_name_or_an_address_and_the_creator_owns_it()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var (empty, _) = await PostAsync(ann, "/api/v1/crm/leads", new { phone = "123" });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        var (created, body) = await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve", email = "Eve@Example.test", country = "cz" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(CrmHost.Ann, body.GetProperty("ownerId").GetGuid());
        Assert.Equal("new", body.GetProperty("status").GetString());
        Assert.Equal("CZ", body.GetProperty("country").GetString());
        Assert.Equal("other", body.GetProperty("source").GetString());
        var read = await ann.GetAsync("/api/v1/crm/leads/" + body.GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
    }

    [Fact]
    [Trait("requirement", "L6")]
    public async Task An_owner_must_be_an_active_user()
    {
        await using var host = new CrmHost();
        var (response, _) = await PostAsync(host.Client(CrmHost.Ann), "/api/v1/crm/leads", new { name = "Eve", ownerId = CrmHost.Ghost });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    [Trait("requirement", "L4")]
    public async Task An_open_lead_with_the_same_address_is_refused_and_named()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var (_, first) = await PostAsync(ann, "/api/v1/crm/leads", new { email = "dup@example.test" });
        var (second, problem) = await PostAsync(ann, "/api/v1/crm/leads", new { email = " DUP@example.test " });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains(first.GetProperty("id").GetGuid().ToString(), problem.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("requirement", "X1")]
    [Trait("requirement", "L1")]
    public async Task A_change_needs_the_version_the_user_saw()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var (_, lead) = await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve" });
        var url = "/api/v1/crm/leads/" + lead.GetProperty("id").GetGuid();
        Assert.Equal((HttpStatusCode)428, (await SendAsync(ann, HttpMethod.Patch, url, null, "{\"note\":\"x\"}")).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await SendAsync(ann, HttpMethod.Patch, url, "\"stale\"", "{\"note\":\"x\"}")).StatusCode);
        var ok = await SendAsync(ann, HttpMethod.Patch, url, ok_etag(lead), "{\"note\":\"x\",\"phone\":\"123\"}", "application/merge-patch+json");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("x", (await CrmHost.ReadAsync(ok)).GetProperty("note").GetString());
    }

    private static string ok_etag(System.Text.Json.JsonElement lead) => "\"" + lead.GetProperty("version").GetString() + "\"";

    [Fact]
    [Trait("requirement", "L2")]
    public async Task Disqualifying_needs_a_reason_and_only_working_is_the_way_back()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var (_, lead) = await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve" });
        var url = "/api/v1/crm/leads/" + lead.GetProperty("id").GetGuid() + "/actions/set-status";
        var etag = ok_etag(lead);
        var noReason = await SendAsync(ann, HttpMethod.Post, url, etag, "{\"status\":\"disqualified\"}");
        Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);
        var bad = await SendAsync(ann, HttpMethod.Post, url, etag, "{\"status\":\"converted\"}");
        Assert.Equal((HttpStatusCode)422, bad.StatusCode);
        var gone = await SendAsync(ann, HttpMethod.Post, url, etag, "{\"status\":\"disqualified\",\"reason\":\"not-a-fit\"}");
        Assert.Equal(HttpStatusCode.OK, gone.StatusCode);
        var after = await CrmHost.ReadAsync(gone);
        etag = ok_etag(after);
        Assert.Equal((HttpStatusCode)422, (await SendAsync(ann, HttpMethod.Post, url, etag, "{\"status\":\"qualified\"}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, HttpMethod.Post, url, etag, "{\"status\":\"working\"}")).StatusCode);
        var history = await CrmHost.ReadAsync(await ann.GetAsync(url.Replace("/actions/set-status", "/history", StringComparison.Ordinal)));
        Assert.Equal(3, history.GetProperty("items").GetArrayLength());
    }

    [Fact]
    [Trait("requirement", "L7")]
    public async Task A_lead_cannot_be_deleted()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var (_, lead) = await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve" });
        var response = await ann.DeleteAsync("/api/v1/crm/leads/" + lead.GetProperty("id").GetGuid());
        Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    [Trait("requirement", "L1")]
    public async Task The_list_filters_by_status_owner_and_text_and_pages()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        foreach (var n in new[] { "Alpha", "Beta", "Gamma" })
        {
            await PostAsync(ann, "/api/v1/crm/leads", new { name = n, company = n + " Ltd", companyName = n + " Ltd" });
        }

        var page = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads?limit=2"));
        Assert.Equal(2, page.GetProperty("items").GetArrayLength());
        Assert.False(string.IsNullOrEmpty(page.GetProperty("nextCursor").GetString()));
        var found = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads?q=beta"));
        Assert.Single(found.GetProperty("items").EnumerateArray());
        var mine = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads?filter[owner]=" + CrmHost.Ann));
        Assert.Equal(3, mine.GetProperty("items").GetArrayLength());
        var none = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads?filter[owner]=none"));
        Assert.Empty(none.GetProperty("items").EnumerateArray());
    }

    [Fact]
    [Trait("requirement", "L1")]
    public async Task Permissions_are_enforced()
    {
        await using var host = new CrmHost();
        var bob = host.Client(CrmHost.Bob);
        Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync("/api/v1/crm/leads")).StatusCode);
        var (response, _) = await PostAsync(bob, "/api/v1/crm/leads", new { name = "Eve" });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client(CrmHost.Carol).GetAsync("/api/v1/crm/leads")).StatusCode);
    }

    [Fact]
    [Trait("requirement", "OL1")]
    public async Task A_tenant_starts_with_the_default_lists_and_keeps_its_own_values()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var stages = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/options/lifecycle-stage"));
        Assert.Equal(5, stages.GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await ann.GetAsync("/api/v1/crm/options/nonsense")).StatusCode);
        var (created, value) = await PostAsync(ann, "/api/v1/crm/options/lead-source", new { code = "podcast", names = new { en = "Podcast" } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var (taken, _) = await PostAsync(ann, "/api/v1/crm/options/lead-source", new { code = "podcast" });
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        var (lead, body) = await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve", source = "podcast" });
        Assert.Equal("podcast", body.GetProperty("source").GetString());
        var url = "/api/v1/crm/option-values/" + value.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, HttpMethod.Patch, url, ok_etag(value), "{\"active\":false}")).StatusCode);
        var (inactive, _) = await PostAsync(ann, "/api/v1/crm/leads", new { name = "Zed", source = "podcast" });
        Assert.Equal(HttpStatusCode.BadRequest, inactive.StatusCode);
        Assert.Equal(HttpStatusCode.Created, lead.StatusCode);
        var (denied, _) = await PostAsync(host.Client(CrmHost.Bob), "/api/v1/crm/options/lead-source", new { code = "x" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    [Trait("requirement", "L1")]
    public async Task Following_the_cursor_gives_every_lead_once()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        for (var i = 0; i < 5; i++)
        {
            await PostAsync(ann, "/api/v1/crm/leads", new { name = "L" + i });
        }

        var names = new System.Collections.Generic.List<string>();
        string? cursor = null;
        for (var guard = 0; guard < 10; guard++)
        {
            var page = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads?limit=2" + (cursor is null ? string.Empty : "&cursor=" + Uri.EscapeDataString(cursor))));
            names.AddRange(page.GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("name").GetString()!));
            cursor = page.TryGetProperty("nextCursor", out var next) && next.ValueKind == System.Text.Json.JsonValueKind.String ? next.GetString() : null;
            if (cursor is null)
            {
                break;
            }
        }

        Assert.Equal(5, names.Distinct().Count());
    }

    [Fact]
    [Trait("requirement", "X1")]
    public async Task An_empty_or_malformed_patch_body_is_a_validation_error()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var (_, lead) = await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve" });
        var url = "/api/v1/crm/leads/" + lead.GetProperty("id").GetGuid();
        foreach (var body in new[] { string.Empty, "{not json", "[]", "\"text\"" })
        {
            var response = await SendAsync(ann, HttpMethod.Patch, url, ok_etag(lead), body, "application/merge-patch+json");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("Eolent.Validation", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("requirement", "OL1")]
    public async Task An_option_update_refuses_empty_names_and_the_default_source_survives_turning_other_off()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var sources = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/options/lead-source"));
        var other = sources.GetProperty("items").EnumerateArray().Single(static i => i.GetProperty("code").GetString() == "other");
        var url = "/api/v1/crm/option-values/" + other.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, HttpMethod.Patch, url, ok_etag(other), "{\"names\":{}}")).StatusCode);
        var off = await SendAsync(ann, HttpMethod.Patch, url, ok_etag(other), "{\"active\":false}");
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        var (created, lead) = await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("web", lead.GetProperty("source").GetString());
    }
}
