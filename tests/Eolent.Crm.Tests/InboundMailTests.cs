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
}
