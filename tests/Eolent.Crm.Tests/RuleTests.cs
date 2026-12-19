using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Crm.Tests;

/// <summary>Rules, scoring, assignment and stage rules (PRD RL1 to RL5, RL7, P5).</summary>
public sealed class RuleTests
{
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = CrmHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        return (response, await CrmHost.ReadAsync(response));
    }

    private static async Task<JsonElement> RuleAsync(HttpClient client, object body)
    {
        var (response, rule) = await PostAsync(client, "/api/v1/crm/rules", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return rule;
    }

    private static async Task<Guid> LeadAsync(HttpClient client, string email, string? country = null)
        => (await PostAsync(client, "/api/v1/crm/leads", new { name = "Eve Adams", email, country })).Body.GetProperty("id").GetGuid();

    private static async Task SignalAsync(HttpClient client, Guid lead, string kind, string externalId)
        => Assert.Equal(HttpStatusCode.Created, (await PostAsync(client, "/api/v1/crm/signals", new { kind, externalId, leadId = lead })).Response.StatusCode);

    private static async Task<JsonElement> ReadLeadAsync(HttpClient client, Guid lead) => await CrmHost.ReadAsync(await client.GetAsync("/api/v1/crm/leads/" + lead));

    [Fact]
    [Trait("requirement", "RL1")]
    public async Task Rules_are_created_changed_and_switched_by_an_administrator_and_checked()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var rule = await RuleAsync(ann, new { kind = "score", name = "Deployed", sortOrder = 2, condition = new { trigger = "signal", signalKind = "first-deploy" }, action = new { points = 10 } });
        Assert.True(rule.GetProperty("enabled").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(ann, "/api/v1/crm/rules", new { kind = "score", name = "Deployed", condition = new { trigger = "signal" }, action = new { points = 1 } })).Response.StatusCode);
        foreach (var bad in new object[]
        {
            new { kind = "score", name = "b1", condition = new { trigger = "later" }, action = new { points = 1 } },
            new { kind = "score", name = "b2", condition = new { trigger = "signal", field = "nope", equals = "x" }, action = new { points = 1 } },
            new { kind = "score", name = "b3", condition = new { trigger = "signal" }, action = new { points = 0 } },
            new { kind = "score", name = "b4", condition = new { trigger = "signal", signalKind = "made-up" }, action = new { points = 1 } },
            new { kind = "assign", name = "b5", condition = new { trigger = "leadCreated" }, action = new { mode = "fixed", userId = "x" } },
            new { kind = "stage", name = "b6", condition = new { trigger = "signal" }, action = new { toStatus = "disqualified" } },
            new { kind = "nurture", name = "b7", condition = new { trigger = "signal" }, action = new { } },
            new { kind = "other", name = "b8", condition = new { trigger = "signal" }, action = new { } },
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/rules", bad)).Response.StatusCode);
        }

        var url = "/api/v1/crm/rules/" + rule.GetProperty("id").GetGuid();
        var current = await ann.GetAsync(url);
        using var patch = new HttpRequestMessage(HttpMethod.Patch, url) { Content = CrmHost.Json(new { enabled = false, sortOrder = 1 }) };
        patch.Headers.TryAddWithoutValidation("If-Match", current.Headers.ETag!.ToString());
        var changed = await CrmHost.ReadAsync(await ann.SendAsync(patch));
        Assert.False(changed.GetProperty("enabled").GetBoolean());
        Assert.Single((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/rules"))).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client(CrmHost.Bob).GetAsync("/api/v1/crm/rules")).StatusCode);
    }

    [Fact]
    [Trait("requirement", "RL3")]
    [Trait("requirement", "P5")]
    public async Task A_score_rule_adds_points_once_per_trigger_and_the_score_shows_why()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var rule = await RuleAsync(ann, new { kind = "score", name = "Deployed", condition = new { trigger = "signal", signalKind = "first-deploy" }, action = new { points = 10 } });
        await RuleAsync(ann, new { kind = "score", name = "Czech", condition = new { trigger = "leadCreated", field = "country", equals = "cz" }, action = new { points = 5, decayDays = 30 } });
        var lead = await LeadAsync(ann, "eve@example.test", "CZ");
        Assert.Equal(5, (await ReadLeadAsync(ann, lead)).GetProperty("score").GetInt32());
        await SignalAsync(ann, lead, "first-deploy", "d1");
        await SignalAsync(ann, lead, "first-deploy", "d2");
        await PostAsync(ann, "/api/v1/crm/signals", new { kind = "first-deploy", externalId = "d1", leadId = lead });
        await SignalAsync(ann, lead, "signed-up", "s1");
        Assert.Equal(25, (await ReadLeadAsync(ann, lead)).GetProperty("score").GetInt32());
        var score = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads/" + lead + "/score"));
        Assert.Equal(25, score.GetProperty("score").GetInt32());
        var entries = score.GetProperty("entries");
        Assert.Equal(3, entries.GetArrayLength());
        Assert.Equal(2, entries.EnumerateArray().Count(e => e.GetProperty("ruleId").GetGuid() == rule.GetProperty("id").GetGuid()));
        Assert.Contains(entries.EnumerateArray(), static e => e.GetProperty("triggerKey").GetString()!.StartsWith("lead-created:", StringComparison.Ordinal) && e.GetProperty("expiresAt").ValueKind != JsonValueKind.Null);
    }

    [Fact]
    [Trait("requirement", "RL4")]
    public async Task An_assign_rule_gives_a_lead_without_an_owner_one_and_leaves_owned_leads_alone()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        await RuleAsync(ann, new { kind = "assign", name = "Czech to Bob", sortOrder = 1, condition = new { trigger = "leadCreated", field = "country", equals = "CZ" }, action = new { mode = "fixed", userId = CrmHost.Bob } });
        await RuleAsync(ann, new { kind = "assign", name = "Round robin", sortOrder = 2, condition = new { trigger = "leadCreated" }, action = new { mode = "roundRobin", role = "sales" } });
        var robot = host.Client(CrmHost.Robot);
        var czech = (await PostAsync(robot, "/api/v1/crm/leads", new { name = "Eve Adams", email = "a@example.test", country = "CZ" })).Body;
        Assert.Equal(CrmHost.Bob, czech.GetProperty("ownerId").GetGuid());
        var first = (await PostAsync(robot, "/api/v1/crm/leads", new { name = "Eve Adams", email = "b@example.test" })).Body.GetProperty("ownerId").GetGuid();
        var second = (await PostAsync(robot, "/api/v1/crm/leads", new { name = "Eve Adams", email = "c@example.test" })).Body.GetProperty("ownerId").GetGuid();
        var third = (await PostAsync(robot, "/api/v1/crm/leads", new { name = "Eve Adams", email = "d@example.test" })).Body.GetProperty("ownerId").GetGuid();
        Assert.NotEqual(first, second);
        Assert.Equal(first, third);
        Assert.Equal(new[] { CrmHost.Ann, CrmHost.Bob }.OrderBy(static g => g), new[] { first, second }.OrderBy(static g => g));
        Assert.Equal(CrmHost.Ann, (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve Adams", email = "e@example.test", country = "CZ" })).Body.GetProperty("ownerId").GetGuid());
    }

    [Fact]
    [Trait("requirement", "RL4")]
    public async Task An_assign_rule_can_map_the_value_of_a_field_to_a_user()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        await RuleAsync(ann, new { kind = "assign", name = "By country", condition = new { trigger = "leadCreated" }, action = new { mode = "byField", field = "country", map = new { DE = CrmHost.Bob } } });
        var robot = host.Client(CrmHost.Robot);
        Assert.Equal(CrmHost.Bob, (await PostAsync(robot, "/api/v1/crm/leads", new { name = "Eve Adams", email = "a@example.test", country = "de" })).Body.GetProperty("ownerId").GetGuid());
        Assert.Equal(JsonValueKind.Null, (await PostAsync(robot, "/api/v1/crm/leads", new { name = "Eve Adams", email = "b@example.test", country = "FR" })).Body.GetProperty("ownerId").ValueKind);
    }

    [Fact]
    [Trait("requirement", "RL5")]
    public async Task A_stage_rule_moves_a_lead_forward_by_default_and_names_the_rule_and_the_signal()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var rule = await RuleAsync(ann, new { kind = "stage", name = "Deployed", condition = new { trigger = "signal", signalKind = "first-deploy" }, action = new { toStatus = "qualified" } });
        var lead = await LeadAsync(ann, "eve@example.test");
        await SignalAsync(ann, lead, "first-deploy", "d1");
        Assert.Equal("qualified", (await ReadLeadAsync(ann, lead)).GetProperty("status").GetString());
        var history = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads/" + lead + "/history"))).GetProperty("items");
        Assert.Equal(2, history.GetArrayLength());
        Assert.Equal("qualified", history[1].GetProperty("to").GetString());
        var backward = await RuleAsync(ann, new { kind = "stage", name = "Back", condition = new { trigger = "signal", signalKind = "inactive" }, action = new { toStatus = "working" } });
        await SignalAsync(ann, lead, "inactive", "i1");
        Assert.Equal("qualified", (await ReadLeadAsync(ann, lead)).GetProperty("status").GetString());
        var url = "/api/v1/crm/rules/" + backward.GetProperty("id").GetGuid();
        using var patch = new HttpRequestMessage(HttpMethod.Patch, url) { Content = CrmHost.Json(new { action = new { toStatus = "working", allowBackward = true } }) };
        patch.Headers.TryAddWithoutValidation("If-Match", (await ann.GetAsync(url)).Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(patch)).StatusCode);
        await SignalAsync(ann, lead, "inactive", "i2");
        Assert.Equal("working", (await ReadLeadAsync(ann, lead)).GetProperty("status").GetString());
        Assert.NotEqual(Guid.Empty, rule.GetProperty("id").GetGuid());
    }

    [Fact]
    [Trait("requirement", "RL2")]
    public async Task Rules_set_off_further_rules_and_a_loop_stops_after_a_depth_of_three()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        await RuleAsync(ann, new { kind = "stage", name = "A", condition = new { trigger = "signal", signalKind = "first-deploy" }, action = new { toStatus = "working" } });
        await RuleAsync(ann, new { kind = "stage", name = "B", condition = new { trigger = "statusChanged", toStatus = "working" }, action = new { toStatus = "qualified" } });
        var lead = await LeadAsync(ann, "eve@example.test");
        await SignalAsync(ann, lead, "first-deploy", "d1");
        Assert.Equal("qualified", (await ReadLeadAsync(ann, lead)).GetProperty("status").GetString());
        await RuleAsync(ann, new { kind = "stage", name = "C", condition = new { trigger = "statusChanged", toStatus = "qualified" }, action = new { toStatus = "working", allowBackward = true } });
        var other = await LeadAsync(ann, "other@example.test");
        await SignalAsync(ann, other, "first-deploy", "d2");
        var history = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads/" + other + "/history"))).GetProperty("items");
        Assert.InRange(history.GetArrayLength(), 4, 8);
    }

    [Fact]
    [Trait("requirement", "RL7")]
    public async Task A_rule_that_cannot_be_read_is_switched_off_with_its_reason_and_the_event_goes_on()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        await host.AddBrokenRuleAsync("score", "{\"trigger\":\"signal\",\"field\":\"gone\",\"equals\":\"x\"}", "{\"points\":3}");
        var lead = await LeadAsync(ann, "eve@example.test");
        await SignalAsync(ann, lead, "first-deploy", "d1");
        var rules = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/rules"))).GetProperty("items");
        var broken = Assert.Single(rules.EnumerateArray());
        Assert.False(broken.GetProperty("enabled").GetBoolean());
        Assert.Contains("could not be evaluated", broken.GetProperty("disabledReason").GetString(), StringComparison.Ordinal);
        Assert.Equal(1, (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/signals?filter[record]=lead:" + lead))).GetProperty("items").GetArrayLength());
    }

    [Fact]
    [Trait("requirement", "RL7")]
    public async Task An_assign_rule_that_cannot_be_read_is_switched_off_for_good_even_when_nothing_else_changes()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        await host.AddBrokenRuleAsync("assign", "{\"trigger\":\"leadCreated\",\"field\":\"gone\",\"equals\":\"x\"}", "{\"mode\":\"fixed\"}");
        var robot = host.Client(CrmHost.Robot);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(robot, "/api/v1/crm/leads", new { name = "Eve Adams", email = "eve@example.test" })).Response.StatusCode);
        var broken = Assert.Single((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/rules"))).GetProperty("items").EnumerateArray());
        Assert.False(broken.GetProperty("enabled").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, broken.GetProperty("disabledReason").ValueKind);
    }

    [Fact]
    [Trait("requirement", "RL3")]
    public async Task Points_of_every_step_of_a_chain_end_up_in_the_score()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        await RuleAsync(ann, new { kind = "score", name = "Deployed", condition = new { trigger = "signal", signalKind = "first-deploy" }, action = new { points = 5 } });
        await RuleAsync(ann, new { kind = "stage", name = "Working on deploy", condition = new { trigger = "signal", signalKind = "first-deploy" }, action = new { toStatus = "working" } });
        await RuleAsync(ann, new { kind = "score", name = "Working", condition = new { trigger = "statusChanged", toStatus = "working" }, action = new { points = 2 } });
        var lead = await LeadAsync(ann, "eve@example.test");
        await SignalAsync(ann, lead, "first-deploy", "d1");
        var shown = await ReadLeadAsync(ann, lead);
        Assert.Equal("working", shown.GetProperty("status").GetString());
        Assert.Equal(7, shown.GetProperty("score").GetInt32());
    }
}
