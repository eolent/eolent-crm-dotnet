using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Crm.Tests;

/// <summary>Templates and sending from a record (PRD E1, E2, E7).</summary>
public sealed class EmailTests
{
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = CrmHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        return (response, await CrmHost.ReadAsync(response));
    }

    private static async Task<Guid> LeadAsync(HttpClient client, string email, string? language = null)
        => (await PostAsync(client, "/api/v1/crm/leads", new { name = "Lena", email, language })).Body.GetProperty("id").GetGuid();

    [Fact]
    [Trait("requirement", "E2")]
    public async Task A_template_uses_only_the_fixed_fields_and_a_name_has_one_template_per_language()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/email-templates", new { name = "Hello", language = "en", subject = "Hi {{lead.secret}}", body = "x" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/email-templates", new { name = "Plain", language = "en", subject = "Hi {{name}}", body = "x" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/email-templates", new { name = "Deep", language = "en", subject = "s", body = "{{lead.name.x}} {{lead_name}}" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, "/api/v1/crm/email-templates", new { name = "Hello", language = "en", subject = "Hi {{lead.name}}", body = "Dear {{lead.name}}, from {{owner.name}}" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(ann, "/api/v1/crm/email-templates", new { name = "HELLO", language = "en", subject = "s", body = "b" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(ann, "/api/v1/crm/email-templates", new { name = "Hello", language = "cs", subject = "Ahoj {{lead.name}}", body = "Dobrý den, {{lead.name}}" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(host.Client(CrmHost.Bob), "/api/v1/crm/email-templates", new { name = "X", language = "en", subject = "s", body = "b" })).Response.StatusCode);
        var list = await CrmHost.ReadAsync(await host.Client(CrmHost.Bob).GetAsync("/api/v1/crm/email-templates"));
        Assert.Equal(2, list.GetProperty("items").GetArrayLength());
        Assert.Contains("lead.name", list.GetProperty("fields").EnumerateArray().Select(static f => f.GetString()));
    }

    [Fact]
    [Trait("requirement", "E1")]
    [Trait("requirement", "E2")]
    [Trait("requirement", "E7")]
    public async Task A_message_goes_to_each_recipient_in_their_language_and_is_logged_on_the_record_without_tracking()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var en = (await PostAsync(ann, "/api/v1/crm/email-templates", new { name = "Hello", language = "en", subject = "Hi {{lead.name}}", body = "Dear {{lead.name}}, see https://example.test/x" })).Body.GetProperty("id").GetGuid();
        await PostAsync(ann, "/api/v1/crm/email-templates", new { name = "Hello", language = "cs", subject = "Ahoj {{lead.name}}", body = "Dobrý den, {{lead.name}}" });
        var english = await LeadAsync(ann, "lena@example.test", "en");
        var czech = await LeadAsync(ann, "petr@example.test", "cs");
        var (response, sent) = await PostAsync(ann, "/api/v1/crm/emails", new { templateId = en, recipients = new[] { new { kind = "lead", id = english }, new { kind = "lead", id = czech } } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(2, sent.GetProperty("items").GetArrayLength());
        var mails = host.Mail.Sent.Where(static m => m.Key.StartsWith("crm:email:", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, mails.Count);
        Assert.Contains(mails, static m => m.To[0] == "lena@example.test" && m.Subject == "Hi Lena");
        Assert.Contains(mails, static m => m.To[0] == "petr@example.test" && m.Subject == "Ahoj Lena");
        Assert.All(mails, static m => Assert.DoesNotContain("example.test", m.Key, StringComparison.Ordinal));
        Assert.All(mails, static m => Assert.DoesNotContain("<img", m.Html ?? string.Empty, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(mails, static m => (m.Html ?? string.Empty).Contains("https://example.test/x", StringComparison.Ordinal));
        var timeline = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/timeline?filter[record]=lead:" + english))).GetProperty("items");
        Assert.Contains(timeline.EnumerateArray(), static i => i.GetProperty("kind").GetString() == "email" && i.GetProperty("subject").GetString() == "Hi Lena");
        var messageId = sent.GetProperty("items")[0].GetProperty("messageId").GetGuid();
        var message = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/emails/" + messageId));
        Assert.Equal("outbound", message.GetProperty("direction").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client(CrmHost.Bob).GetAsync("/api/v1/crm/emails/" + messageId)).StatusCode);
        var asBob = (await CrmHost.ReadAsync(await host.Client(CrmHost.Bob).GetAsync("/api/v1/crm/timeline?filter[record]=lead:" + english))).GetProperty("items");
        Assert.Contains(asBob.EnumerateArray(), static i => i.GetProperty("kind").GetString() == "email" && i.GetProperty("subject").ValueKind == JsonValueKind.Null);
    }

    [Fact]
    [Trait("requirement", "E1")]
    public async Task The_activity_of_a_logged_message_carries_the_id_of_the_message()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var template = (await PostAsync(ann, "/api/v1/crm/email-templates", new { name = "Hello", language = "en", subject = "Hi {{lead.name}}", body = "Dear {{lead.name}}" })).Body.GetProperty("id").GetGuid();
        var lead = await LeadAsync(ann, "lena@example.test", "en");
        var (_, sent) = await PostAsync(ann, "/api/v1/crm/emails", new { templateId = template, recipients = new[] { new { kind = "lead", id = lead } } });
        var messageId = sent.GetProperty("items")[0].GetProperty("messageId").GetGuid();
        var activityId = sent.GetProperty("items")[0].GetProperty("activityId").GetGuid();
        var activity = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/activities/" + activityId));
        Assert.Equal(messageId, activity.GetProperty("emailMessageId").GetGuid());
    }

    [Fact]
    [Trait("requirement", "E1")]
    [Trait("requirement", "E2")]
    public async Task A_missing_field_or_address_refuses_the_whole_request_and_nothing_is_queued()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var named = await LeadAsync(ann, "lena@example.test");
        var noName = (await PostAsync(ann, "/api/v1/crm/leads", new { email = "anon@example.test" })).Body.GetProperty("id").GetGuid();
        var noMail = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Nomail", phone = "123" })).Body.GetProperty("id").GetGuid();
        var recipients = new[] { new { kind = "lead", id = named }, new { kind = "lead", id = noName } };
        var (gap, body) = await PostAsync(ann, "/api/v1/crm/emails", new { subject = "Hi {{lead.name}}", body = "x", recipients });
        Assert.Equal(HttpStatusCode.BadRequest, gap.StatusCode);
        Assert.Contains("Crm.Email.FieldInvalid", body.ToString(), StringComparison.Ordinal);
        var (none, body2) = await PostAsync(ann, "/api/v1/crm/emails", new { subject = "Hi", body = "x", recipients = new[] { new { kind = "lead", id = noMail } } });
        Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        Assert.Contains("Crm.Email.RecipientNoAddress", body2.ToString(), StringComparison.Ordinal);
        Assert.Empty(host.Mail.Sent);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(host.Client(CrmHost.Robot), "/api/v1/crm/emails", new { subject = "Hi", body = "x", recipients })).Response.StatusCode);
    }

    [Fact]
    [Trait("requirement", "E2")]
    public async Task A_subject_that_grows_past_the_limit_when_filled_in_is_refused_with_400()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var longName = new string('x', 190);
        var lead = (await PostAsync(ann, "/api/v1/crm/leads", new { name = longName, email = "long@example.test" })).Body.GetProperty("id").GetGuid();
        var (response, body) = await PostAsync(ann, "/api/v1/crm/emails", new { subject = "{{lead.name}} {{lead.name}}", body = "x", recipients = new[] { new { kind = "lead", id = lead } } });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Crm.Email.FieldInvalid", body.ToString(), StringComparison.Ordinal);
        Assert.Empty(host.Mail.Sent);
    }
}
