using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Crm.Application;
using Eolent.Crm.Infrastructure;
using Eolent.Kernel.Mail;
using MimeKit;

namespace Eolent.Crm.Tests;

/// <summary>Mailbox sync over IMAP and the removal of a mailbox with its records (PRD E4, D3).</summary>
public sealed class MailboxTests
{
    private const string Password = "s3cret-Pa55-word";

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = CrmHost.Json(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        return (response, await CrmHost.ReadAsync(response));
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PatchAsync(HttpClient client, string url, object body, string? version)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, url) { Content = CrmHost.Json(body) };
        if (version is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", "\"" + version + "\"");
        }

        var response = await client.SendAsync(request);
        return (response, await CrmHost.ReadAsync(response));
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string name = "Sales", string[]? folders = null)
    {
        var (response, body) = await PostAsync(client, "/api/v1/crm/mailboxes", new { name, host = "imap.example.test", port = 993, userName = "sales@example.test", password = Password, folders });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return body.GetProperty("id").GetGuid();
    }

    private static InboundMailMessage Mail(string id, string from, string to = "sales@example.test", string subject = "Offer")
        => new(id, new InboundMailAddress(from, "Sender"), [new InboundMailAddress(to)], subject, DateTimeOffset.UtcNow, [new InboundMailAttachment("offer.pdf", "application/pdf", 1234)], Text: "Hello, this is the body.");

    private static async Task<int> EmailActivitiesOfAsync(HttpClient client, Guid lead)
    {
        var timeline = (await CrmHost.ReadAsync(await client.GetAsync("/api/v1/crm/timeline?filter[record]=lead:" + lead))).GetProperty("items");
        return timeline.EnumerateArray().Count(static i => i.GetProperty("kind").GetString() == "email");
    }

    [Fact]
    [Trait("requirement", "E4")]
    public async Task An_administrator_registers_a_mailbox_and_its_password_is_never_returned_stored_in_clear_or_published()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var id = await RegisterAsync(ann);
        var shown = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/mailboxes/" + id));
        Assert.Equal("active", shown.GetProperty("status").GetString());
        Assert.Equal("INBOX", Assert.Single(shown.GetProperty("folders").EnumerateArray()).GetString());
        var list = await (await ann.GetAsync("/api/v1/crm/mailboxes")).Content.ReadAsStringAsync();
        Assert.Contains(id.ToString(), list, StringComparison.Ordinal);
        var second = await RegisterAsync(ann, "Support", ["INBOX", "Archive"]);
        var items = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/mailboxes"))).GetProperty("items").EnumerateArray().ToDictionary(static i => i.GetProperty("id").GetGuid());
        Assert.Equal(["INBOX"], items[id].GetProperty("folders").EnumerateArray().Select(static f => f.GetString()));
        Assert.Equal(["Archive", "INBOX"], items[second].GetProperty("folders").EnumerateArray().Select(static f => f.GetString()));
        Assert.DoesNotContain(Password, shown.GetRawText() + list, StringComparison.Ordinal);
        Assert.DoesNotContain("assword\":\"", shown.GetRawText(), StringComparison.Ordinal);

        // Stored protected under the record's purpose, and nowhere in the audit entries or events.
        var stored = await host.StoredPasswordAsync(id);
        Assert.NotEmpty(stored);
        Assert.DoesNotContain(Password, stored, StringComparison.Ordinal);
        foreach (var (_, json) in await host.OutboxAsync())
        {
            Assert.DoesNotContain(Password, json, StringComparison.Ordinal);
            Assert.DoesNotContain(stored, json, StringComparison.Ordinal);
        }

        // Only an administrator may register or read a mailbox; a bad port or an empty password is refused.
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client(CrmHost.Bob).GetAsync("/api/v1/crm/mailboxes")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/mailboxes", new { name = "X", host = "imap.example.test", port = 0, userName = "u", password = Password })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/mailboxes", new { name = "X", host = "imap.example.test", port = 993, userName = "u", password = "" })).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(ann, "/api/v1/crm/mailboxes", new { name = "X", host = "not a host", port = 993, userName = "u", password = Password })).Response.StatusCode);
    }

    [Fact]
    [Trait("requirement", "E4")]
    public async Task The_job_starts_at_the_end_of_a_folder_logs_new_matching_mail_once_and_keeps_its_position()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Lena", email = "lena@example.test" })).Body.GetProperty("id").GetGuid();
        host.Imap.AddFolder("INBOX");
        host.Imap.Add("INBOX", Mail("<old@x>", "lena@example.test"));
        var id = await RegisterAsync(ann);

        // The first run only takes the position: mail that was there before is not read.
        await host.RunMailboxPollAsync();
        Assert.False(await host.MessageExistsAsync("<old@x>"));
        Assert.Equal(Password, host.Imap.LastPassword);
        Assert.Equal((1L, 1L), ((await host.MailboxStateAsync(id, "INBOX")).LastUid!.Value, (await host.MailboxStateAsync(id, "INBOX")).Validity!.Value));

        host.Imap.Add("INBOX", Mail("<n1@x>", "LENA@example.test"));
        host.Imap.Add("INBOX", Mail("<n2@x>", "stranger@example.test"));
        host.Imap.Add("INBOX", null);
        host.Imap.Add("INBOX", Mail("<n3@x>", "lena@example.test") with { To = [] });
        await host.RunMailboxPollAsync();
        Assert.Equal(1, await EmailActivitiesOfAsync(ann, lead));
        Assert.Equal(2, await host.CountMailboxMessagesAsync(id));
        Assert.Equal(1, (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/mail/review"))).GetProperty("items").GetArrayLength());

        // A message that was skipped (no sender, no recipient) moved the position too; a second run and a repeated Message-Id change nothing.
        Assert.Equal(5L, (await host.MailboxStateAsync(id, "INBOX")).LastUid);
        host.Imap.Add("INBOX", Mail("<n1@x>", "lena@example.test"));
        await host.RunMailboxPollAsync();
        await host.RunMailboxPollAsync();
        Assert.Equal(1, await EmailActivitiesOfAsync(ann, lead));
        Assert.Equal(2, await host.CountMailboxMessagesAsync(id));
        Assert.Equal(6L, (await host.MailboxStateAsync(id, "INBOX")).LastUid);
        Assert.All(host.Imap.Reads, static r => Assert.Equal(("imap.example.test", 993, "sales@example.test"), (r.Host, r.Port, r.User)));
    }

    [Fact]
    [Trait("requirement", "E4")]
    public async Task A_folder_whose_uid_validity_changed_starts_again_from_its_end_and_reads_every_chosen_folder()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Lena", email = "lena@example.test" })).Body.GetProperty("id").GetGuid();
        host.Imap.AddFolder("INBOX");
        host.Imap.AddFolder("Sent");
        var id = await RegisterAsync(ann, folders: ["INBOX", "Sent", "INBOX"]);
        Assert.Equal(2, await host.FolderCountAsync(id));
        await host.RunMailboxPollAsync();
        host.Imap.Add("Sent", Mail("<s1@x>", "sales@example.test", to: "lena@example.test"));
        host.Imap.ChangeValidity("INBOX", 2);
        host.Imap.Add("INBOX", Mail("<after-reset@x>", "lena@example.test"));
        await host.RunMailboxPollAsync();

        // The sent message is logged; the INBOX only moved to its new end, so the message that arrived before the reset was seen is not read.
        Assert.Equal(1, await EmailActivitiesOfAsync(ann, lead));
        Assert.Equal(2L, (await host.MailboxStateAsync(id, "INBOX")).Validity);
        Assert.False(await host.MessageExistsAsync("<after-reset@x>"));
    }

    [Fact]
    [Trait("requirement", "E4")]
    public async Task A_mailbox_that_fails_five_runs_is_marked_failed_with_an_audit_entry_and_an_event_without_credentials_and_can_be_turned_on_again()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        host.Imap.AddFolder("INBOX");
        var id = await RegisterAsync(ann);
        await host.RunMailboxPollAsync();
        host.Imap.Fail = true;
        for (var i = 1; i <= 4; i++)
        {
            await host.RunMailboxPollAsync();
            Assert.Equal(("active", i), ((await host.MailboxStateAsync(id, "INBOX")).Status, (await host.MailboxStateAsync(id, "INBOX")).Failures));
        }

        await host.RunMailboxPollAsync();
        Assert.Equal("failed", (await host.MailboxStateAsync(id, "INBOX")).Status);
        var outbox = await host.OutboxAsync();
        var failed = Assert.Single(outbox, static m => m.Type == "crm.mailbox.failed");
        Assert.Contains(id.ToString(), failed.Json, StringComparison.Ordinal);
        Assert.Contains(outbox, static m => m.Type == "audit.entry.recorded" && m.Json.Contains("\"fail\"", StringComparison.Ordinal));
        foreach (var (type, json) in outbox)
        {
            Assert.DoesNotContain(Password, json, StringComparison.Ordinal);
            if (type == "crm.mailbox.failed" || json.Contains("\"fail\"", StringComparison.Ordinal))
            {
                Assert.DoesNotContain("imap.example.test", json, StringComparison.Ordinal);
                Assert.DoesNotContain("sales@example.test", json, StringComparison.Ordinal);
            }
        }

        // A failed mailbox is left alone until an administrator turns it on again.
        var reads = host.Imap.Reads.Count;
        await host.RunMailboxPollAsync();
        Assert.Equal(reads, host.Imap.Reads.Count);
        host.Imap.Fail = false;
        var shown = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/mailboxes/" + id));
        Assert.Equal("failed", shown.GetProperty("status").GetString());
        var (response, body) = await PatchAsync(ann, "/api/v1/crm/mailboxes/" + id, new { active = true }, shown.GetProperty("version").GetString());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("active", body.GetProperty("status").GetString());
        await host.RunMailboxPollAsync();
        Assert.Equal(("active", 0), ((await host.MailboxStateAsync(id, "INBOX")).Status, (await host.MailboxStateAsync(id, "INBOX")).Failures));
    }

    [Fact]
    [Trait("requirement", "E4")]
    public async Task A_change_needs_the_current_version_and_new_credentials_take_the_positions_away()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        host.Imap.AddFolder("INBOX");
        host.Imap.AddFolder("Archive");
        var id = await RegisterAsync(ann);
        await host.RunMailboxPollAsync();
        var shown = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/mailboxes/" + id));
        var version = shown.GetProperty("version").GetString();
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await PatchAsync(ann, "/api/v1/crm/mailboxes/" + id, new { name = "Renamed" }, null)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await PatchAsync(ann, "/api/v1/crm/mailboxes/" + id, new { name = "Renamed" }, "stale")).Response.StatusCode);
        var (response, body) = await PatchAsync(ann, "/api/v1/crm/mailboxes/" + id, new { name = "Renamed", folders = new List<string> { "INBOX", "Archive" } }, version);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, body.GetProperty("folders").GetArrayLength());
        Assert.Equal(1L, (await host.MailboxStateAsync(id, "INBOX")).Validity);

        // The version moved with the change: the old one is stale.
        Assert.NotEqual(version, body.GetProperty("version").GetString());
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await PatchAsync(ann, "/api/v1/crm/mailboxes/" + id, new { name = "Again" }, version)).Response.StatusCode);

        (response, body) = await PatchAsync(ann, "/api/v1/crm/mailboxes/" + id, new { password = "another-Pa55-word" }, body.GetProperty("version").GetString());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("another-Pa55-word", body.GetRawText(), StringComparison.Ordinal);
        Assert.Null((await host.MailboxStateAsync(id, "INBOX")).Validity);
        await host.RunMailboxPollAsync();
        Assert.Equal("another-Pa55-word", host.Imap.LastPassword);
    }

    [Fact]
    [Trait("requirement", "D3")]
    public async Task Removing_a_mailbox_erases_its_messages_addresses_activities_and_folders_and_keeps_other_mail()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = (await PostAsync(ann, "/api/v1/crm/leads", new { name = "Lena", email = "lena@example.test" })).Body.GetProperty("id").GetGuid();
        host.Imap.AddFolder("INBOX");
        var id = await RegisterAsync(ann);
        await host.RunMailboxPollAsync();
        host.Imap.Add("INBOX", Mail("<d1@x>", "lena@example.test"));
        host.Imap.Add("INBOX", Mail("<d2@x>", "stranger@example.test"));
        await host.RunMailboxPollAsync();
        await host.ReceiveAsync(Mail("<keep@x>", "lena@example.test"));
        Assert.Equal(2, await EmailActivitiesOfAsync(ann, lead));
        var messageId = (await host.MessageIdOfAsync(id))!.Value;
        Assert.True(await host.CountParticipantsAsync(messageId) > 0);
        Assert.Equal(1, await host.BodyFileCountAsync(messageId));

        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client(CrmHost.Bob).DeleteAsync("/api/v1/crm/mailboxes/" + id)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ann.DeleteAsync("/api/v1/crm/mailboxes/" + id)).StatusCode);
        Assert.False(await host.MailboxExistsAsync(id));
        Assert.Equal(0, await host.CountMailboxMessagesAsync(id));
        Assert.Equal(0, await host.CountParticipantsAsync(messageId));
        Assert.Equal(0, await host.BodyFileCountAsync(messageId));
        Assert.False(await host.MessageExistsAsync("<d1@x>"));
        Assert.False(await host.MessageExistsAsync("<d2@x>"));
        Assert.True(await host.MessageExistsAsync("<keep@x>"));
        Assert.Equal(1, await EmailActivitiesOfAsync(ann, lead));
        Assert.Equal(0, (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/mail/review"))).GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await ann.GetAsync("/api/v1/crm/mailboxes/" + id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ann.DeleteAsync("/api/v1/crm/mailboxes/" + id)).StatusCode);
        Assert.Contains(await host.OutboxAsync(), static m => m.Type == "audit.entry.recorded" && m.Json.Contains("\"remove\"", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("requirement", "E4")]
    public void A_message_of_the_server_becomes_the_neutral_message_with_names_and_sizes_of_attachments_and_a_stable_id_when_it_has_none()
    {
        var mime = new MimeMessage { Subject = "Offer" };
        mime.From.Add(new MailboxAddress("Lena", "lena@example.test"));
        mime.Cc.Add(new MailboxAddress("Boss", "boss@example.test"));
        mime.Headers.Remove(HeaderId.MessageId);
        mime.InReplyTo = "root@x";
        mime.References.Add("root@x");
        var body = new BodyBuilder { TextBody = "Hello" };
        body.Attachments.Add("offer.pdf", [1, 2, 3], new ContentType("application", "pdf"));
        mime.Body = body.ToMessageBody();
        var connection = new MailboxConnection("imap.example.test", 993, "sales@example.test", Password);
        var now = DateTimeOffset.UtcNow;
        var message = ImapMailboxReader.Convert(mime, connection, "INBOX", 7, 42, now)!;

        // No To header (a blind copy): the mailbox's own address is the recipient. No Message-Id: one that is stable for the folder.
        Assert.Equal("imap:imap.example.test:INBOX:7:42", message.MessageId);
        Assert.Equal("sales@example.test", Assert.Single(message.To).Address);
        Assert.Equal("lena@example.test", message.From.Address);
        Assert.Equal("boss@example.test", Assert.Single(message.Cc!).Address);
        Assert.Equal("Hello", message.Text);
        Assert.Equal("root@x", message.InReplyTo);
        var attachment = Assert.Single(message.Attachments);
        Assert.Equal(("offer.pdf", 3L), (attachment.Name, attachment.Size));
        Assert.Null(attachment.Content);
        message.Validate();

        mime.From.Clear();
        Assert.Null(ImapMailboxReader.Convert(mime, connection, "INBOX", 7, 43, now));
        Assert.DoesNotContain(Password, connection.ToString(), StringComparison.Ordinal);
    }
}
