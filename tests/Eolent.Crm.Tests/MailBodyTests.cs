using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Mail;

namespace Eolent.Crm.Tests;

/// <summary>The body of a logged message is a file of the files module, and the bodies logged before that move there (PRD E5).</summary>
public sealed class MailBodyTests
{
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object? body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = body is null ? null : CrmHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        return (response, response.StatusCode == HttpStatusCode.NoContent ? default : await CrmHost.ReadAsync(response));
    }

    private static InboundMailMessage Mail(string id, string from, string text, DateTimeOffset? at = null, string to = "log@crm.example.test")
        => new(id, new InboundMailAddress(from, "Sender"), [new InboundMailAddress(to)], "Re: offer", at ?? DateTimeOffset.UtcNow, [new InboundMailAttachment("offer.pdf", "application/pdf", 1234)], Text: text);

    [Fact]
    [Trait("requirement", "E5")]
    public async Task The_body_of_a_received_message_is_a_file_of_the_message_and_not_a_column_of_its_row()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        await PostAsync(ann, "/api/v1/crm/leads", new { name = "Lena", email = "lena@example.test" });
        await host.ReceiveAsync(Mail("<b1@x>", "lena@example.test", "Hello, ščř ✓"));
        var id = await host.MessageIdAsync("<b1@x>");

        var (column, file) = await host.BodyOfRowAsync(id);
        Assert.Null(column);
        Assert.NotNull(file);
        Assert.Equal(1, await host.BodyFileCountAsync(id));
        var shown = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/emails/" + id));
        Assert.Equal("Hello, ščř ✓", shown.GetProperty("body").GetString());
        Assert.Equal("Re: offer", shown.GetProperty("subject").GetString());
    }

    [Fact]
    [Trait("requirement", "E5")]
    public async Task A_message_without_text_has_no_file_and_a_sent_message_keeps_its_body_in_a_file()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Lena", email = "lena@example.test" })).Body.GetProperty("id").GetGuid();
        await host.ReceiveAsync(Mail("<b2@x>", "lena@example.test", string.Empty));
        var empty = await host.MessageIdAsync("<b2@x>");
        Assert.Equal((null, null), await host.BodyOfRowAsync(empty));
        Assert.Equal(0, await host.BodyFileCountAsync(empty));

        var (response, sent) = await PostAsync(ann, "/api/v1/crm/emails", new { subject = "Hi", body = "Dear Lena", recipients = new[] { new { kind = "lead", id = lead } } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = sent.GetProperty("items")[0].GetProperty("messageId").GetGuid();
        var (column, file) = await host.BodyOfRowAsync(id);
        Assert.Null(column);
        Assert.NotNull(file);
        Assert.Equal("Dear Lena", (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/emails/" + id))).GetProperty("body").GetString());
    }

    [Fact]
    [Trait("requirement", "E5")]
    public async Task A_body_that_is_longer_than_the_limit_is_cut_and_the_message_is_still_logged()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        await PostAsync(ann, "/api/v1/crm/leads", new { name = "Lena", email = "lena@example.test" });
        await host.ReceiveAsync(Mail("<b3@x>", "lena@example.test", new string('a', Application.MailBodies.MaxChars + 5)));
        var id = await host.MessageIdAsync("<b3@x>");
        Assert.Equal(Application.MailBodies.MaxChars, (await host.ReadBodyAsync(id))!.Length);
    }

    [Fact]
    [Trait("requirement", "E5")]
    public async Task Bodies_that_are_still_in_their_rows_move_into_files_once_and_read_the_same_before_and_after()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var old = await host.AddLegacyMessageAsync("Old text");
        var empty = await host.AddLegacyMessageAsync(string.Empty);
        Assert.Equal("Old text", (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/emails/" + old))).GetProperty("body").GetString());

        Assert.Equal(2, await host.RunMoveBodiesAsync());
        Assert.Equal(0, await host.RunMoveBodiesAsync());
        var (column, file) = await host.BodyOfRowAsync(old);
        Assert.Null(column);
        Assert.NotNull(file);
        Assert.Equal("Old text", (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/emails/" + old))).GetProperty("body").GetString());
        Assert.Equal(1, await host.BodyFileCountAsync(old));
        Assert.Equal((null, null), await host.BodyOfRowAsync(empty));
        Assert.Equal(0, await host.BodyFileCountAsync(empty));
    }

    [Fact]
    [Trait("requirement", "E5")]
    public async Task A_backlog_larger_than_one_batch_drains_in_one_run_and_a_row_with_an_empty_body_moves_to_no_file()
    {
        await using var host = new CrmHost();
        var ids = new System.Collections.Generic.List<Guid>();
        for (var i = 0; i < 230; i++)
        {
            ids.Add(await host.AddLegacyMessageAsync(i == 0 ? string.Empty : "Body " + i));
        }

        Assert.Equal(230, await host.RunMoveBodiesAsync());
        Assert.Equal(0, await host.RunMoveBodiesAsync());
        Assert.Equal((null, null), await host.BodyOfRowAsync(ids[0]));
        Assert.Equal(0, await host.BodyFileCountAsync(ids[0]));
        var (column, file) = await host.BodyOfRowAsync(ids[229]);
        Assert.Null(column);
        Assert.NotNull(file);
        Assert.Equal("Body 229", await host.ReadBodyAsync(ids[229]));
    }

    [Fact]
    [Trait("requirement", "E5")]
    public async Task The_body_goes_with_the_message_when_its_people_are_erased_or_its_unreviewed_mail_expires()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var eve = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Eve Adams", email = "eve@example.test" })).Body.GetProperty("id").GetGuid();
        await host.ReceiveAsync(Mail("<b4@x>", "eve@example.test", "Secret", to: "eve@example.test"));
        var id = await host.MessageIdAsync("<b4@x>");
        Assert.Equal(1, await host.BodyFileCountAsync(id));
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(ann, $"/api/v1/crm/leads/{eve}/actions/erase", null)).Response.StatusCode);
        Assert.Equal(0, await host.BodyFileCountAsync(id));
        Assert.Null(await host.ReadBodyAsync(id));
        Assert.Equal((null, null), await host.BodyOfRowAsync(id));

        await host.ReceiveAsync(Mail("<b5@x>", "stranger@example.test", "Unmatched", DateTimeOffset.UtcNow.AddDays(-45)));
        var stranger = await host.MessageIdAsync("<b5@x>");
        Assert.Equal(1, await host.BodyFileCountAsync(stranger));
        Assert.Equal(1, await host.PurgeUnmatchedAsync());
        Assert.Equal(0, await host.BodyFileCountAsync(stranger));
    }
}
