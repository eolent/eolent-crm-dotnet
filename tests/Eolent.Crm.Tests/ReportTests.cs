using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Crm.Application;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.Crm.Tests;

/// <summary>The reports (PRD Q1 to Q7).</summary>
public sealed class ReportTests
{
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> SendAsync(HttpClient client, string url, object? body, JsonElement? current = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(JsonSerializer.Serialize(body ?? new { }), Encoding.UTF8, "application/json") };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (current is { } c)
        {
            request.Headers.TryAddWithoutValidation("If-Match", "\"" + c.GetProperty("version").GetString() + "\"");
        }

        var response = await client.SendAsync(request);
        return (response, response.StatusCode == HttpStatusCode.NoContent ? default : await CrmHost.ReadAsync(response));
    }

    private static string Range => $"from={DateTime.UtcNow.AddDays(-1):yyyy-MM-dd}&to={DateTime.UtcNow.AddDays(1):yyyy-MM-dd}";

    private static async Task<JsonElement> ReportAsync(HttpClient client, string name, string extra = "")
    {
        // Stale deals take no range, so its extra parameters start the query string.
        var url = $"/api/v1/crm/reports/{name}" + (name == "stale-deals" ? (extra.Length == 0 ? string.Empty : "?" + extra[1..]) : $"?{Range}{extra}");
        var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await CrmHost.ReadAsync(response);
    }

    private static Guid StageOf(JsonElement pipeline, string name) => pipeline.GetProperty("stages").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name).GetProperty("id").GetGuid();

    [Fact]
    [Trait("requirement", "Q1")]
    public async Task A_report_needs_the_permission_a_valid_range_and_only_the_parameters_it_uses()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);

        // Per report: whether it takes a range, a pipeline and a source. Any other parameter is a 400, never silently ignored.
        var reports = new (string Name, bool Range, bool Pipeline, bool Source)[]
        {
            ("pipeline", true, true, true),
            ("conversion-by-source", true, false, true),
            ("sales", true, true, true),
            ("activity", true, false, false),
            ("stale-deals", false, true, true),
            ("lifecycle-funnel", true, false, false),
        };
        foreach (var (name, range, pipeline, source) in reports)
        {
            var url = $"/api/v1/crm/reports/{name}";
            var ok = range ? $"{url}?{Range}" : url;
            var join = range ? "&" : "?";
            Assert.Equal(HttpStatusCode.Forbidden, (await host.Client(CrmHost.Bob).GetAsync(ok)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await ann.GetAsync(ok)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await ann.GetAsync($"{ok}{join}ownerId={CrmHost.Bob}")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync($"{ok}{join}ownerId=nope")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync($"{ok}{join}colour=red")).StatusCode);
            Assert.Equal(pipeline ? HttpStatusCode.OK : HttpStatusCode.BadRequest, (await ann.GetAsync($"{ok}{join}pipelineId={Guid.NewGuid()}")).StatusCode);
            Assert.Equal(source ? HttpStatusCode.OK : HttpStatusCode.BadRequest, (await ann.GetAsync($"{ok}{join}source=web")).StatusCode);
            if (range)
            {
                Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync(url)).StatusCode);
                Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync($"{url}?from=2026-12-10&to=2026-12-01")).StatusCode);
                Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync($"{url}?from=2020-01-01&to=2026-12-01")).StatusCode);
                Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync($"{url}?from=nope&to=2026-12-01")).StatusCode);
            }
            else
            {
                Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync($"{url}?{Range}")).StatusCode);
            }
        }
    }

    [Fact]
    [Trait("requirement", "Q2")]
    [Trait("requirement", "Q4")]
    [Trait("requirement", "Q6")]
    public async Task Pipeline_sales_and_stale_reports_are_computed_from_the_stored_opportunities()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var company = await host.CreateCompanyAsync("Acme");
        var sales = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/pipelines"))).GetProperty("items").EnumerateArray().Single(static p => p.GetProperty("name").GetString() == "sales");
        async Task<JsonElement> DealAsync(string name, decimal? value, string? currency = "EUR")
        {
            var (response, deal) = await SendAsync(ann, "/api/v1/crm/opportunities", new { name, companyId = company, value, currency = value is null ? null : currency });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return deal;
        }

        async Task MoveAsync(JsonElement deal, string stage, string? lostReason = null)
        {
            var (response, _) = await SendAsync(ann, $"/api/v1/crm/opportunities/{deal.GetProperty("id").GetGuid()}/actions/set-stage", new { stageId = StageOf(sales, stage), lostReason }, deal);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        await MoveAsync(await DealAsync("A", 1000), "won");
        await MoveAsync(await DealAsync("B", 500), "won");
        await MoveAsync(await DealAsync("C", 200), "lost", "price");
        await MoveAsync(await DealAsync("D", 300), "qualified");
        var e = await DealAsync("E", null);
        await MoveAsync(await DealAsync("F", 400, "USD"), "won");
        await DealAsync("G", 10, "USD");

        var pipeline = (await ReportAsync(ann, "pipeline")).GetProperty("items").EnumerateArray().ToList();
        var qualified = pipeline.Single(static s => s.GetProperty("name").GetString() == "qualified");
        Assert.Equal(1, qualified.GetProperty("count").GetInt32());
        Assert.Equal(300m, qualified.GetProperty("totals")[0].GetProperty("value").GetDecimal());
        Assert.Equal("EUR", qualified.GetProperty("totals")[0].GetProperty("currency").GetString());
        Assert.True(qualified.GetProperty("totals")[0].GetProperty("weighted").GetDecimal() < 300m);
        var fresh = pipeline.Single(static s => s.GetProperty("name").GetString() == "new");
        Assert.Equal(2, fresh.GetProperty("count").GetInt32());
        Assert.Equal(1, fresh.GetProperty("unvalued").GetInt32());
        Assert.Equal(1, fresh.GetProperty("totals").GetArrayLength());
        Assert.Equal(0, pipeline.Single(static s => s.GetProperty("name").GetString() == "won").GetProperty("count").GetInt32());

        var figures = await ReportAsync(ann, "sales");
        Assert.Equal((3, 1, 3), (figures.GetProperty("won").GetInt32(), figures.GetProperty("lost").GetInt32(), figures.GetProperty("open").GetInt32()));
        Assert.Equal(3d / 4d, figures.GetProperty("winRate").GetDouble(), 6);
        var eur = figures.GetProperty("currencies").EnumerateArray().Single(static c => c.GetProperty("currency").GetString() == "EUR");
        Assert.Equal((2, 750m), (eur.GetProperty("won").GetInt32(), eur.GetProperty("averageWonValue").GetDecimal()));
        Assert.True(eur.GetProperty("medianCycleDays").GetDouble() >= 0);

        // A report of another owner sees none of these deals.
        var other = await ReportAsync(ann, "sales", "&ownerId=" + CrmHost.Bob);
        Assert.Equal(0, other.GetProperty("won").GetInt32());
        Assert.Equal(JsonValueKind.Null, other.GetProperty("winRate").ValueKind);

        // Stale deals: E and D have no next step; a task due later gives D one and D has a recent activity.
        var stale = (await ReportAsync(ann, "stale-deals")).GetProperty("items").EnumerateArray().Select(static s => s.GetProperty("name").GetString()).Order().ToList();
        Assert.Equal(["D", "E", "G"], stale);
        var d = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/opportunities"))).GetProperty("items").EnumerateArray().Single(static o => o.GetProperty("name").GetString() == "D");
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(ann, "/api/v1/crm/activities", new { kind = "task", subject = "Call", dueAt = DateTime.UtcNow.AddDays(3), links = new[] { new { kind = "opportunity", recordId = d.GetProperty("id").GetGuid() } } })).Response.StatusCode);
        var after = (await ReportAsync(ann, "stale-deals")).GetProperty("items").EnumerateArray().Select(static s => s.GetProperty("name").GetString()).ToList();
        Assert.Equal(["E", "G"], after);
        Assert.Contains((await ReportAsync(ann, "stale-deals")).GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetGuid() == e.GetProperty("id").GetGuid());
    }

    [Fact]
    [Trait("requirement", "Q3")]
    [Trait("requirement", "Q5")]
    public async Task Conversion_by_source_and_activity_reports_count_what_happened_in_the_range()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        async Task<JsonElement> LeadAsync(string name, string email, string source)
        {
            var (response, lead) = await SendAsync(ann, "/api/v1/crm/leads", new { name, email, source });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return lead;
        }

        var qualified = await LeadAsync("Qua Lified", "q@example.test", "web");
        await LeadAsync("Plain Lead", "p@example.test", "web");
        var referral = await LeadAsync("Ref Erral", "r@example.test", "referral");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, $"/api/v1/crm/leads/{qualified.GetProperty("id").GetGuid()}/actions/set-status", new { status = "qualified" }, qualified)).Response.StatusCode);
        var (converted, lead) = await SendAsync(ann, $"/api/v1/crm/leads/{referral.GetProperty("id").GetGuid()}/actions/convert", new { person = new { }, opportunity = new { } }, referral);
        Assert.Equal(HttpStatusCode.OK, converted.StatusCode);

        var duplicate = await LeadAsync("Dup Licate", "d@example.test", "web");
        var erasedLead = await LeadAsync("Gone Lead", "g@example.test", "web");
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(ann, $"/api/v1/crm/leads/{erasedLead.GetProperty("id").GetGuid()}/actions/erase", null)).Response.StatusCode);
        var survivorNow = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads/" + qualified.GetProperty("id").GetGuid()));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, $"/api/v1/crm/leads/{qualified.GetProperty("id").GetGuid()}/actions/merge", new { otherLeadId = duplicate.GetProperty("id").GetGuid() }, survivorNow)).Response.StatusCode);

        var sources = (await ReportAsync(ann, "conversion-by-source")).GetProperty("items").EnumerateArray().ToDictionary(static s => s.GetProperty("source").GetString()!);
        Assert.Equal((2, 1, 0, 0), (sources["web"].GetProperty("leads").GetInt32(), sources["web"].GetProperty("qualified").GetInt32(), sources["web"].GetProperty("converted").GetInt32(), sources["web"].GetProperty("convertedWithWon").GetInt32()));
        Assert.Equal((1, 1, 0), (sources["referral"].GetProperty("leads").GetInt32(), sources["referral"].GetProperty("converted").GetInt32(), sources["referral"].GetProperty("convertedWithWon").GetInt32()));

        // The converted lead's opportunity is won: it now counts.
        var deal = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/opportunities/" + lead.GetProperty("convertedOpportunityId").GetGuid())));
        var sales = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/pipelines"))).GetProperty("items").EnumerateArray().Single(static p => p.GetProperty("name").GetString() == "sales");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, $"/api/v1/crm/opportunities/{deal.GetProperty("id").GetGuid()}/actions/set-stage", new { stageId = StageOf(sales, "won") }, deal)).Response.StatusCode);
        var again = (await ReportAsync(ann, "conversion-by-source")).GetProperty("items").EnumerateArray().Single(static s => s.GetProperty("source").GetString() == "referral");
        Assert.Equal(1, again.GetProperty("convertedWithWon").GetInt32());
        Assert.Empty((await ReportAsync(ann, "conversion-by-source", "&source=product")).GetProperty("items").EnumerateArray());

        // Activity: one task done, one overdue.
        var links = new[] { new { kind = "lead", recordId = qualified.GetProperty("id").GetGuid() } };
        var (_, done) = await SendAsync(ann, "/api/v1/crm/activities", new { kind = "task", subject = "Done one", dueAt = DateTime.UtcNow.AddDays(1), links });
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, $"/api/v1/crm/activities/{done.GetProperty("id").GetGuid()}/actions/set-done", new { done = true }, done)).Response.StatusCode);
        await SendAsync(ann, "/api/v1/crm/activities", new { kind = "task", subject = "Late", dueAt = DateTime.UtcNow.AddDays(-2), links });
        var activity = await ReportAsync(ann, "activity");
        var doneRow = activity.GetProperty("done").EnumerateArray().Single();
        Assert.Equal(("task", 1), (doneRow.GetProperty("kind").GetString(), doneRow.GetProperty("done").GetInt32()));
        Assert.Equal(1, activity.GetProperty("overdueTasks")[0].GetProperty("count").GetInt32());
    }

    [Fact]
    [Trait("requirement", "Q7")]
    public async Task The_lifecycle_funnel_counts_profiles_entering_each_stage_and_the_median_time_between_stages()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        foreach (var (first, email) in new[] { ("Eve", "a@example.test"), ("Zoe", "b@example.test") })
        {
            var person = await host.CreatePersonAsync(first, "Adams", email);
            var url = $"/api/v1/crm/profiles/person/{person}/actions/set-stage";
            var (_, one) = await SendAsync(ann, url, new { stage = "qualified" });
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(ann, url, new { stage = "customer" }, one)).Response.StatusCode);
        }

        var funnel = await ReportAsync(ann, "lifecycle-funnel");
        var stages = funnel.GetProperty("stages").EnumerateArray().ToDictionary(static s => s.GetProperty("stage").GetString()!, static s => s.GetProperty("entered").GetInt32());
        Assert.Equal((2, 2), (stages["qualified"], stages["customer"]));
        var transition = funnel.GetProperty("transitions").EnumerateArray().Single(static t => t.GetProperty("to").GetString() == "customer");
        Assert.Equal(("qualified", 2), (transition.GetProperty("from").GetString(), transition.GetProperty("count").GetInt32()));
        Assert.True(transition.GetProperty("medianDays").GetDouble() >= 0);
        Assert.Empty((await ReportAsync(ann, "lifecycle-funnel", "&ownerId=" + CrmHost.Bob)).GetProperty("stages").EnumerateArray());
    }

    private sealed class FixedStore(params ReportOpportunity[] deals) : IReportStore
    {
        public Task<System.Collections.Generic.IReadOnlyList<ReportStage>> GetStagesAsync(Guid? pipelineId, System.Threading.CancellationToken cancellationToken)
            => Task.FromResult<System.Collections.Generic.IReadOnlyList<ReportStage>>([new(WonStage, Pipeline, "won", "won", 5), new(OpenStage, Pipeline, "new", "open", 1)]);

        public Task<System.Collections.Generic.IReadOnlyList<ReportOpportunity>> GetOpportunitiesAsync(ReportFilter filter, System.Threading.CancellationToken cancellationToken)
            => Task.FromResult<System.Collections.Generic.IReadOnlyList<ReportOpportunity>>(deals);

        public Task<System.Collections.Generic.IReadOnlyList<ReportLeadRow>> GetLeadRowsAsync(ReportFilter filter, System.Threading.CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<System.Collections.Generic.IReadOnlyList<ReportActivityCount>> GetDoneActivitiesAsync(ReportFilter filter, System.Threading.CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<System.Collections.Generic.IReadOnlyList<ReportOverdue>> GetOverdueTasksAsync(Guid? ownerId, DateTimeOffset now, System.Threading.CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<System.Collections.Generic.IReadOnlyList<ReportStaleRow>> GetStaleOpportunitiesAsync(ReportFilter filter, DateTimeOffset now, DateTimeOffset staleBefore, int max, System.Threading.CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<System.Collections.Generic.IReadOnlyList<ReportStageChange>> GetStageChangesAsync(ReportFilter filter, System.Threading.CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static readonly Guid Pipeline = Guid.NewGuid();
    private static readonly Guid WonStage = Guid.NewGuid();
    private static readonly Guid OpenStage = Guid.NewGuid();

    [Fact]
    [Trait("requirement", "Q4")]
    public async Task Velocity_uses_the_open_deals_of_the_same_currency_only()
    {
        await using var host = new CrmHost();
        var start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        ReportOpportunity Won(string currency) => new(Guid.NewGuid(), "w", Pipeline, WonStage, 100m, currency, 100, null, "web", start, start.AddDays(10));
        ReportOpportunity Open(string currency) => new(Guid.NewGuid(), "o", Pipeline, OpenStage, 100m, currency, 10, null, "web", start, null);
        var store = new FixedStore(Won("EUR"), Won("USD"), Open("EUR"), Open("USD"), Open("USD"), Open("USD"));
        var report = await host.InScopeAsync(async sp =>
        {
            var service = new ReportService(store, sp.GetRequiredService<Eolent.Kernel.Settings.ISettings>(), sp.GetRequiredService<Eolent.Kernel.Tenants.ITenantContext>(), TimeProvider.System);
            return await service.SalesAsync(new ReportFilter(start, start.AddDays(30)), System.Threading.CancellationToken.None);
        });

        var noValue = new FixedStore(new ReportOpportunity(Guid.NewGuid(), "w", Pipeline, WonStage, null, null, 100, null, "web", start, start.AddDays(10)));
        var unvalued = await host.InScopeAsync(async sp => await new ReportService(noValue, sp.GetRequiredService<Eolent.Kernel.Settings.ISettings>(), sp.GetRequiredService<Eolent.Kernel.Tenants.ITenantContext>(), TimeProvider.System).SalesAsync(new ReportFilter(start, start.AddDays(30)), System.Threading.CancellationToken.None));
        Assert.Null(unvalued.Currencies.Single().AverageWonValue);
        Assert.Null(unvalued.Currencies.Single().Velocity);

        // Win rate 1 (no lost), average won 100, cycle 10 days: velocity is open of that currency times 100 / 10.
        Assert.Equal(10d, report.Currencies.Single(static c => c.Currency == "EUR").Velocity);
        Assert.Equal(30d, report.Currencies.Single(static c => c.Currency == "USD").Velocity);
    }
}
