using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Crm.Tests;

/// <summary>What other modules use of the CRM (PRD K1, S2, A5).</summary>
public sealed class ContractsTests
{
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = CrmHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        return (response, await CrmHost.ReadAsync(response));
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task Another_module_logs_an_activity_and_reads_the_timeline_of_a_record_with_a_signal_on_it()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve Adams", email = "eve@example.test" })).Body.GetProperty("id").GetGuid();
        var (logged, _) = await PostAsync(ann, "/test/crm/log", new { kind = "lead", id = lead, activityKind = "note", subject = "Seen at the fair" });
        Assert.Equal(HttpStatusCode.OK, logged.StatusCode);
        await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "s1", leadId = lead, data = new { secret = "x" } });
        var timeline = await ann.GetAsync($"/test/crm/timeline?kind=lead&id={lead}&limit=10");
        Assert.Equal(HttpStatusCode.OK, timeline.StatusCode);
        var text = await timeline.Content.ReadAsStringAsync();
        Assert.Contains("Seen at the fair", text, StringComparison.Ordinal);
        Assert.Contains("\"type\":\"signal\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync($"/test/crm/timeline?kind=nope&id={lead}&limit=10")).StatusCode);
        var viaHttp = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/timeline?filter[record]=lead:" + lead))).GetProperty("items");
        Assert.Contains(viaHttp.EnumerateArray(), static i => i.GetProperty("type").GetString() == "signal");

        // Only the kinds of records with an id are logged on, and a caller without Crm.Signals.Read gets no signals, on the facade as on HTTP.
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/test/crm/log", new { kind = "external", id = lead, activityKind = "note", subject = "x" })).Response.StatusCode);
        var dan = host.Client(CrmHost.Dan);
        Assert.DoesNotContain("\"type\":\"signal\"", await (await dan.GetAsync($"/test/crm/timeline?kind=lead&id={lead}&limit=10")).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain(
            (await CrmHost.ReadAsync(await dan.GetAsync("/api/v1/crm/timeline?filter[record]=lead:" + lead))).GetProperty("items").EnumerateArray(),
            static i => i.GetProperty("type").GetString() == "signal");
    }

    [Fact]
    [Trait("requirement", "S2")]
    public async Task Signals_and_status_changes_at_the_same_time_page_without_gaps_or_repeats()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve Adams", email = "eve@example.test" })).Body.GetProperty("id").GetGuid();
        for (var i = 0; i < 4; i++)
        {
            await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "s" + i, leadId = lead });
        }

        var seen = new System.Collections.Generic.List<Guid>();
        string? cursor = null;
        do
        {
            var page = await CrmHost.ReadAsync(await ann.GetAsync($"/api/v1/crm/timeline?filter[record]=lead:{lead}&limit=2" + (cursor is null ? string.Empty : "&cursor=" + Uri.EscapeDataString(cursor))));
            foreach (var item in page.GetProperty("items").EnumerateArray())
            {
                seen.Add(item.GetProperty("id").GetGuid());
            }

            cursor = page.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (cursor is not null);
        Assert.Equal(seen.Count, new System.Collections.Generic.HashSet<Guid>(seen).Count);
        Assert.Equal(5, seen.Count);
    }

    [Fact]
    [Trait("requirement", "AU2")]
    public async Task A_tenant_sees_none_of_the_leads_signals_or_rules_of_another()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var other = host.ClientOfTenantB();
        var lead = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve Adams", email = "eve@example.test" })).Body.GetProperty("id").GetGuid();
        await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "s1", leadId = lead });
        await PostAsync(ann, "/api/v1/crm/rules", new { kind = "score", name = "Deployed", condition = new { trigger = "signal" }, action = new { points = 1 } });
        await PostAsync(ann, "/api/v1/crm/consent", new { address = "eve@example.test", purpose = "newsletter" });
        Assert.Empty((await CrmHost.ReadAsync(await other.GetAsync("/api/v1/crm/leads"))).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync("/api/v1/crm/leads/" + lead)).StatusCode);
        Assert.Empty((await CrmHost.ReadAsync(await other.GetAsync("/api/v1/crm/signals"))).GetProperty("items").EnumerateArray());
        Assert.Empty((await CrmHost.ReadAsync(await other.GetAsync("/api/v1/crm/rules"))).GetProperty("items").EnumerateArray());
        Assert.Empty((await CrmHost.ReadAsync(await other.GetAsync("/api/v1/crm/consent?address=eve@example.test"))).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(other, $"/api/v1/crm/leads/{lead}/actions/erase", new { })).Response.StatusCode);
    }

    [Fact]
    [Trait("requirement", "X2")]
    public async Task A_create_repeated_with_the_same_idempotency_key_has_one_effect()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var key = Guid.NewGuid().ToString();
        async Task<(HttpStatusCode Status, Guid Id)> Once(string url, object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = CrmHost.Json(body) };
            request.Headers.Add("Idempotency-Key", key);
            var response = await ann.SendAsync(request);
            return (response.StatusCode, (await CrmHost.ReadAsync(response)).GetProperty("id").GetGuid());
        }

        var first = await Once("/api/v1/crm/leads", new { name = "Eve Adams", email = "eve@example.test" });
        var replay = await Once("/api/v1/crm/leads", new { name = "Eve Adams", email = "eve@example.test" });
        Assert.Equal(first, replay);
        key = Guid.NewGuid().ToString();
        var second = await Once("/api/v1/crm/activities", new { kind = "note", subject = "Once", ownerId = CrmHost.Ann, links = new[] { new { kind = "lead", recordId = first.Id } } });
        var again = await Once("/api/v1/crm/activities", new { kind = "note", subject = "Once", ownerId = CrmHost.Ann, links = new[] { new { kind = "lead", recordId = first.Id } } });
        Assert.Equal(second.Id, again.Id);
        Assert.Single((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/activities?filter[record]=lead:" + first.Id))).GetProperty("items").EnumerateArray());
        key = Guid.NewGuid().ToString();
        var signal = await Once("/api/v1/crm/signals", new { kind = "signed-up", externalId = "i1", leadId = first.Id });
        Assert.Equal(signal.Id, (await Once("/api/v1/crm/signals", new { kind = "signed-up", externalId = "i1", leadId = first.Id })).Id);
        // The same key with another body is not the same request: the key, not the signal's own externalId, decides, so it is refused and no second signal appears.
        using var other = new HttpRequestMessage(HttpMethod.Post, "/api/v1/crm/signals") { Content = CrmHost.Json(new { kind = "signed-up", externalId = "i2", leadId = first.Id }) };
        other.Headers.Add("Idempotency-Key", key);
        Assert.True((int)(await ann.SendAsync(other)).StatusCode is >= 400 and < 500);
        Assert.Single((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/signals"))).GetProperty("items").EnumerateArray());
        Assert.Single((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads"))).GetProperty("items").EnumerateArray());
    }

    [Fact]
    [Trait("requirement", "A4")]
    public async Task An_open_opportunity_without_a_next_step_to_come_is_flagged_and_the_list_can_be_filtered_to_those()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var company = await host.CreateCompanyAsync("Acme");
        async Task<Guid> OpportunityAsync(string name) => (await PostAsync(ann, "/api/v1/crm/opportunities", new { name, companyId = company })).Body.GetProperty("id").GetGuid();
        var bare = await OpportunityAsync("Bare");
        var planned = await OpportunityAsync("Planned");
        var overdue = await OpportunityAsync("Overdue");
        var done = await OpportunityAsync("Done");
        async Task TaskAsync(Guid opportunity, DateTimeOffset due)
            => Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, "/api/v1/crm/activities", new { kind = "task", subject = "Call", ownerId = CrmHost.Ann, dueAt = due, links = new[] { new { kind = "opportunity", recordId = opportunity } } })).Response.StatusCode);
        await TaskAsync(planned, DateTimeOffset.UtcNow.AddDays(2));
        await TaskAsync(overdue, DateTimeOffset.UtcNow.AddDays(-2));
        await TaskAsync(done, DateTimeOffset.UtcNow.AddDays(1));
        var flagged = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/opportunities?filter[flagged]=true"))).GetProperty("items");
        Assert.Equal(new[] { bare, overdue }.OrderBy(static g => g), flagged.EnumerateArray().Select(static o => o.GetProperty("id").GetGuid()).OrderBy(static g => g));
        var all = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/opportunities"))).GetProperty("items").EnumerateArray().ToDictionary(static o => o.GetProperty("id").GetGuid());
        Assert.False(all[planned].GetProperty("flagged").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, all[planned].GetProperty("nextStepAt").ValueKind);
        Assert.True(all[bare].GetProperty("flagged").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync("/api/v1/crm/opportunities?filter[flagged]=maybe")).StatusCode);
    }
}
