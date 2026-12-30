using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Modules;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
    [Trait("requirement", "K1")]
    public async Task The_facade_shows_another_tenant_nothing_and_refuses_to_log_on_a_record_that_does_not_exist()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve Adams", email = "eve@example.test" })).Body.GetProperty("id").GetGuid();
        await PostAsync(ann, "/test/crm/log", new { kind = "lead", id = lead, activityKind = "note", subject = "Mine" });
        var other = host.ClientOfTenantB();
        Assert.Equal("[]", (await (await other.GetAsync($"/test/crm/timeline?kind=lead&id={lead}&limit=10")).Content.ReadAsStringAsync()).Trim());
        Assert.Empty((await CrmHost.ReadAsync(await other.GetAsync("/api/v1/crm/timeline?filter[record]=lead:" + lead))).GetProperty("items").EnumerateArray());
        foreach (var kind in new[] { "lead", "person", "company", "opportunity" })
        {
            var status = (int)(await PostAsync(ann, "/test/crm/log", new { kind, id = Guid.NewGuid(), activityKind = "note", subject = "Nobody" })).Response.StatusCode;
            Assert.True(status is >= 400 and < 500, kind);
        }
    }

    [Fact]
    [Trait("requirement", "S2")]
    public async Task A_timeline_of_activities_status_changes_stage_changes_and_signals_with_mixed_times_pages_in_order_without_gaps()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve Adams", email = "eve@example.test" })).Body.GetProperty("id").GetGuid();
        await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "old", leadId = lead, occurredAt = "2020-01-01T10:00:00Z" });
        await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "mid", leadId = lead, occurredAt = "2025-06-01T10:00:00Z" });
        await PostAsync(ann, "/api/v1/crm/signals", new { kind = "signed-up", externalId = "future", leadId = lead, occurredAt = "2031-01-01T10:00:00Z" });
        await PostAsync(ann, "/test/crm/log", new { kind = "lead", id = lead, activityKind = "note", subject = "Now" });
        var leadItems = await PageAsync(ann, "lead:" + lead);
        Assert.Equal(5, leadItems.Count);
        Assert.Equal(3, leadItems.Count(static i => i.Type == "signal"));
        Assert.Equal("signal", leadItems[0].Type);
        Assert.Equal("signal", leadItems[^1].Type);

        var company = await host.CreateCompanyAsync("Acme");
        var (_, deal) = await PostAsync(ann, "/api/v1/crm/opportunities", new { name = "Deal", companyId = company, value = 100, currency = "EUR" });
        var id = deal.GetProperty("id").GetGuid();
        var pipelines = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/pipelines"))).GetProperty("items").EnumerateArray().Single(static p => p.GetProperty("name").GetString() == "sales");
        var qualified = pipelines.GetProperty("stages").EnumerateArray().Single(static s => s.GetProperty("name").GetString() == "qualified").GetProperty("id").GetGuid();
        using (var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/crm/opportunities/{id}/actions/set-stage") { Content = CrmHost.Json(new { stageId = qualified }) })
        {
            request.Headers.TryAddWithoutValidation("If-Match", "\"" + deal.GetProperty("version").GetString() + "\"");
            Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(request)).StatusCode);
        }

        await PostAsync(ann, "/test/crm/log", new { kind = "opportunity", id, activityKind = "note", subject = "On the deal" });
        var dealItems = await PageAsync(ann, "opportunity:" + id);
        Assert.Contains(dealItems, static i => i.Type == "opportunityStage");
        Assert.Contains(dealItems, static i => i.Type == "activity");

        static void InOrder(System.Collections.Generic.List<(string Type, Guid Id, DateTimeOffset At)> items)
        {
            Assert.Equal(items.Count, items.Select(static i => i.Id).Distinct().Count());
            Assert.Equal(items.OrderByDescending(static i => i.At).Select(static i => i.At), items.Select(static i => i.At));
        }

        InOrder(leadItems);
        InOrder(dealItems);
    }

    private static async Task<System.Collections.Generic.List<(string Type, Guid Id, DateTimeOffset At)>> PageAsync(HttpClient client, string record)
    {
        var all = new System.Collections.Generic.List<(string, Guid, DateTimeOffset)>();
        string? cursor = null;
        do
        {
            var page = await CrmHost.ReadAsync(await client.GetAsync($"/api/v1/crm/timeline?filter[record]={record}&limit=2" + (cursor is null ? string.Empty : "&cursor=" + Uri.EscapeDataString(cursor))));
            all.AddRange(page.GetProperty("items").EnumerateArray().Select(static i => (i.GetProperty("type").GetString()!, i.GetProperty("id").GetGuid(), i.GetProperty("at").GetDateTimeOffset())));
            cursor = page.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (cursor is not null);
        return all;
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
        var pastMeeting = await OpportunityAsync("PastMeeting");
        var futureMeeting = await OpportunityAsync("FutureMeeting");
        var lost = await OpportunityAsync("Lost");
        async Task<JsonElement> TaskAsync(Guid opportunity, DateTimeOffset due)
        {
            var (response, body) = await PostAsync(ann, "/api/v1/crm/activities", new { kind = "task", subject = "Call", ownerId = CrmHost.Ann, dueAt = due, links = new[] { new { kind = "opportunity", recordId = opportunity } } });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return body;
        }

        async Task MeetingAsync(Guid opportunity, DateTimeOffset starts)
            => Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, "/api/v1/crm/activities", new { kind = "meeting", subject = "Demo", startsAt = starts, endsAt = starts.AddHours(1), links = new[] { new { kind = "opportunity", recordId = opportunity } } })).Response.StatusCode);
        await TaskAsync(planned, DateTimeOffset.UtcNow.AddDays(2));
        await TaskAsync(overdue, DateTimeOffset.UtcNow.AddDays(-2));
        var doneTask = await TaskAsync(done, DateTimeOffset.UtcNow.AddDays(1));
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/crm/activities/" + doneTask.GetProperty("id").GetGuid() + "/actions/set-done") { Content = CrmHost.Json(new { done = true }) })
        {
            request.Headers.TryAddWithoutValidation("If-Match", "\"" + doneTask.GetProperty("version").GetString() + "\"");
            Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(request)).StatusCode);
        }

        await MeetingAsync(pastMeeting, DateTimeOffset.UtcNow.AddDays(-1));
        await MeetingAsync(futureMeeting, DateTimeOffset.UtcNow.AddDays(3));

        await TaskAsync(lost, DateTimeOffset.UtcNow.AddDays(4));
        // An opportunity moved to a closed stage is neither flagged in the list nor in the filter, whatever its steps.
        var sales = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/pipelines"))).GetProperty("items").EnumerateArray().Single(static p => p.GetProperty("name").GetString() == "sales");
        var lostStage = sales.GetProperty("stages").EnumerateArray().Single(static s => s.GetProperty("name").GetString() == "lost").GetProperty("id").GetGuid();
        var lostView = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/opportunities/" + lost));
        using (var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/crm/opportunities/{lost}/actions/set-stage") { Content = CrmHost.Json(new { stageId = lostStage, lostReason = "price" }) })
        {
            request.Headers.TryAddWithoutValidation("If-Match", "\"" + lostView.GetProperty("version").GetString() + "\"");
            Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(request)).StatusCode);
        }

        var flagged = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/opportunities?filter[flagged]=true"))).GetProperty("items");
        Assert.Equal(new[] { bare, overdue, done, pastMeeting }.OrderBy(static g => g), flagged.EnumerateArray().Select(static o => o.GetProperty("id").GetGuid()).OrderBy(static g => g));
        var all = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/opportunities"))).GetProperty("items").EnumerateArray().ToDictionary(static o => o.GetProperty("id").GetGuid());
        Assert.False(all[planned].GetProperty("flagged").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, all[planned].GetProperty("nextStepAt").ValueKind);
        Assert.True(all[bare].GetProperty("flagged").GetBoolean());
        Assert.True(all[done].GetProperty("flagged").GetBoolean());
        Assert.True(all[pastMeeting].GetProperty("flagged").GetBoolean());
        Assert.False(all[futureMeeting].GetProperty("flagged").GetBoolean());
        Assert.False(all[lost].GetProperty("flagged").GetBoolean());
        Assert.Equal(JsonValueKind.Null, all[lost].GetProperty("nextStepAt").ValueKind);

        // Without Crm.Activities.Read the next step is not shown and the flag filter is refused.
        var viewer = host.Client(CrmHost.OpportunitiesOnly);
        var seen = (await CrmHost.ReadAsync(await viewer.GetAsync("/api/v1/crm/opportunities"))).GetProperty("items").EnumerateArray().ToList();
        Assert.NotEmpty(seen);
        Assert.All(seen, static o => Assert.Equal(JsonValueKind.Null, o.GetProperty("nextStepAt").ValueKind));
        Assert.All(seen, static o => Assert.Equal(JsonValueKind.Null, o.GetProperty("flagged").ValueKind));
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/v1/crm/opportunities?filter[flagged]=true")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync("/api/v1/crm/opportunities?filter[flagged]=maybe")).StatusCode);
    }

    private sealed class FixedScorer : Eolent.Crm.Application.ILeadScorer
    {
        public Task<IReadOnlyList<Eolent.Crm.Application.ScoreAward>> ScoreAsync(Eolent.Crm.Application.ScoringContext context, System.Threading.CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Eolent.Crm.Application.ScoreAward>>(context.Rules.Count == 0 ? [] : [new Eolent.Crm.Application.ScoreAward(context.Rules[0].Id, 7)]);
    }

    private sealed class BobAssigns : Eolent.Crm.Application.IAssignmentRule
    {
        public Task<Guid?> ChooseOwnerAsync(Eolent.Crm.Domain.Lead lead, System.Threading.CancellationToken cancellationToken) => Task.FromResult<Guid?>(CrmHost.Bob);
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task A_module_takes_turns_in_a_pool_of_its_own_and_a_rolled_back_turn_assigns_nobody()
    {
        await using var host = new CrmHost();
        var a = Guid.Parse("00000000-0000-4000-8000-00000000000a");
        var b = Guid.Parse("00000000-0000-4000-8000-00000000000b");
        var c = Guid.Parse("00000000-0000-4000-8000-00000000000c");
        var team = new[] { c, a, b };
        var order = new List<Guid?>();
        for (var i = 0; i < 6; i++)
        {
            order.Add(await host.NextAssigneeAsync("helpdesk", "team-1", team));
        }

        // A person never assigned comes first (by id), then the one assigned longest ago.
        Assert.Equal([a, b, c, a, b, c], order);

        // A new member is never assigned, so is next; the pool of another module, or of another name, is separate.
        var d = Guid.Parse("00000000-0000-4000-8000-00000000000d");
        Assert.Equal(d, await host.NextAssigneeAsync("helpdesk", "team-1", [a, b, c, d]));
        Assert.Equal(a, await host.NextAssigneeAsync("sales-desk", "team-1", team));
        Assert.Equal(a, await host.NextAssigneeAsync("helpdesk", "team-2", team));

        // The turn is saved with the caller's unit of work: without the commit nobody was assigned.
        Assert.Equal(a, await host.NextAssigneeAsync("helpdesk", "team-3", team, commit: false));
        Assert.Equal(a, await host.NextAssigneeAsync("helpdesk", "team-3", team));
        Assert.Null(await host.NextAssigneeAsync("helpdesk", "team-4", []));

        // Several turns in one unit of work: the second sees the first, and the unit saves (no duplicate row for a person).
        Assert.Equal([a, b, c, a], await host.NextAssigneesInOneUnitAsync("helpdesk", "team-5", team, 4));
        Assert.Equal(b, await host.NextAssigneeAsync("helpdesk", "team-5", team));

        // Names: lower-case letters, digits and hyphens; "crm" and the CRM's field prefixes are reserved.
        Assert.Throws<ArgumentException>(() => host.ClientOf("crm"));
        Assert.Throws<ArgumentException>(() => host.ClientOf("lead"));
        Assert.Throws<ArgumentException>(() => host.ClientOf("Help Desk"));
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task A_module_prepares_a_template_for_a_recipient_with_its_own_fields_and_a_missing_field_refuses()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve Adams", email = "eve@example.test", language = "cs" })).Body.GetProperty("id").GetGuid();
        var en = (await PostAsync(ann, "/api/v1/crm/email-templates", new { name = "Ticket", language = "en", subject = "Ticket {{helpdesk.number}}", body = "Hello {{lead.name}}, your ticket {{helpdesk.number}} is {{helpdesk.state}}." })).Body.GetProperty("id").GetGuid();
        await PostAsync(ann, "/api/v1/crm/email-templates", new { name = "Ticket", language = "cs", subject = "Tiket {{helpdesk.number}}", body = "Dobrý den {{lead.name}}, tiket {{helpdesk.number}} je {{helpdesk.state}}." });
        var fields = new { number = "T-42", state = "open" };

        // Another module's field is accepted in a template, but the CRM's own, unknown ones are not.
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/email-templates", new { name = "Bad", language = "en", subject = "{{crm.x}}", body = "x" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/email-templates", new { name = "Bad2", language = "en", subject = "{{lead.phone}}", body = "x" })).Response.StatusCode);

        // The template of the recipient's language is used, with the CRM's fields about the recipient and the module's own.
        var (ok, body) = await PostAsync(ann, "/test/crm/render", new { module = "helpdesk", templateId = en, kind = "lead", id = lead, fields = new Dictionary<string, string> { ["helpdesk.number"] = fields.number, ["helpdesk.state"] = fields.state } });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("Tiket T-42", body.GetProperty("subject").GetString());
        Assert.Equal("Dobrý den Eve Adams, tiket T-42 je open.", body.GetProperty("body").GetString());
        Assert.Equal("cs", body.GetProperty("language").GetString());

        // A field with no value refuses; a module cannot fill another module's or the CRM's fields; a template sent from a record (no values for the module's fields) is refused; nothing was logged.
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/test/crm/render", new { module = "helpdesk", templateId = en, kind = "lead", id = lead, fields = new Dictionary<string, string> { ["helpdesk.number"] = "T-1" } })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/test/crm/render", new { module = "helpdesk", templateId = en, kind = "lead", id = lead, fields = new Dictionary<string, string> { ["helpdesk.number"] = "T-1", ["helpdesk.state"] = "x", ["lead.name"] = "Mallory" } })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/emails", new { templateId = en, recipients = new[] { new { kind = "lead", id = lead } } })).Response.StatusCode);
        Assert.Equal(0, (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/timeline?filter[record]=lead:" + lead))).GetProperty("items").EnumerateArray().Count(static i => i.GetProperty("kind").GetString() == "email"));

        // An erased lead is no recipient.
        var gone = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Gone Away", email = "gone@example.test" })).Body.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await ann.PostAsync($"/api/v1/crm/leads/{gone}/actions/erase", CrmHost.Json(new { }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/test/crm/render", new { module = "helpdesk", templateId = en, kind = "lead", id = gone, fields = new Dictionary<string, string> { ["helpdesk.number"] = "T-1", ["helpdesk.state"] = "x" } })).Response.StatusCode);

        // A person needs Crm.Email.Send; the system (no caller: a webhook, a job) does not, but its fields are checked the same way.
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(host.Client(CrmHost.Dan), "/test/crm/render", new { module = "helpdesk", templateId = en, kind = "lead", id = lead, fields = new Dictionary<string, string> { ["helpdesk.number"] = "T-1", ["helpdesk.state"] = "x" } })).Response.StatusCode);
        var system = await host.RenderAsSystemAsync("helpdesk", en, "lead", lead, new Dictionary<string, string> { ["helpdesk.number"] = "T-7", ["helpdesk.state"] = "new" });
        Assert.Equal("Tiket T-7", system.Subject);
        await Assert.ThrowsAsync<Eolent.Kernel.Errors.EolentValidationException>(() => host.RenderAsSystemAsync("helpdesk", en, "lead", lead, new Dictionary<string, string> { ["helpdesk.number"] = "T-7", ["helpdesk.state"] = "x", ["lead.name"] = "Mallory" }));
    }

    [Fact]
    [Trait("requirement", "K2")]
    public async Task A_module_replaces_the_scorer_and_decides_the_owner_through_the_extension_points()
    {
        await using var host = new CrmHost(static services =>
        {
            services.AddScoped<Eolent.Crm.Application.ILeadScorer, FixedScorer>();
            services.AddScoped<Eolent.Crm.Application.IAssignmentRule, BobAssigns>();
        });
        var ann = host.Client(CrmHost.Ann);
        await PostAsync(ann, "/api/v1/crm/rules", new { kind = "score", name = "Deployed", condition = new { trigger = "signal", signalKind = "first-deploy" }, action = new { points = 1 } });
        var lead = (await PostAsync(host.Client(CrmHost.Robot), "/api/v1/crm/leads", new { name = "Eve Adams", email = "eve@example.test" })).Body;
        Assert.Equal(CrmHost.Bob, lead.GetProperty("ownerId").GetGuid());
        await PostAsync(ann, "/api/v1/crm/signals", new { kind = "first-deploy", externalId = "d1", leadId = lead.GetProperty("id").GetGuid() });
        var score = await CrmHost.ReadAsync(await ann.GetAsync($"/api/v1/crm/leads/{lead.GetProperty("id").GetGuid()}"));
        // 7 points for the creation and 7 for the signal from the module's scorer; the rule's own point never counts.
        Assert.Equal(14, score.GetProperty("score").GetInt32());
    }

    [Fact]
    [Trait("requirement", "K3")]
    public async Task An_application_without_the_module_starts_and_the_contract_is_not_there()
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddEolent(static modules => modules.AddModule(new Eolent.Audit.Api.AuditModule()));
        await using var app = builder.Build();
        await app.StartAsync();
        Assert.Null(app.Services.GetService<Eolent.Crm.Contracts.ICrm>());
        await app.StopAsync();
    }

    [Fact]
    [Trait("requirement", "K4")]
    public async Task The_module_reads_parties_through_their_contracts_and_maps_none_of_their_tables()
    {
        // Of the Parties assemblies only the Contracts are referenced (names, so no other Parties assembly can be added unnoticed).
        foreach (var assembly in new[] { typeof(Eolent.Crm.Contracts.ICrm), typeof(Eolent.Crm.Application.LeadService), typeof(Eolent.Crm.Infrastructure.EfMailboxStore), typeof(Eolent.Crm.Api.CrmModule) }.Select(static t => t.Assembly))
        {
            Assert.All(assembly.GetReferencedAssemblies().Select(static r => r.Name!).Where(static n => n.StartsWith("Eolent.Parties", StringComparison.Ordinal)), static n => Assert.Equal("Eolent.Parties.Contracts", n));

            // The same for Files (PRD E5): a message body goes through IRecordFiles, never through the module's tables or its Application, Domain or Infrastructure.
            Assert.All(assembly.GetReferencedAssemblies().Select(static r => r.Name!).Where(static n => n.StartsWith("Eolent.Files", StringComparison.Ordinal)), static n => Assert.Equal("Eolent.Files.Contracts", n));
        }

        // The tables are the model's, so moving code around cannot hide one: every table of a CRM entity is the CRM's own.
        await using var host = new CrmHost();
        var tables = await host.CrmTablesAsync();
        Assert.True(tables.Count > 20);
        Assert.All(tables, static t => Assert.StartsWith("crm_", t, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("requirement", "K1")]
    public void The_contracts_package_depends_on_nothing_but_the_framework()
    {
        // A module that uses the CRM through its package must not need the module's layers, the kernel or a database library to compile against it.
        var assembly = typeof(Eolent.Crm.Contracts.ICrm).Assembly;
        var outside = assembly.GetReferencedAssemblies()
            .Select(static a => a.Name ?? string.Empty)
            .Where(static n => !n.StartsWith("System.", StringComparison.Ordinal) && n is not ("System" or "netstandard" or "mscorlib"))
            .ToList();
        Assert.Empty(outside);
        Assert.Equal("Crm.Leads.Erased", Eolent.Crm.Contracts.CrmErrors.LeadErased);
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task The_fake_client_of_the_package_keeps_the_rules_a_module_relies_on()
    {
        var fake = new Eolent.Crm.Contracts.FakeCrmModuleClient("helpdesk");
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();
        var first = await fake.NextAssigneeAsync("support", [a, b], default);
        var second = await fake.NextAssigneeAsync("support", [a, b], default);
        Assert.NotEqual(first, second);
        Assert.Null(await fake.NextAssigneeAsync("support", [], default));

        var eve = await fake.FindOrCreateContactByEmailAsync(" Eve@Example.test ", "Eve", default);
        Assert.Equal(eve, await fake.FindOrCreateContactByEmailAsync("eve@example.test", null, default));
        var entry = new Eolent.Crm.Contracts.CrmTimelineAppend("42", "created", "ticket.created", "Ticket 42 opened", "/tickets/42");
        var id = await fake.AppendTimelineEntryAsync(eve, entry, default);
        Assert.Equal(id, await fake.AppendTimelineEntryAsync(eve, entry with { Title = "Other" }, default));
        Assert.Single(fake.TimelineOf(eve));

        var survivor = fake.AddContact("survivor@example.test");
        fake.Merge(eve, survivor);
        Assert.Equal(survivor, await fake.ResolveContactAsync(eve, default));
        Assert.Single(fake.TimelineOf(survivor));

        fake.Erase(survivor);
        Assert.Empty(fake.TimelineOf(survivor));
        Assert.Equal(Eolent.Crm.Contracts.CrmErrors.ContactErased, (await Assert.ThrowsAsync<Eolent.Crm.Contracts.FakeCrmException>(() => fake.ResolveContactAsync(eve, default))).Code);
        Assert.Equal("Eolent.Validation", (await Assert.ThrowsAsync<Eolent.Crm.Contracts.FakeCrmException>(() => fake.AppendTimelineEntryAsync(eve, entry with { Link = "javascript:x" }, default))).Code);
    }
}
