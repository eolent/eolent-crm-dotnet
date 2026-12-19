using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Crm.Tests;

/// <summary>Nurture steps (PRD RL6) and the conditions they are sent under (PRD C3, C4).</summary>
public sealed class NurtureTests
{
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = CrmHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        return (response, await CrmHost.ReadAsync(response));
    }

    private static async Task<Guid> TemplateAsync(HttpClient ann)
        => (await PostAsync(ann, "/api/v1/crm/email-templates", new { name = "Welcome", language = "en", subject = "Welcome {{lead.name}}", body = "Hello {{lead.name}}, thanks for trying it." })).Body.GetProperty("id").GetGuid();

    private static async Task RuleAsync(HttpClient ann, Guid template, int delayDays = 0)
        => Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, "/api/v1/crm/rules", new { kind = "nurture", name = "Welcome after sign-up", condition = new { trigger = "signal", signalKind = "signed-up" }, action = new { templateId = template, purpose = "product-updates", delayDays } })).Response.StatusCode);

    private static async Task<Guid> LeadAsync(HttpClient client, string email)
        => (await PostAsync(client, "/api/v1/crm/leads", new { name = "Eve Adams", email })).Body.GetProperty("id").GetGuid();

    private static async Task SignalAsync(HttpClient client, Guid lead, string externalId) => await PostAsync(client, "/api/v1/crm/signals", new { kind = "signed-up", externalId, leadId = lead });

    [Fact]
    [Trait("requirement", "RL6")]
    public async Task A_nurture_rule_is_checked_when_it_is_made()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var template = await TemplateAsync(ann);
        foreach (var bad in new object[]
        {
            new { templateId = "nope", purpose = "p" },
            new { templateId = template, purpose = "Not Valid" },
            new { templateId = template, purpose = "p", delayDays = 400 },
            new { templateId = template, purpose = "p", extra = 1 },
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/rules", new { kind = "nurture", name = Guid.NewGuid().ToString("N")[..8], condition = new { trigger = "signal" }, action = bad })).Response.StatusCode);
        }

        await RuleAsync(ann, template);
    }

    [Fact]
    [Trait("requirement", "RL6")]
    public async Task A_nurture_step_is_sent_once_per_recipient_and_rule_after_its_delay_with_an_unsubscribe_link()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        await host.SetUnsubscribeBaseUrlAsync("https://crm.example.test");
        await RuleAsync(ann, await TemplateAsync(ann));
        var lead = await LeadAsync(ann, "eve@example.test");
        await PostAsync(ann, "/api/v1/crm/consent", new { address = "eve@example.test", purpose = "product-updates" });
        await SignalAsync(ann, lead, "s1");
        await SignalAsync(ann, lead, "s2");
        Assert.Equal([("pending", (string?)null)], await host.NurtureStepsAsync());
        Assert.Equal(1, await host.RunNurtureAsync());
        Assert.Equal(0, await host.RunNurtureAsync());
        var mail = Assert.Single(host.Mail.Sent, static m => m.Key.StartsWith("crm:nurture:", StringComparison.Ordinal));
        Assert.Equal("Welcome Eve Adams", mail.Subject);
        Assert.Contains("Hello Eve Adams", mail.Text, StringComparison.Ordinal);
        Assert.Contains("https://crm.example.test/hooks/crm/unsubscribe/", mail.Text, StringComparison.Ordinal);
        await SignalAsync(ann, lead, "s3");
        Assert.Equal(0, await host.RunNurtureAsync());
        Assert.Equal([("sent", (string?)null)], await host.NurtureStepsAsync());
    }

    [Fact]
    [Trait("requirement", "RL6")]
    public async Task A_step_waits_for_its_delay()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        await host.SetUnsubscribeBaseUrlAsync("https://crm.example.test");
        await RuleAsync(ann, await TemplateAsync(ann), 3);
        var lead = await LeadAsync(ann, "eve@example.test");
        await PostAsync(ann, "/api/v1/crm/consent", new { address = "eve@example.test", purpose = "product-updates" });
        await SignalAsync(ann, lead, "s1");
        Assert.Equal(0, await host.RunNurtureAsync());
        Assert.Equal([("pending", (string?)null)], await host.NurtureStepsAsync());
    }

    [Fact]
    [Trait("requirement", "C3")]
    public async Task Nothing_is_sent_without_a_consent_in_force_or_to_a_suppressed_address_or_without_a_link_and_a_note_says_why()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        await RuleAsync(ann, await TemplateAsync(ann));
        var noConsent = await LeadAsync(ann, "a@example.test");
        var suppressed = await LeadAsync(ann, "b@example.test");
        var noLink = await LeadAsync(ann, "c@example.test");
        await PostAsync(ann, "/api/v1/crm/consent", new { address = "b@example.test", purpose = "product-updates" });
        await PostAsync(ann, "/api/v1/crm/suppressions", new { address = "b@example.test", reason = "unsubscribed" });
        await PostAsync(ann, "/api/v1/crm/consent", new { address = "c@example.test", purpose = "product-updates" });
        await host.SetUnsubscribeBaseUrlAsync("https://crm.example.test");
        await SignalAsync(ann, noConsent, "n1");
        await SignalAsync(ann, suppressed, "n2");
        Assert.Equal(0, await host.RunNurtureAsync());
        Assert.Equal(["noConsent", "suppressed"], (await host.NurtureStepsAsync()).Select(static s => s.Reason ?? "").OrderBy(static r => r, StringComparer.Ordinal));
        var notes = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/activities?filter[record]=lead:" + noConsent))).GetProperty("items");
        Assert.Contains("noConsent", Assert.Single(notes.EnumerateArray()).GetProperty("subject").GetString(), StringComparison.Ordinal);
        await host.SetUnsubscribeBaseUrlAsync(string.Empty);
        await SignalAsync(ann, noLink, "n3");
        Assert.Equal(0, await host.RunNurtureAsync());
        Assert.Contains(("skipped", "noUnsubscribeLink"), await host.NurtureStepsAsync());
        Assert.Empty(host.Mail.Sent);
    }
}
