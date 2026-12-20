using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Crm.Tests;

/// <summary>Import of leads and merge of two leads (PRD I1, I2).</summary>
public sealed class ImportMergeTests
{
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> SendAsync(HttpClient client, string url, object? body, string? version = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(JsonSerializer.Serialize(body ?? new { }), Encoding.UTF8, "application/json") };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (version is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", "\"" + version + "\"");
        }

        var response = await client.SendAsync(request);
        return (response, response.StatusCode == HttpStatusCode.NoContent ? default : await CrmHost.ReadAsync(response));
    }

    private static async Task<(Guid Id, string Version)> LeadAsync(HttpClient client, string name, string email)
    {
        var (response, body) = await SendAsync(client, "/api/v1/crm/leads", new { name, email });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (body.GetProperty("id").GetGuid(), body.GetProperty("version").GetString()!);
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string url) => await CrmHost.ReadAsync(await client.GetAsync(url));

    [Fact]
    [Trait("requirement", "I1")]
    public async Task An_import_is_checked_first_writes_nothing_until_confirmed_and_never_changes_an_existing_lead()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var (existing, _) = await LeadAsync(ann, "Old Name", "old@example.test");
        var rows = new object[]
        {
            new { name = "New One", email = "new1@example.test", companyName = "Acme", country = "cz" },
            new { name = "Dup Existing", email = "OLD@example.test" },
            new { name = "New Two", email = "new2@example.test" },
            new { name = "Dup In File", email = "new1@example.test" },
            new { name = "Bad Mail", email = "not-an-address" },
            new { name = (string?)null, email = (string?)null },
        };

        var (checkResponse, check) = await SendAsync(ann, "/api/v1/crm/leads/actions/import-check", new { rows });
        Assert.Equal(HttpStatusCode.OK, checkResponse.StatusCode);
        string[] expectedOutcomes = ["create", "duplicate", "create", "duplicate", "invalid", "invalid"];
        Assert.Equal(expectedOutcomes, check.GetProperty("rows").EnumerateArray().Select(static r => r.GetProperty("outcome").GetString()!));
        Assert.Equal(existing, check.GetProperty("rows")[1].GetProperty("existingId").GetGuid());
        Assert.Contains("email", check.GetProperty("rows")[4].GetProperty("errors").EnumerateArray().Select(static e => e.GetString()));
        Assert.Equal((2, 2, 2), (check.GetProperty("create").GetInt32(), check.GetProperty("duplicate").GetInt32(), check.GetProperty("invalid").GetInt32()));

        // The check wrote nothing, and an import without a confirmation is refused.
        Assert.Equal(1, (await GetAsync(ann, "/api/v1/crm/leads")).GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, "/api/v1/crm/leads/actions/import", new { rows })).Response.StatusCode);
        Assert.Equal(1, (await GetAsync(ann, "/api/v1/crm/leads")).GetProperty("items").GetArrayLength());

        var (importResponse, imported) = await SendAsync(ann, "/api/v1/crm/leads/actions/import", new { rows, confirm = true });
        Assert.Equal(HttpStatusCode.OK, importResponse.StatusCode);
        var made = imported.GetProperty("rows").EnumerateArray().Where(static r => r.GetProperty("leadId").ValueKind == JsonValueKind.String).Select(static r => r.GetProperty("leadId").GetGuid()).ToList();
        Assert.Equal(2, made.Count);
        var list = (await GetAsync(ann, "/api/v1/crm/leads")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(3, list.Count);
        Assert.All(list.Where(l => made.Contains(l.GetProperty("id").GetGuid())), l => Assert.Equal("import", l.GetProperty("source").GetString()));
        Assert.Equal("CZ", list.Single(l => l.GetProperty("email").GetString() == "new1@example.test").GetProperty("country").GetString());
        Assert.Equal("Old Name", (await GetAsync(ann, "/api/v1/crm/leads/" + existing)).GetProperty("name").GetString());

        // The same file again makes nothing: every row is now a duplicate or invalid.
        var (_, again) = await SendAsync(ann, "/api/v1/crm/leads/actions/import", new { rows, confirm = true });
        Assert.Equal(0, again.GetProperty("create").GetInt32());
        Assert.Equal(made[0], again.GetProperty("rows")[0].GetProperty("existingId").GetGuid());
        Assert.Equal(3, (await GetAsync(ann, "/api/v1/crm/leads")).GetProperty("items").GetArrayLength());
    }

    [Fact]
    [Trait("requirement", "I1")]
    public async Task An_import_needs_the_permission_and_takes_between_one_and_a_thousand_rows()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(host.Client(CrmHost.Bob), "/api/v1/crm/leads/actions/import-check", new { rows = new[] { new { name = "X", email = "x@example.test" } } })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, "/api/v1/crm/leads/actions/import-check", new { rows = Array.Empty<object>() })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, "/api/v1/crm/leads/actions/import-check", new { })).Response.StatusCode);
        var many = Enumerable.Range(0, 1001).Select(static i => new { name = "N" + i, email = $"n{i}@example.test" }).ToArray();
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, "/api/v1/crm/leads/actions/import-check", new { rows = many })).Response.StatusCode);
        var thousand = many.Take(1000).ToArray();
        var (response, body) = await SendAsync(ann, "/api/v1/crm/leads/actions/import-check", new { rows = thousand });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1000, body.GetProperty("create").GetInt32());
    }

    [Fact]
    [Trait("requirement", "I2")]
    public async Task A_merge_moves_activities_signals_score_and_tags_drops_collisions_and_cannot_be_repeated()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var (survivor, survivorVersion) = await LeadAsync(ann, "Eve Adams", "eve@example.test");
        var (other, _) = await LeadAsync(ann, "E. Adams", "eve.adams@example.test");
        foreach (var label in new[] { "vip", "partner" })
        {
            await SendAsync(ann, $"/api/v1/crm/tags/lead/{other}", new { label });
        }

        await SendAsync(ann, $"/api/v1/crm/tags/lead/{survivor}", new { label = "VIP" });
        var shared = (await SendAsync(ann, "/api/v1/crm/activities", new { kind = "note", subject = "Shared", links = new[] { new { kind = "lead", recordId = survivor }, new { kind = "lead", recordId = other } } })).Body.GetProperty("id").GetGuid();
        var only = (await SendAsync(ann, "/api/v1/crm/activities", new { kind = "note", subject = "Only theirs", links = new[] { new { kind = "lead", recordId = other } } })).Body.GetProperty("id").GetGuid();
        await SendAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "merge-1", leadId = other });
        await host.AddScoreEntryAsync("lead:" + survivor, 5, null);
        await host.AddScoreEntryAsync("lead:" + other, 10, null);

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(host.Client(CrmHost.Bob), $"/api/v1/crm/leads/{survivor}/actions/merge", new { otherLeadId = other }, survivorVersion)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, $"/api/v1/crm/leads/{survivor}/actions/merge", new { otherLeadId = survivor }, survivorVersion)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, $"/api/v1/crm/leads/{survivor}/actions/merge", new { otherLeadId = Guid.NewGuid() }, survivorVersion)).Response.StatusCode);

        var (response, merged) = await SendAsync(ann, $"/api/v1/crm/leads/{survivor}/actions/merge", new { otherLeadId = other }, survivorVersion);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Eve Adams", merged.GetProperty("name").GetString());
        Assert.Equal("eve@example.test", merged.GetProperty("email").GetString());
        Assert.Equal(15, merged.GetProperty("score").GetInt32());

        var gone = await GetAsync(ann, "/api/v1/crm/leads/" + other);
        Assert.Equal("merged", gone.GetProperty("status").GetString());
        Assert.Equal(survivor, gone.GetProperty("mergedIntoId").GetGuid());
        Assert.Equal(0, gone.GetProperty("score").GetInt32());

        string[] expectedTags = ["partner", "VIP"];
        Assert.Equal(expectedTags.Order(StringComparer.OrdinalIgnoreCase), (await GetAsync(ann, $"/api/v1/crm/tags/lead/{survivor}")).GetProperty("tags").EnumerateArray().Select(static t => t.GetString()!).Order(StringComparer.OrdinalIgnoreCase));
        Assert.Empty((await GetAsync(ann, $"/api/v1/crm/tags/lead/{other}")).GetProperty("tags").EnumerateArray());

        var timeline = (await GetAsync(ann, "/api/v1/crm/timeline?filter[record]=lead:" + survivor)).GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(timeline, i => i.TryGetProperty("id", out var id) && id.GetGuid() == only);
        Assert.Equal(1, timeline.Count(i => i.TryGetProperty("id", out var id) && id.GetGuid() == shared));
        Assert.Contains(timeline, static i => i.TryGetProperty("kind", out var kind) && kind.GetString() == "signed-up");
        Assert.DoesNotContain((await GetAsync(ann, "/api/v1/crm/timeline?filter[record]=lead:" + other)).GetProperty("items").EnumerateArray(), i => i.TryGetProperty("id", out var id) && id.GetGuid() == only);

        // A merged lead is final: it cannot be merged again, changed, or take the survivor's place; the survivor cannot absorb it twice.
        var current = (await GetAsync(ann, "/api/v1/crm/leads/" + survivor)).GetProperty("version").GetString();
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(ann, $"/api/v1/crm/leads/{survivor}/actions/merge", new { otherLeadId = other }, current)).Response.StatusCode);
        var (third, thirdVersion) = await LeadAsync(ann, "Third", "third@example.test");
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(ann, $"/api/v1/crm/leads/{third}/actions/merge", new { otherLeadId = other }, thirdVersion)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(ann, $"/api/v1/crm/leads/{other}/actions/merge", new { otherLeadId = third }, gone.GetProperty("version").GetString())).Response.StatusCode);

        // The address of the merged lead is free again for a new lead.
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(ann, "/api/v1/crm/leads", new { name = "New Eve", email = "eve.adams@example.test" })).Response.StatusCode);
    }

    [Fact]
    [Trait("requirement", "I2")]
    public async Task Score_entries_that_moved_in_a_merge_are_not_awarded_again_by_a_later_rule_run_and_a_merged_lead_can_still_be_erased()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(ann, "/api/v1/crm/rules", new { kind = "score", name = "Deployed", condition = new { trigger = "signal", signalKind = "first-deploy" }, action = new { points = 10 } })).Response.StatusCode);
        var (survivor, version) = await LeadAsync(ann, "Eve Adams", "eve@example.test");
        var (other, _) = await LeadAsync(ann, "E. Adams", "eve2@example.test");
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(ann, "/api/v1/crm/signals", new { kind = "first-deploy", externalId = "d1", leadId = other })).Response.StatusCode);
        Assert.Equal(10, (await GetAsync(ann, "/api/v1/crm/leads/" + other)).GetProperty("score").GetInt32());

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, $"/api/v1/crm/leads/{survivor}/actions/merge", new { otherLeadId = other }, version)).Response.StatusCode);
        Assert.Equal(10, (await GetAsync(ann, "/api/v1/crm/leads/" + survivor)).GetProperty("score").GetInt32());

        // The same signal again changes nothing; a new one awards once, to the survivor.
        await SendAsync(ann, "/api/v1/crm/signals", new { kind = "first-deploy", externalId = "d1", leadId = survivor });
        Assert.Equal(10, (await GetAsync(ann, "/api/v1/crm/leads/" + survivor)).GetProperty("score").GetInt32());
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(ann, "/api/v1/crm/signals", new { kind = "first-deploy", externalId = "d2", leadId = survivor })).Response.StatusCode);
        var score = await GetAsync(ann, $"/api/v1/crm/leads/{survivor}/score");
        Assert.Equal(20, score.GetProperty("score").GetInt32());
        Assert.Equal(2, score.GetProperty("entries").GetArrayLength());

        // A merged lead keeps its facts until it is erased; erasure works on it.
        Assert.Equal("E. Adams", (await GetAsync(ann, "/api/v1/crm/leads/" + other)).GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(ann, $"/api/v1/crm/leads/{other}/actions/erase", null)).Response.StatusCode);
        var erased = await GetAsync(ann, "/api/v1/crm/leads/" + other);
        Assert.Equal(JsonValueKind.Null, erased.GetProperty("email").ValueKind);
        Assert.Equal("merged", erased.GetProperty("status").GetString());

        // An erased lead cannot be merged (Crm.Leads.Erased).
        var (third, thirdVersion) = await LeadAsync(ann, "Third", "third@example.test");
        var (fourth, _) = await LeadAsync(ann, "Fourth", "fourth@example.test");
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(ann, $"/api/v1/crm/leads/{fourth}/actions/erase", null)).Response.StatusCode);
        var (refused, problem) = await SendAsync(ann, $"/api/v1/crm/leads/{third}/actions/merge", new { otherLeadId = fourth }, thirdVersion);
        Assert.Equal((HttpStatusCode)422, refused.StatusCode);
        Assert.Contains("Crm.Leads.Erased", problem.ToString(), StringComparison.Ordinal);
    }
}
