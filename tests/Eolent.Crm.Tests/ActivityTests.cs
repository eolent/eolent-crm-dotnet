using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Crm.Tests;

/// <summary>The activity and timeline operations over HTTP (PRD A1 to A3, A5, A6).</summary>
public sealed class ActivityTests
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

    private static async Task<Guid> LeadAsync(HttpClient client, string email)
        => (await PostAsync(client, "/api/v1/crm/leads", new { name = "Lena", email })).Body.GetProperty("id").GetGuid();

    [Fact]
    [Trait("requirement", "A1")]
    [Trait("requirement", "A2")]
    public async Task Each_kind_needs_its_times_and_an_activity_needs_between_one_and_twenty_existing_links()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = await LeadAsync(ann, "lena@example.test");
        var links = new[] { new { kind = "lead", recordId = lead } };
        Assert.Equal((HttpStatusCode)400, (await PostAsync(ann, "/api/v1/crm/activities", new { kind = "task", subject = "Call back", links })).Response.StatusCode);
        Assert.Equal((HttpStatusCode)400, (await PostAsync(ann, "/api/v1/crm/activities", new { kind = "meeting", subject = "Demo", startsAt = "2026-12-20T10:00:00Z", endsAt = "2026-12-20T09:00:00Z", links })).Response.StatusCode);
        Assert.Equal((HttpStatusCode)400, (await PostAsync(ann, "/api/v1/crm/activities", new { kind = "email", subject = "x", links })).Response.StatusCode);
        Assert.Equal((HttpStatusCode)400, (await PostAsync(ann, "/api/v1/crm/activities", new { kind = "note", subject = "x", links = Array.Empty<object>() })).Response.StatusCode);
        Assert.Equal((HttpStatusCode)400, (await PostAsync(ann, "/api/v1/crm/activities", new { kind = "note", subject = "x", links = new[] { new { kind = "lead", recordId = Guid.NewGuid() } } })).Response.StatusCode);
        var (ok, call) = await PostAsync(ann, "/api/v1/crm/activities", new { kind = "call", subject = "Intro", body = "Went well", links = new object[] { new { kind = "lead", recordId = lead }, new { kind = "external", module = "orders", entityType = "Order", entityId = "42" } } });
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        Assert.Equal(2, call.GetProperty("links").GetArrayLength());
        Assert.NotNull(call.GetProperty("occurredAt").GetString());
        var (_, meeting) = await PostAsync(ann, "/api/v1/crm/activities", new { kind = "meeting", subject = "Demo", startsAt = "2026-12-20T09:00:00Z", endsAt = "2026-12-20T10:00:00Z", location = "Room 1", links, attendees = new[] { new { kind = "user", id = CrmHost.Bob }, new { kind = "lead", id = lead } } });
        Assert.Equal(2, meeting.GetProperty("attendees").GetArrayLength());
        Assert.Equal((HttpStatusCode)400, (await PostAsync(ann, "/api/v1/crm/activities", new { kind = "note", subject = "x", links, attendees = new[] { new { kind = "user", id = CrmHost.Bob } } })).Response.StatusCode);
        var (patched, changed) = await SendAsync(ann, HttpMethod.Patch, "/api/v1/crm/activities/" + call.GetProperty("id").GetGuid(), call, new { subject = "Intro call" });
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        Assert.Equal("Intro call", changed.GetProperty("subject").GetString());
        var (relinked, after) = await SendAsync(ann, HttpMethod.Put, "/api/v1/crm/activities/" + call.GetProperty("id").GetGuid() + "/links", changed, new { links = new[] { new { kind = "external", module = "orders", entityType = "Order", entityId = "42" } } });
        Assert.Equal(HttpStatusCode.OK, relinked.StatusCode);
        Assert.Single(after.GetProperty("links").EnumerateArray());
        var byLead = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/activities?filter[record]=lead:" + lead))).GetProperty("items");
        Assert.Single(byLead.EnumerateArray());
    }

    /// <summary>The ids of every page of a list, followed by its cursors, for one query.</summary>
    private static async Task<List<string>> AllIdsAsync(HttpClient client, string path)
    {
        var ids = new List<string>();
        string? cursor = null;
        do
        {
            var url = path + (cursor is null ? string.Empty : "&cursor=" + Uri.EscapeDataString(cursor));
            var page = await CrmHost.ReadAsync(await client.GetAsync(url));
            ids.AddRange(page.GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("id").GetString()!));
            cursor = page.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (cursor is not null);
        return ids;
    }

    [Fact]
    [Trait("requirement", "A3")]
    public async Task A_list_can_be_sorted_oldest_first_and_pages_through_in_that_order()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        Guid first = default;
        for (var i = 0; i < 5; i++)
        {
            var id = await LeadAsync(ann, $"asc{i}@example.test");
            first = i == 0 ? id : first;
            await PostAsync(ann, "/api/v1/crm/activities", new { kind = "task", subject = "Task " + i, dueAt = "2026-12-30T10:00:00Z", links = new[] { new { kind = "lead", recordId = id } } });
        }

        foreach (var (path, ascending) in new[]
        {
            ("/api/v1/crm/leads?limit=2&sort=createdAt", "createdAt"),
            ("/api/v1/crm/activities?limit=2&sort=at", "at"),
        })
        {
            var oldestFirst = await AllIdsAsync(ann, path);
            var newestFirst = await AllIdsAsync(ann, path.Replace("sort=" + ascending, "sort=-" + ascending, StringComparison.Ordinal));
            Assert.Equal(5, oldestFirst.Count);
            Assert.Equal(5, oldestFirst.Distinct().Count());
            Assert.Equal(oldestFirst, [.. newestFirst.AsEnumerable().Reverse()]);
        }

        Assert.Equal(first.ToString(), (await AllIdsAsync(ann, "/api/v1/crm/leads?limit=2&sort=createdAt"))[0]);
        Assert.Equal(HttpStatusCode.OK, (await ann.GetAsync("/api/v1/crm/opportunities?sort=createdAt")).StatusCode);
        Assert.Equal((HttpStatusCode)400, (await ann.GetAsync("/api/v1/crm/activities?sort=subject")).StatusCode);
    }

    [Fact]
    [Trait("requirement", "A3")]
    public async Task A_list_has_no_totalCount_unless_it_is_asked_for()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        await LeadAsync(ann, "total@example.test");
        foreach (var path in new[] { "/api/v1/crm/leads", "/api/v1/crm/opportunities", "/api/v1/crm/activities" })
        {
            var plain = await CrmHost.ReadAsync(await ann.GetAsync(path));
            Assert.False(plain.TryGetProperty("totalCount", out _), path + " must omit totalCount by default (API conventions)");
            var counted = await CrmHost.ReadAsync(await ann.GetAsync(path + "?includeTotal=true"));
            Assert.True(counted.TryGetProperty("totalCount", out var n) && n.ValueKind == JsonValueKind.Number, path + " must return totalCount with includeTotal=true");
        }
    }

    [Fact]
    [Trait("requirement", "A3")]
    public async Task A_task_is_done_and_opened_again_and_a_due_task_is_reminded_once()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = await LeadAsync(ann, "lena@example.test");
        var links = new[] { new { kind = "lead", recordId = lead } };
        var (_, task) = await PostAsync(ann, "/api/v1/crm/activities", new { kind = "task", subject = "Send offer", dueAt = "2020-01-01T10:00:00Z", ownerId = CrmHost.Ann, links });
        var (_, note) = await PostAsync(ann, "/api/v1/crm/activities", new { kind = "note", subject = "n", links });
        Assert.Equal((HttpStatusCode)422, (await SendAsync(ann, HttpMethod.Post, "/api/v1/crm/activities/" + note.GetProperty("id").GetGuid() + "/actions/set-done", note, new { done = true })).Response.StatusCode);
        Assert.Equal(1, await host.RunRemindersAsync());
        Assert.Equal(0, await host.RunRemindersAsync());
        Assert.Single(host.Mail.Sent, static m => m.Key.StartsWith("crm:task-reminder:", StringComparison.Ordinal));
        task = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/activities/" + task.GetProperty("id").GetGuid()));
        var (_, done) = await SendAsync(ann, HttpMethod.Post, "/api/v1/crm/activities/" + task.GetProperty("id").GetGuid() + "/actions/set-done", task, new { done = true });
        Assert.NotNull(done.GetProperty("doneAt").GetString());
        Assert.Equal(CrmHost.Ann, done.GetProperty("doneBy").GetGuid());
        var open = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/activities?filter[kind]=task&filter[state]=open&includeTotal=true")));
        Assert.Equal(0, open.GetProperty("totalCount").GetInt32());
        var (_, reopened) = await SendAsync(ann, HttpMethod.Post, "/api/v1/crm/activities/" + task.GetProperty("id").GetGuid() + "/actions/set-done", done, new { done = false });
        Assert.Equal(JsonValueKind.Null, reopened.GetProperty("doneAt").ValueKind);
        Assert.Equal(0, await host.RunRemindersAsync());
    }

    [Fact]
    [Trait("requirement", "A5")]
    public async Task The_timeline_of_a_lead_holds_its_activities_and_status_changes_newest_first_with_paging()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = await LeadAsync(ann, "lena@example.test");
        var links = new[] { new { kind = "lead", recordId = lead } };
        await PostAsync(ann, "/api/v1/crm/activities", new { kind = "note", subject = "one", occurredAt = "2026-12-01T10:00:00Z", links });
        await PostAsync(ann, "/api/v1/crm/activities", new { kind = "note", subject = "two", occurredAt = "2026-12-02T10:00:00Z", links });
        await PostAsync(ann, "/api/v1/crm/activities", new { kind = "note", subject = "three", occurredAt = "2026-12-03T10:00:00Z", links });
        var all = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/timeline?filter[record]=lead:" + lead))).GetProperty("items");
        Assert.Equal(4, all.GetArrayLength());
        Assert.Equal("leadStatus", all[0].GetProperty("type").GetString());
        Assert.Equal(["three", "two", "one"], all.EnumerateArray().Skip(1).Select(static i => i.GetProperty("subject").GetString()!).ToArray());
        var seen = new System.Collections.Generic.List<string>();
        string? cursor = null;
        do
        {
            var page = await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/timeline?filter[record]=lead:" + lead + "&limit=2" + (cursor is null ? string.Empty : "&cursor=" + Uri.EscapeDataString(cursor))));
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(static i => i.GetProperty("id").GetString()!));
            cursor = page.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (cursor is not null);
        Assert.Equal(4, seen.Distinct().Count());
        Assert.Equal((HttpStatusCode)400, (await ann.GetAsync("/api/v1/crm/timeline")).StatusCode);
    }

    [Fact]
    [Trait("requirement", "A6")]
    public async Task Deleting_needs_the_permission_unless_the_owner_deletes_their_own_task_or_note()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var bob = host.Client(CrmHost.Bob);
        var lead = await LeadAsync(ann, "lena@example.test");
        var links = new[] { new { kind = "lead", recordId = lead } };
        var (_, annsCall) = await PostAsync(ann, "/api/v1/crm/activities", new { kind = "call", subject = "c", links });
        var (_, bobsNote) = await PostAsync(bob, "/api/v1/crm/activities", new { kind = "note", subject = "n", links });
        var (_, bobsCall) = await PostAsync(bob, "/api/v1/crm/activities", new { kind = "call", subject = "c2", links });
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.DeleteAsync("/api/v1/crm/activities/" + bobsCall.GetProperty("id").GetGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await bob.DeleteAsync("/api/v1/crm/activities/" + bobsNote.GetProperty("id").GetGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ann.DeleteAsync("/api/v1/crm/activities/" + bobsCall.GetProperty("id").GetGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ann.GetAsync("/api/v1/crm/activities/" + bobsCall.GetProperty("id").GetGuid())).StatusCode);
        var timeline = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/timeline?filter[record]=lead:" + lead))).GetProperty("items");
        Assert.Equal(["c"], timeline.EnumerateArray().Where(static i => i.GetProperty("type").GetString() == "activity").Select(static i => i.GetProperty("subject").GetString()!).ToArray());
        Assert.NotEqual(Guid.Empty, annsCall.GetProperty("id").GetGuid());
    }

    [Fact]
    [Trait("requirement", "A3")]
    public async Task One_task_failing_does_not_block_the_others_and_is_retried_by_the_next_run()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = await LeadAsync(ann, "lena@example.test");
        var links = new[] { new { kind = "lead", recordId = lead } };
        foreach (var subject in new[] { "a", "b", "c" })
        {
            await PostAsync(ann, "/api/v1/crm/activities", new { kind = "task", subject, dueAt = "2020-01-01T10:00:00Z", ownerId = CrmHost.Ann, links });
        }

        Assert.Equal(2, await host.RunFailingRemindersAsync());
        Assert.Equal(1, await host.RunRemindersAsync());
        Assert.Equal(1, host.Mail.Sent.Count(static m => m.Key.StartsWith("crm:task-reminder:", StringComparison.Ordinal)));
    }

    [Fact]
    [Trait("requirement", "A3")]
    public async Task A_task_whose_owner_has_no_address_is_not_marked_so_it_is_reminded_once_mail_works()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = await LeadAsync(ann, "lena@example.test");
        await PostAsync(ann, "/api/v1/crm/activities", new { kind = "task", subject = "x", dueAt = "2020-01-01T10:00:00Z", ownerId = CrmHost.NoMail, links = new[] { new { kind = "lead", recordId = lead } } });
        Assert.Equal(0, await host.RunRemindersAsync());
        Assert.Equal(0, await host.RunRemindersAsync());
        Assert.Empty(host.Mail.Sent);
        Assert.Equal(1, await host.DueTaskCountAsync());
    }

    [Fact]
    [Trait("requirement", "A2")]
    public async Task A_link_or_attendee_that_does_not_exist_is_refused_with_400_and_its_own_code()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var (response, body) = await PostAsync(ann, "/api/v1/crm/activities", new { kind = "note", subject = "x", links = new[] { new { kind = "lead", recordId = Guid.NewGuid() } } });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Crm.Activities.RecordInvalid", body.ToString(), StringComparison.Ordinal);
        var lead = await LeadAsync(ann, "lena@example.test");
        var (response2, body2) = await PostAsync(ann, "/api/v1/crm/activities", new { kind = "meeting", subject = "x", startsAt = "2026-12-20T09:00:00Z", endsAt = "2026-12-20T10:00:00Z", links = new[] { new { kind = "lead", recordId = lead } }, attendees = new[] { new { kind = "person", id = Guid.NewGuid() } } });
        Assert.Equal(HttpStatusCode.BadRequest, response2.StatusCode);
        Assert.Contains("Crm.Activities.RecordInvalid", body2.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("requirement", "A6")]
    public async Task A_read_only_principal_cannot_delete_an_activity()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = await LeadAsync(ann, "lena@example.test");
        var (_, note) = await PostAsync(ann, "/api/v1/crm/activities", new { kind = "note", subject = "n", ownerId = CrmHost.Dan, links = new[] { new { kind = "lead", recordId = lead } } });
        var dan = host.Client(CrmHost.Dan);
        Assert.Equal(HttpStatusCode.OK, (await dan.GetAsync("/api/v1/crm/activities/" + note.GetProperty("id").GetGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await dan.DeleteAsync("/api/v1/crm/activities/" + note.GetProperty("id").GetGuid())).StatusCode);
    }
}
