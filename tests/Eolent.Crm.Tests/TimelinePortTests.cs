using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Eolent.Crm.Tests;

/// <summary>The entries another module writes on the timeline of a contact (PRD K1, M4).</summary>
public sealed class TimelinePortTests
{
    private static async Task<(HttpResponseMessage Response, JsonElement Body)> PostAsync(HttpClient client, string url, object? body, string? etag = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = CrmHost.Json(body ?? new { }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        var response = await client.SendAsync(request);
        return (response, response.StatusCode == HttpStatusCode.NoContent ? default : await CrmHost.ReadAsync(response));
    }

    private static async Task<Guid> LeadAsync(HttpClient client, string name, string email)
        => (await PostAsync(client, "/api/v1/crm/leads", new { name, email })).Body.GetProperty("id").GetGuid();

    private static Task<(HttpResponseMessage Response, JsonElement Body)> AppendAsync(HttpClient client, Guid lead, string eventId, string title = "Ticket 42 opened", string? link = "/helpdesk/tickets/42", string recordId = "42")
        => PostAsync(client, "/test/crm/timeline/append", new { module = "helpdesk", kind = "lead", id = lead, recordId, eventId, entryKind = "ticket.created", title, link });

    private static async Task<JsonElement[]> PersonTimelineAsync(HttpClient client, Guid person)
        => JsonDocument.Parse(await client.GetStringAsync($"/test/crm/timeline?kind=person&id={person}&limit=50")).RootElement.EnumerateArray().ToArray();

    private static async Task<JsonElement[]> TimelineAsync(HttpClient client, Guid lead)
        => JsonDocument.Parse(await client.GetStringAsync($"/test/crm/timeline?kind=lead&id={lead}&limit=50")).RootElement.EnumerateArray().ToArray();

    [Fact]
    [Trait("requirement", "K1")]
    public async Task An_entry_shows_on_the_timeline_once_however_often_it_is_written_and_stays_out_of_the_activity_lists()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = await LeadAsync(ann, "Eve Adams", "eve@example.test");
        var (first, written) = await AppendAsync(ann, lead, "created-1");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var id = written.GetProperty("id").GetGuid();
        Assert.Equal(id, (await AppendAsync(ann, lead, "created-1", title: "Another title")).Body.GetProperty("id").GetGuid());
        Assert.NotEqual(id, (await AppendAsync(ann, lead, "replied-1", title: "Ticket 42 answered")).Body.GetProperty("id").GetGuid());
        Assert.NotEqual(id, (await AppendAsync(ann, lead, "created-1", recordId: "43")).Body.GetProperty("id").GetGuid());

        var entries = (await TimelineAsync(ann, lead)).Where(static e => e.GetProperty("kind").GetString() == "module").ToArray();
        Assert.Equal(3, entries.Length);
        var shown = entries.Single(e => e.GetProperty("id").GetGuid() == id);
        Assert.Equal("Ticket 42 opened", shown.GetProperty("subject").GetString());
        Assert.Equal("helpdesk", shown.GetProperty("module").GetString());
        Assert.Equal("ticket.created", shown.GetProperty("sourceKind").GetString());
        Assert.Equal("/helpdesk/tickets/42", shown.GetProperty("link").GetString());

        var http = (await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/timeline?filter[record]=lead:" + lead))).GetProperty("items").EnumerateArray().Where(static i => i.GetProperty("kind").GetString() == "module").ToArray();
        Assert.Equal(3, http.Length);
        Assert.Equal("helpdesk", http[0].GetProperty("module").GetString());
        Assert.DoesNotContain((await CrmHost.ReadAsync(await ann.GetAsync("/api/v1/crm/activities"))).GetProperty("items").EnumerateArray(), static i => i.GetProperty("kind").GetString() == "module");
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task An_entry_of_a_module_cannot_be_changed_re_linked_or_deleted_by_hand()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = await LeadAsync(ann, "Eve Adams", "eve@example.test");
        var id = (await AppendAsync(ann, lead, "created-1")).Body.GetProperty("id").GetGuid();
        var url = "/api/v1/crm/activities/" + id;
        var version = "\"" + (await CrmHost.ReadAsync(await ann.GetAsync(url))).GetProperty("version").GetString() + "\"";
        using var patch = new HttpRequestMessage(HttpMethod.Patch, url) { Content = new StringContent("{\"subject\":\"Changed\"}", System.Text.Encoding.UTF8, "application/merge-patch+json") };
        patch.Headers.TryAddWithoutValidation("If-Match", version);
        Assert.Equal(HttpStatusCode.Conflict, (await ann.SendAsync(patch)).StatusCode);
        using var links = new HttpRequestMessage(HttpMethod.Put, url + "/links") { Content = CrmHost.Json(new { links = Array.Empty<object>() }) };
        links.Headers.TryAddWithoutValidation("If-Match", version);
        Assert.Equal(HttpStatusCode.Conflict, (await ann.SendAsync(links)).StatusCode);
        using var delete = new HttpRequestMessage(HttpMethod.Delete, url);
        delete.Headers.TryAddWithoutValidation("If-Match", version);
        Assert.Equal(HttpStatusCode.Conflict, (await ann.SendAsync(delete)).StatusCode);
        Assert.Single((await TimelineAsync(ann, lead)), static e => e.GetProperty("kind").GetString() == "module");
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task An_entry_with_a_bad_field_or_a_link_that_is_not_a_page_is_refused()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = await LeadAsync(ann, "Eve Adams", "eve@example.test");
        foreach (var link in new[] { "javascript:alert(1)", "//evil.example.com/x", "/\\evil.example.com/x", "ftp://files.example.com/a", "tickets/42", new string('a', 501) })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await AppendAsync(ann, lead, "e1", link: link)).Response.StatusCode);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await AppendAsync(ann, lead, "e:1")).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await AppendAsync(ann, lead, "e1", recordId: "4:2")).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await AppendAsync(ann, lead, "e1", title: new string('t', 256))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AppendAsync(ann, lead, "e1", link: "https://tickets.example.com/42")).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AppendAsync(ann, lead, "e2", link: null)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await AppendAsync(ann, Guid.NewGuid(), "e3")).Response.StatusCode);
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task A_merge_moves_the_entries_to_the_survivor_and_a_write_to_the_merged_lead_lands_there()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var survivor = await LeadAsync(ann, "Eve Adams", "eve@example.test");
        var other = await LeadAsync(ann, "E. Adams", "eve.adams@example.test");
        var first = (await AppendAsync(ann, other, "created-1")).Body.GetProperty("id").GetGuid();
        var version = (await ann.GetAsync("/api/v1/crm/leads/" + survivor)).Headers.ETag!.ToString();
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(ann, $"/api/v1/crm/leads/{survivor}/actions/merge", new { otherLeadId = other }, version)).Response.StatusCode);

        var later = (await AppendAsync(ann, other, "replied-1", title: "Ticket 42 answered")).Body.GetProperty("id").GetGuid();
        var ids = (await TimelineAsync(ann, survivor)).Where(static e => e.GetProperty("kind").GetString() == "module").Select(static e => e.GetProperty("id").GetGuid()).ToArray();
        Assert.Contains(first, ids);
        Assert.Contains(later, ids);
        Assert.Equal(first, (await AppendAsync(ann, survivor, "created-1")).Body.GetProperty("id").GetGuid());
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task Erasing_a_parties_person_removes_the_entries_on_that_person()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var person = await host.CreatePersonAsync("Eve", "Adams", "eve@example.test");
        var (response, written) = await PostAsync(ann, "/test/crm/timeline/append", new { module = "helpdesk", kind = "person", id = person, recordId = "42", eventId = "created-1", entryKind = "ticket.created", title = "Ticket 42 opened", link = "/helpdesk/tickets/42" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single((await PersonTimelineAsync(ann, person)), static e => e.GetProperty("kind").GetString() == "module");
        await host.ErasePartyAsync("person", person);
        Assert.DoesNotContain((await PersonTimelineAsync(ann, person)), static e => e.GetProperty("kind").GetString() == "module");
        Assert.True(written.GetProperty("id").GetGuid() != Guid.Empty);
    }

    [Fact]
    [Trait("requirement", "K1")]
    public async Task Erasing_the_contact_removes_its_entries_and_refuses_new_ones()
    {
        await using var host = new CrmHost();
        var ann = host.Client(CrmHost.Ann);
        var lead = await LeadAsync(ann, "Eve Adams", "eve@example.test");
        await AppendAsync(ann, lead, "created-1");
        Assert.Single((await TimelineAsync(ann, lead)), static e => e.GetProperty("kind").GetString() == "module");
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(ann, $"/api/v1/crm/leads/{lead}/actions/erase", null)).Response.StatusCode);

        Assert.DoesNotContain((await TimelineAsync(ann, lead)), static e => e.GetProperty("kind").GetString() == "module");
        var (response, body) = await AppendAsync(ann, lead, "created-2");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("Crm.Contacts.Erased", body.GetRawText(), StringComparison.Ordinal);
        // The key of the removed entry is free again: a repeat of an event that was erased with its contact does not bring it back, because the contact is refused first.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await AppendAsync(ann, lead, "created-1")).Response.StatusCode);
    }
}
