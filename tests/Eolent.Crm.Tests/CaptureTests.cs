using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Crm.Tests;

/// <summary>Capturing a lead from a website or form tool (PRD L3, X2).</summary>
public sealed class CaptureTests
{
    private static async Task<(HttpStatusCode Status, JsonElement Body)> CaptureAsync(HttpClient client, object body, string webhookId, string? password = CrmHost.InboundSecret, string path = "/hooks/crm/capture/alpha")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = CrmHost.Json(body) };
        request.Headers.Add("webhook-id", webhookId);
        if (password is not null)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(CrmHost.InboundUser + ":" + password)));
        }

        var response = await client.SendAsync(request);
        return (response.StatusCode, response.StatusCode == HttpStatusCode.OK ? await CrmHost.ReadAsync(response) : default);
    }

    private static async Task<HttpResponseMessage> PostRuleAsync(HttpClient ann)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/crm/rules") { Content = CrmHost.Json(new { kind = "assign", name = "Everything to Ann", condition = new { trigger = "leadCreated" }, action = new { mode = "fixed", userId = CrmHost.Ann } }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await ann.SendAsync(request);
    }

    [Fact]
    [Trait("requirement", "L3")]
    public async Task A_form_creates_a_lead_with_its_consent_and_a_second_submission_with_the_address_notes_the_first()
    {
        await using var host = new CrmHost();
        await host.SetCaptureSecretAsync();
        var hook = host.Anonymous();
        var ann = host.Client(CrmHost.Ann);
        Assert.Equal(HttpStatusCode.Created, (await PostRuleAsync(ann)).StatusCode);
        var (status, first) = await CaptureAsync(hook, new { name = "Eve Adams", email = "eve@example.test", source = "web", consent = new { purpose = "newsletter" } }, "f1");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(first.GetProperty("created").GetBoolean());
        var lead = first.GetProperty("id").GetGuid();
        Assert.Single((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/consent?address=eve@example.test"))).GetProperty("items").EnumerateArray());
        var (againStatus, again) = await CaptureAsync(hook, new { name = "Eve Adams", email = "EVE@example.test", note = "asked for a call" }, "f2");
        Assert.Equal(HttpStatusCode.OK, againStatus);
        Assert.False(again.GetProperty("created").GetBoolean());
        Assert.Equal(lead, again.GetProperty("id").GetGuid());
        Assert.Single((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads"))).GetProperty("items").EnumerateArray());
        var notes = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/activities?filter[record]=lead:" + lead))).GetProperty("items");
        Assert.Single(notes.EnumerateArray());
    }

    [Fact]
    [Trait("requirement", "L3")]
    public async Task The_capture_endpoint_checks_the_secret_the_registration_and_the_fields_and_a_repeat_of_one_submission_is_one_effect()
    {
        await using var host = new CrmHost();
        await host.SetCaptureSecretAsync();
        var hook = host.Anonymous();
        Assert.True((int)(await CaptureAsync(hook, new { name = "Eve Adams" }, "x1", "wrong")).Status is 401 or 403);
        Assert.True((int)(await CaptureAsync(hook, new { name = "Eve Adams" }, "x2", path: "/hooks/crm/capture/nobody")).Status >= 400);
        Assert.Equal(HttpStatusCode.BadRequest, (await CaptureAsync(hook, new { name = "Eve Adams", admin = true }, "x3")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await CaptureAsync(hook, new { name = "Eve Adams", consent = new { purpose = "newsletter" } }, "x4")).Status);
        var ann = host.Client(CrmHost.Ann);
        Assert.Equal(HttpStatusCode.BadRequest, (await CaptureAsync(hook, new { name = "Eve Adams", email = "eve@example.test", consent = new { purpose = "Bad Purpose!" } }, "x4b")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await CaptureAsync(hook, new { name = "Eve Adams", email = "eve@example.test", consent = new { purpose = "newsletter", basis = "nope" } }, "x4c")).Status);
        Assert.Empty((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads"))).GetProperty("items").EnumerateArray());
        // A bad lead field is refused before the consent is written: nothing is left behind.
        Assert.Equal(HttpStatusCode.BadRequest, (await CaptureAsync(hook, new { name = new string('x', 201), email = "eve@example.test", consent = new { purpose = "newsletter" } }, "x4d")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await CaptureAsync(hook, new { name = "Eve Adams", email = "eve@example.test", country = "Czechia", consent = new { purpose = "newsletter" } }, "x4e")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await CaptureAsync(hook, new { name = "Eve Adams", email = "eve@example.test", source = "nope-source", consent = new { purpose = "newsletter" } }, "x4f")).Status);
        Assert.Empty((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/consent?address=eve@example.test"))).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, (await CaptureAsync(hook, new { name = "Eve Adams", email = "eve@example.test", consent = new { purpose = "newsletter" } }, "x5")).Status);
        Assert.Equal(HttpStatusCode.OK, (await CaptureAsync(hook, new { name = "Eve Adams", email = "eve@example.test", consent = new { purpose = "newsletter" } }, "x5")).Status);
        Assert.Single((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/consent?address=eve@example.test"))).GetProperty("items").EnumerateArray());
        Assert.Single((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/leads"))).GetProperty("items").EnumerateArray());
        Assert.Empty((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/activities"))).GetProperty("items").EnumerateArray());
    }
}
