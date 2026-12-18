using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Mail;

namespace Eolent.Crm.Tests;

/// <summary>Logging inbound mail, the review list and threads (PRD E3, E6).</summary>
public sealed class InboundMailTests
{
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = CrmHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        return (response, await CrmHost.ReadAsync(response));
    }

    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = CrmHost.Json(body) };
        return (await client.SendAsync(request)).StatusCode;
    }

    private static InboundMailMessage Mail(string id, string from, string to = "log@crm.example.test", string? inReplyTo = null, string[]? references = null, DateTimeOffset? at = null)
        => new(id, new InboundMailAddress(from, "Sender"), [new InboundMailAddress(to)], "Re: offer", at ?? DateTimeOffset.UtcNow, [new InboundMailAttachment("offer.pdf", "application/pdf", 1234)], inReplyTo, references, null, "Thanks, see you.");

    [Fact]
    [Trait("requirement", "E3")]
    [Trait("requirement", "E6")]
    public async Task A_message_is_matched_by_exact_normalised_address_logged_once_and_replies_share_a_thread()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Lena", email = "Lena@Example.test" })).Body.GetProperty("id").GetGuid();
        await host.ReceiveAsync(Mail("<m1@x>", "LENA@example.test"));
        await host.ReceiveAsync(Mail("<m1@x>", "lena@example.test"));
        await host.ReceiveAsync(Mail("<m2@x>", "lena@example.test", inReplyTo: "<m1@x>", references: ["<m1@x>"]));
        var timeline = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/timeline?filter[record]=lead:" + lead))).GetProperty("items");
        var emails = timeline.EnumerateArray().Where(static i => i.GetProperty("kind").GetString() == "email").ToList();
        Assert.Equal(2, emails.Count);
        var messageIds = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/mail/review"))).GetProperty("items");
        Assert.Equal(0, messageIds.GetArrayLength());
        var activity = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/activities/" + emails[0].GetProperty("id").GetGuid()));
        Assert.Equal("email", activity.GetProperty("kind").GetString());
        var other = await host.FindThreadSizeAsync("<m1@x>");
        Assert.Equal(2, other);
    }

    [Fact]
    [Trait("requirement", "E3")]
    public async Task A_message_that_matches_nobody_waits_for_review_and_can_be_linked_or_ignored()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Lena", email = "lena@example.test" })).Body.GetProperty("id").GetGuid();
        await host.ReceiveAsync(Mail("<u1@x>", "stranger@example.test"));
        await host.ReceiveAsync(Mail("<u2@x>", "other@example.test"));
        var pending = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/mail/review"))).GetProperty("items");
        Assert.Equal(2, pending.GetArrayLength());
        var first = pending[0].GetProperty("id").GetGuid();
        var second = pending[1].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(ann, "/api/v1/crm/mail/review/" + first + "/actions/link", new { links = new[] { new { kind = "lead", recordId = lead } } }));
        Assert.Equal(HttpStatusCode.Conflict, await StatusAsync(ann, "/api/v1/crm/mail/review/" + first + "/actions/ignore", new { }));
        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(ann, "/api/v1/crm/mail/review/" + second + "/actions/ignore", new { }));
        Assert.Equal(0, (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/mail/review"))).GetProperty("items").GetArrayLength());
        var timeline = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/timeline?filter[record]=lead:" + lead))).GetProperty("items");
        Assert.Contains(timeline.EnumerateArray(), static i => i.GetProperty("kind").GetString() == "email");
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client(CrmHost.Carol).GetAsync("/api/v1/crm/mail/review")).StatusCode);
    }

    [Fact]
    [Trait("requirement", "E3")]
    public async Task Unreviewed_messages_are_erased_with_their_addresses_after_the_retention()
    {
        await using var host = new CrmHost();
        await host.ReceiveAsync(Mail("<old@x>", "stranger@example.test", at: DateTimeOffset.UtcNow.AddDays(-45)));
        await host.ReceiveAsync(Mail("<new@x>", "stranger2@example.test"));
        Assert.Equal(1, await host.PurgeUnmatchedAsync());
        Assert.Equal(1, (await CrmHost.ReadAsync(await host.Client(CrmHost.Ann).GetAsync("/api/v1/crm/mail/review"))).GetProperty("items").GetArrayLength());
        Assert.Equal(0, await host.PurgeUnmatchedAsync());
    }

    [Fact]
    [Trait("requirement", "E3")]
    public async Task Every_lead_with_the_address_gets_the_message_open_or_closed()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var closed = await PostAsync(ann, "/api/v1/crm/leads", new { name = "Old", email = "shared@example.test" });
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/crm/leads/" + closed.Body.GetProperty("id").GetGuid() + "/actions/set-status") { Content = CrmHost.Json(new { status = "disqualified", reason = "not-a-fit" }) })
        {
            request.Headers.TryAddWithoutValidation("If-Match", "\"" + closed.Body.GetProperty("version").GetString() + "\"");
            Assert.Equal(HttpStatusCode.OK, (await ann.SendAsync(request)).StatusCode);
        }

        var open = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "New", email = "shared@example.test" })).Body.GetProperty("id").GetGuid();
        await host.ReceiveAsync(Mail("<s1@x>", "shared@example.test"));
        foreach (var lead in new[] { closed.Body.GetProperty("id").GetGuid(), open })
        {
            var timeline = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/timeline?filter[record]=lead:" + lead))).GetProperty("items");
            Assert.Contains(timeline.EnumerateArray(), static i => i.GetProperty("kind").GetString() == "email");
        }
    }

    [Fact]
    [Trait("requirement", "E3")]
    public async Task Person_matching_is_best_effort_an_exact_address_beyond_the_first_five_text_hits_is_missed()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        foreach (var (last, prefix) in new[] { ("Aaa", "a"), ("Bbb", "b"), ("Ccc", "c"), ("Ddd", "d"), ("Eee", "e"), ("Fff", "f") })
        {
            await host.CreatePersonAsync("Decoy", last, prefix + "eve@example.test");
        }

        await host.CreatePersonAsync("Eve", "Zed", "eve@example.test");
        await host.ReceiveAsync(Mail("<m1@x>", "eve@example.test"));
        // Documented limit: the Parties text search returns the first five by name, so the exact person is not found
        // and the message waits for review until Parties offers a batched exact lookup by address.
        Assert.Equal(1, (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/mail/review"))).GetProperty("items").GetArrayLength());
    }

    [Fact]
    [Trait("requirement", "E3")]
    public async Task The_review_list_refuses_a_sort_other_than_the_default()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        Assert.Equal(HttpStatusCode.OK, (await ann.GetAsync("/api/v1/crm/mail/review?sort=-sentAt")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ann.GetAsync("/api/v1/crm/mail/review?sort=sentAt")).StatusCode);
    }

    [Fact]
    [Trait("requirement", "E3")]
    public async Task A_message_matched_only_to_a_person_has_no_owner_and_neither_has_a_linked_one()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var person = await host.CreatePersonAsync("Eve", "Adams", "eve@example.test");
        await host.ReceiveAsync(Mail("<p1@x>", "eve@example.test"));
        await host.ReceiveAsync(Mail("<p2@x>", "stranger@example.test"));
        var timeline = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/timeline?filter[record]=person:" + person))).GetProperty("items");
        var email = Assert.Single(timeline.EnumerateArray(), static i => i.GetProperty("kind").GetString() == "email");
        Assert.Equal(JsonValueKind.Null, (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/activities/" + email.GetProperty("id").GetGuid()))).GetProperty("ownerId").ValueKind);
        var pending = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/mail/review"))).GetProperty("items")[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(ann, "/api/v1/crm/mail/review/" + pending + "/actions/link", new { links = new[] { new { kind = "person", recordId = person } } }));
        var after = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/activities?filter[record]=person:" + person))).GetProperty("items");
        Assert.All(after.EnumerateArray(), static a => Assert.Equal(JsonValueKind.Null, a.GetProperty("ownerId").ValueKind));
    }

    [Fact]
    [Trait("requirement", "E3")]
    public async Task Erasing_the_last_message_of_a_thread_erases_the_thread_with_its_raw_message_id()
    {
        await using var host = new CrmHost();
        await host.ReceiveAsync(Mail("<gone@x>", "stranger@example.test", at: DateTimeOffset.UtcNow.AddDays(-45)));
        Assert.True(await host.ThreadKeyExistsAsync("<gone@x>"));
        await host.PurgeUnmatchedAsync();
        Assert.False(await host.ThreadKeyExistsAsync("<gone@x>"));
    }

    [Fact]
    [Trait("requirement", "E3")]
    public async Task Linking_or_ignoring_needs_a_write_permission_and_reading_alone_gets_403()
    {
        await using var host = new CrmHost();
        await host.ReceiveAsync(Mail("<w1@x>", "stranger@example.test"));
        var ann = host.Client(CrmHost.Ann);
        var id = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/mail/review"))).GetProperty("items")[0].GetProperty("id").GetGuid();
        var dan = host.Client(CrmHost.Dan);
        Assert.Equal(HttpStatusCode.OK, (await dan.GetAsync("/api/v1/crm/mail/review")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(dan, "/api/v1/crm/mail/review/" + id + "/actions/ignore", new { }));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(dan, "/api/v1/crm/mail/review/" + id + "/actions/link", new { links = Array.Empty<object>() }));
    }

    private static async Task<HttpStatusCode> HookAsync(HttpClient client, string path, string messageId, string? password)
    {
        var body = "{\"type\":\"mail.received\",\"data\":{\"messageId\":\"" + messageId + "\",\"from\":{\"address\":\"stranger@example.test\"},\"to\":[{\"address\":\"log@crm.example.test\"}],\"subject\":\"hello\",\"receivedAt\":\"2026-12-18T10:00:00Z\",\"attachments\":[]}}";
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        if (password is not null)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(CrmHost.InboundUser + ":" + password)));
        }

        return (await client.SendAsync(request)).StatusCode;
    }

    [Fact]
    [Trait("requirement", "E3")]
    public async Task The_endpoint_rejects_an_unknown_registration_and_a_wrong_secret_and_a_repeat_is_one_effect()
    {
        await using var host = new CrmHost();
        await host.SetInboundSecretAsync();
        var hook = host.Anonymous();
        Assert.True((int)await HookAsync(hook, "/hooks/crm/mail/nobody", "<h0@x>", CrmHost.InboundSecret) is >= 400);
        Assert.True((int)await HookAsync(hook, "/hooks/crm/mail/alpha", "<h1@x>", "wrong") is 401 or 403);
        Assert.True((int)await HookAsync(hook, "/hooks/crm/mail/alpha", "<h1@x>", null) is 401 or 403);
        Assert.Equal(0, (await CrmHost.ReadAsync(await host.Client(CrmHost.Ann).GetAsync("/api/v1/crm/mail/review"))).GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, await HookAsync(hook, "/hooks/crm/mail/alpha", "<h2@x>", CrmHost.InboundSecret));
        Assert.Equal(HttpStatusCode.OK, await HookAsync(hook, "/hooks/crm/mail/alpha", "<h2@x>", CrmHost.InboundSecret));
        Assert.Equal(1, (await CrmHost.ReadAsync(await host.Client(CrmHost.Ann).GetAsync("/api/v1/crm/mail/review"))).GetProperty("items").GetArrayLength());
    }
}
