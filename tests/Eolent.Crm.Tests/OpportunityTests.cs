using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Crm.Tests;

/// <summary>The pipeline and opportunity operations over HTTP (PRD O1 to O6).</summary>
public sealed class OpportunityTests
{
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = CrmHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        return (response, await CrmHost.ReadAsync(response));
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> SendAsync(HttpClient client, HttpMethod method, string url, JsonElement current, object body)
    {
        using var request = new HttpRequestMessage(method, url) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("If-Match", "\"" + current.GetProperty("version").GetString() + "\"");
        var response = await client.SendAsync(request);
        return (response, await CrmHost.ReadAsync(response));
    }

    private static async Task<JsonElement> SalesAsync(HttpClient client)
        => (await CrmHost.ReadAsync(await client.GetAsync("/api/v1/crm/pipelines"))).GetProperty("items").EnumerateArray().Single(static p => p.GetProperty("name").GetString() == "sales");

    private static Guid Stage(JsonElement pipeline, string name) => pipeline.GetProperty("stages").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name).GetProperty("id").GetGuid();

    [Fact]
    [Trait("requirement", "O1")]
    public async Task A_tenant_starts_with_the_sales_pipeline_and_a_pipeline_needs_all_three_kinds()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var sales = await SalesAsync(ann);
        Assert.Equal(["new", "qualified", "proposal", "negotiation", "won", "lost"], sales.GetProperty("stages").EnumerateArray().Select(static s => s.GetProperty("name").GetString()!).ToArray());
        Assert.Equal(100, sales.GetProperty("stages").EnumerateArray().Single(static s => s.GetProperty("name").GetString() == "won").GetProperty("probability").GetInt32());
        var (noLost, _) = await PostAsync(ann, "/api/v1/crm/pipelines", new { name = "Partners", stages = new object[] { new { name = "a", kind = "open" }, new { name = "b", kind = "won" } } });
        Assert.Equal((HttpStatusCode)422, noLost.StatusCode);
        var (ok, created) = await PostAsync(ann, "/api/v1/crm/pipelines", new { name = "Partners", stages = new object[] { new { name = "a", kind = "open", probability = 30 }, new { name = "b", kind = "won", probability = 5 }, new { name = "c", kind = "lost" } } });
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        Assert.Equal(100, created.GetProperty("stages")[1].GetProperty("probability").GetInt32());
        var (taken, _) = await PostAsync(ann, "/api/v1/crm/pipelines", new { name = "PARTNERS", stages = new object[] { new { name = "a", kind = "open" }, new { name = "b", kind = "won" }, new { name = "c", kind = "lost" } } });
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(host.Client(CrmHost.Bob), "/api/v1/crm/pipelines", new { name = "X", stages = Array.Empty<object>() })).Response.StatusCode);
    }

    [Fact]
    [Trait("requirement", "O2")]
    [Trait("requirement", "O6")]
    public async Task An_opportunity_needs_an_active_party_and_a_value_needs_a_currency()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var company = await host.CreateCompanyAsync("Acme");
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/opportunities", new { name = "Deal" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/opportunities", new { name = "Deal", companyId = Guid.NewGuid() })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/opportunities", new { name = "Deal", companyId = company, value = 100 })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/opportunities", new { name = "Deal", companyId = company, value = 100, currency = "euro" })).Response.StatusCode);
        var (created, deal) = await PostAsync(ann, "/api/v1/crm/opportunities", new { name = "Deal", companyId = company, value = 1200.5m, currency = "eur", expectedClose = "2027-03-01" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("EUR", deal.GetProperty("currency").GetString());
        Assert.Equal(10, deal.GetProperty("probability").GetInt32());
        Assert.Equal(CrmHost.Ann, deal.GetProperty("ownerId").GetGuid());
        var sales = await SalesAsync(ann);
        Assert.Equal(Stage(sales, "new"), deal.GetProperty("stageId").GetGuid());
        var (inWon, _) = await PostAsync(ann, "/api/v1/crm/opportunities", new { name = "Deal", companyId = company, stageId = Stage(sales, "won") });
        Assert.Equal(HttpStatusCode.BadRequest, inWon.StatusCode);
    }

    [Fact]
    [Trait("requirement", "O2")]
    public async Task The_probability_changes_while_open_and_a_patch_takes_numbers()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var person = await host.CreatePersonAsync("Eve", "Adams");
        var (_, deal) = await PostAsync(ann, "/api/v1/crm/opportunities", new { name = "Deal", personId = person });
        var url = "/api/v1/crm/opportunities/" + deal.GetProperty("id").GetGuid();
        var (changed, after) = await SendAsync(ann, HttpMethod.Patch, url, deal, new { probability = 60, value = 500, currency = "CZK" });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(60, after.GetProperty("probability").GetInt32());
        Assert.Equal(500, after.GetProperty("value").GetDecimal());
        var (bad, _) = await SendAsync(ann, HttpMethod.Patch, url, after, new { probability = 101 });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var (clear, cleared) = await SendAsync(ann, HttpMethod.Patch, url, after, new { companyId = (string?)null, personId = (string?)null });
        Assert.Equal(HttpStatusCode.BadRequest, clear.StatusCode);
        Assert.Equal(JsonValueKind.Object, cleared.ValueKind);
    }

    [Fact]
    [Trait("requirement", "O3")]
    public async Task Stage_moves_are_kept_lost_needs_a_reason_and_reopening_needs_the_permission()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var bob = host.Client(CrmHost.Bob);
        var company = await host.CreateCompanyAsync("Acme");
        var (_, deal) = await PostAsync(ann, "/api/v1/crm/opportunities", new { name = "Deal", companyId = company, value = 100, currency = "EUR" });
        var sales = await SalesAsync(ann);
        var url = "/api/v1/crm/opportunities/" + deal.GetProperty("id").GetGuid();
        var (qualified, q) = await SendAsync(ann, HttpMethod.Post, url + "/actions/set-stage", deal, new { stageId = Stage(sales, "qualified") });
        Assert.Equal(HttpStatusCode.OK, qualified.StatusCode);
        Assert.Equal(25, q.GetProperty("probability").GetInt32());
        Assert.Equal((HttpStatusCode)422, (await SendAsync(ann, HttpMethod.Post, url + "/actions/set-stage", q, new { stageId = Stage(sales, "qualified") })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(ann, HttpMethod.Post, url + "/actions/set-stage", q, new { stageId = Stage(sales, "lost") })).Response.StatusCode);
        var (lost, l) = await SendAsync(ann, HttpMethod.Post, url + "/actions/set-stage", q, new { stageId = Stage(sales, "lost"), lostReason = "price" });
        Assert.Equal(HttpStatusCode.OK, lost.StatusCode);
        Assert.Equal("price", l.GetProperty("lostReason").GetString());
        Assert.Equal(JsonValueKind.String, l.GetProperty("closedAt").ValueKind);
        Assert.Equal(0, l.GetProperty("probability").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(ann, HttpMethod.Patch, url, l, new { probability = 10 })).Response.StatusCode);

        // Bob may not reopen; Ann may, and the reopening clears the close time and the reason.
        var bobView = await CrmHost.ReadAsync(await bob.GetAsync(url));
        var (forbidden, _) = await SendAsync(bob, HttpMethod.Post, url + "/actions/set-stage", bobView, new { stageId = Stage(sales, "new") });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        var (reopened, r) = await SendAsync(ann, HttpMethod.Post, url + "/actions/set-stage", l, new { stageId = Stage(sales, "new") });
        Assert.Equal(HttpStatusCode.OK, reopened.StatusCode);
        Assert.Equal(JsonValueKind.Null, r.GetProperty("closedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, r.GetProperty("lostReason").ValueKind);
        var (won, w) = await SendAsync(ann, HttpMethod.Post, url + "/actions/set-stage", r, new { stageId = Stage(sales, "won") });
        Assert.Equal(100, w.GetProperty("probability").GetInt32());
        Assert.Equal(HttpStatusCode.OK, won.StatusCode);
        var history = await CrmHost.ReadAsync(await ann.GetAsync(url + "/history"));
        Assert.Equal(5, history.GetProperty("items").GetArrayLength());
        Assert.Equal(100, history.GetProperty("items")[0].GetProperty("value").GetDecimal());
        Assert.Equal("EUR", history.GetProperty("items")[0].GetProperty("currency").GetString());
    }

    [Fact]
    [Trait("requirement", "O4")]
    public async Task A_stage_with_opportunities_keeps_its_kind_and_a_pipeline_keeps_every_kind()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var company = await host.CreateCompanyAsync("Acme");
        await PostAsync(ann, "/api/v1/crm/opportunities", new { name = "Deal", companyId = company });
        var sales = await SalesAsync(ann);
        var fresh = sales.GetProperty("stages").EnumerateArray().Single(static s => s.GetProperty("name").GetString() == "new");
        var (used, _) = await SendAsync(ann, HttpMethod.Patch, "/api/v1/crm/pipeline-stages/" + fresh.GetProperty("id").GetGuid(), fresh, new { kind = "lost" });
        Assert.Equal(HttpStatusCode.Conflict, used.StatusCode);
        var won = sales.GetProperty("stages").EnumerateArray().Single(static s => s.GetProperty("name").GetString() == "won");
        var (lastWon, _) = await SendAsync(ann, HttpMethod.Patch, "/api/v1/crm/pipeline-stages/" + won.GetProperty("id").GetGuid(), won, new { kind = "open" });
        Assert.Equal((HttpStatusCode)422, lastWon.StatusCode);
        var (renamed, r) = await SendAsync(ann, HttpMethod.Patch, "/api/v1/crm/pipeline-stages/" + fresh.GetProperty("id").GetGuid(), fresh, new { name = "incoming" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal("incoming", r.GetProperty("name").GetString());
        Assert.True((await ann.DeleteAsync("/api/v1/crm/opportunities/" + Guid.NewGuid())).StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    [Trait("requirement", "O5")]
    public async Task An_opportunity_names_further_contacts_and_documents_of_other_modules()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var company = await host.CreateCompanyAsync("Acme");
        var person = await host.CreatePersonAsync("Eve", "Adams");
        var (_, deal) = await PostAsync(ann, "/api/v1/crm/opportunities", new { name = "Deal", companyId = company, contacts = new[] { new { personId = person, role = "buyer" } }, documents = new[] { new { module = "invoicing", entityType = "Quote", entityId = "Q-1", title = "Quote 1" } } });
        Assert.Equal("buyer", deal.GetProperty("contacts")[0].GetProperty("role").GetString());
        var url = "/api/v1/crm/opportunities/" + deal.GetProperty("id").GetGuid();
        var (replaced, after) = await SendAsync(ann, HttpMethod.Put, url + "/documents", deal, new { documents = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        Assert.Equal(0, after.GetProperty("documents").GetArrayLength());
        Assert.Equal(1, after.GetProperty("contacts").GetArrayLength());
        var (reroled, edited) = await SendAsync(ann, HttpMethod.Put, url + "/contacts", after, new { contacts = new[] { new { personId = person, role = "sponsor" } } });
        Assert.Equal(HttpStatusCode.OK, reroled.StatusCode);
        Assert.Equal("sponsor", edited.GetProperty("contacts")[0].GetProperty("role").GetString());
        after = edited;
        var (badContact, _) = await SendAsync(ann, HttpMethod.Put, url + "/contacts", after, new { contacts = new[] { new { personId = Guid.NewGuid(), role = "x" } } });
        Assert.Equal(HttpStatusCode.BadRequest, badContact.StatusCode);
        var (twice, _) = await SendAsync(ann, HttpMethod.Put, url + "/contacts", after, new { contacts = new[] { new { personId = person, role = "a" }, new { personId = person, role = "b" } } });
        Assert.Equal(HttpStatusCode.BadRequest, twice.StatusCode);
    }

    [Fact]
    [Trait("requirement", "O2")]
    public async Task The_list_filters_by_state_company_and_text_and_follows_the_cursor()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var a = await host.CreateCompanyAsync("Acme");
        var b = await host.CreateCompanyAsync("Beta");
        foreach (var (name, company) in new[] { ("Alpha deal", a), ("Beta deal", b), ("Gamma deal", a) })
        {
            await PostAsync(ann, "/api/v1/crm/opportunities", new { name, companyId = company });
        }

        Assert.Equal(2, (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/opportunities?filter[company]=" + a))).GetProperty("items").GetArrayLength());
        Assert.Single((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/opportunities?q=beta"))).GetProperty("items").EnumerateArray());
        Assert.Equal(3, (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/opportunities?filter[state]=open"))).GetProperty("items").GetArrayLength());
        Assert.Empty((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/opportunities?filter[state]=won"))).GetProperty("items").EnumerateArray());
        var first = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/opportunities?limit=2"));
        var next = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/opportunities?limit=2&cursor=" + Uri.EscapeDataString(first.GetProperty("nextCursor").GetString()!)));
        Assert.Single(next.GetProperty("items").EnumerateArray());
    }

    [Fact]
    [Trait("requirement", "O1")]
    public async Task The_first_pipeline_created_leaves_sales_in_place_and_a_stage_that_opens_again_gets_a_probability()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var stagesOf = new object[] { new { name = "a", kind = "open" }, new { name = "b", kind = "won" }, new { name = "c", kind = "lost" } };
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(ann, "/api/v1/crm/pipelines", new { name = "Sales", stages = stagesOf })).Response.StatusCode);
        await PostAsync(ann, "/api/v1/crm/pipelines", new { name = "Partners", stages = new object[] { new { name = "a", kind = "open" }, new { name = "b", kind = "won" }, new { name = "c", kind = "lost" }, new { name = "d", kind = "lost" } } });
        var list = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/pipelines"))).GetProperty("items");
        Assert.Contains(list.EnumerateArray(), static p => p.GetProperty("name").GetString() == "sales");
        var partners = list.EnumerateArray().Single(static p => p.GetProperty("name").GetString() == "Partners");
        var d = partners.GetProperty("stages").EnumerateArray().Single(static s => s.GetProperty("name").GetString() == "d");
        var (bad, _) = await SendAsync(ann, HttpMethod.Patch, "/api/v1/crm/pipeline-stages/" + d.GetProperty("id").GetGuid(), d, new { kind = "open", probability = 150 });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        // A bad probability changes nothing; without one a stage that opens gets 50, with one it is saved.
        var (_, sent) = await SendAsync(ann, HttpMethod.Patch, "/api/v1/crm/pipeline-stages/" + d.GetProperty("id").GetGuid(), d, new { kind = "open", probability = 35 });
        Assert.Equal("open", sent.GetProperty("kind").GetString());
        Assert.Equal(35, sent.GetProperty("probability").GetInt32());
        var e = d;
        var again = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/pipelines"))).GetProperty("items").EnumerateArray().Single(static p => p.GetProperty("name").GetString() == "Partners").GetProperty("stages").EnumerateArray().Single(s => s.GetProperty("id").GetGuid() == e.GetProperty("id").GetGuid());
        Assert.Equal(35, again.GetProperty("probability").GetInt32());
    }
}
