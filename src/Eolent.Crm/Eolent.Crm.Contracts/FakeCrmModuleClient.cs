using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Crm.Contracts;

/// <summary>The error a <see cref="FakeCrmModuleClient"/> throws where the CRM answers with a problem: the code is the one of <see cref="CrmErrors"/> or <c>Eolent.Validation</c>.</summary>
/// <param name="code">The error code.</param>
public sealed class FakeCrmException(string code) : Exception(code)
{
    /// <summary>The error code.</summary>
    public string Code { get; } = code;
}

/// <summary>
/// An in-memory <see cref="ICrmModuleClient"/> for the tests of another module: round-robin pools, templates you register, contacts found or made by address (with merge, conversion and erasure you drive by hand)
/// and the timeline entries a module writes. It keeps the rules the real CRM keeps (an entry is idempotent per module, record and event, an erased contact is refused and shows no entry) but nothing else:
/// no tenant, no permissions, no database. One instance is one module's view of one tenant.
/// </summary>
/// <param name="moduleName">The module's name, as <c>ICrm.ForModule</c> takes it.</param>
public sealed class FakeCrmModuleClient(string moduleName) : ICrmModuleClient
{
    private readonly Dictionary<string, Dictionary<Guid, long>> _pools = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, (string Subject, string Body, string Language)> _templates = [];
    private readonly Dictionary<string, CrmRecordRef> _contactsByEmail = new(StringComparer.Ordinal);
    private readonly Dictionary<CrmRecordRef, CrmRecordRef> _movedTo = [];
    private readonly HashSet<CrmRecordRef> _erased = [];
    private readonly HashSet<string> _erasedEmails = new(StringComparer.Ordinal);
    private readonly List<Entry> _entries = [];
    private long _turn;

    private sealed record Entry(Guid Id, string Key, CrmRecordRef Contact, CrmTimelineEntry Shown);

    /// <inheritdoc />
    public string ModuleName => moduleName;

    /// <summary>Every entry the module wrote and that was not removed by an erasure, oldest first (what a test asserts on).</summary>
    public IReadOnlyList<CrmTimelineEntry> Entries => [.. _entries.Select(static e => e.Shown)];

    /// <summary>The entries on the timeline of one contact (followed to its survivor), newest first; none for an erased contact.</summary>
    public IReadOnlyList<CrmTimelineEntry> TimelineOf(CrmRecordRef contact)
    {
        ArgumentNullException.ThrowIfNull(contact);
        var current = Follow(contact);
        return _erased.Contains(current) ? [] : [.. _entries.Where(e => Follow(e.Contact) == current).Select(static e => e.Shown).OrderByDescending(static e => e.At)];
    }

    /// <summary>Registers a template that <see cref="RenderTemplateAsync"/> fills (fields are written <c>{{module.field}}</c>).</summary>
    public void AddTemplate(Guid id, string subject, string body, string language = "en") => _templates[id] = (subject, body, language);

    /// <summary>Makes a contact exist with this address, as a <c>person</c> (a Parties person) or a <c>lead</c>, and returns its reference.</summary>
    public CrmRecordRef AddContact(string email, string kind = "lead")
    {
        var contact = new CrmRecordRef(kind, Guid.NewGuid());
        _contactsByEmail[Normalise(email)] = contact;
        return contact;
    }

    /// <summary>Records that <paramref name="from"/> was merged into <paramref name="survivor"/> (or converted into a person): its id now stands for the survivor.</summary>
    public void Merge(CrmRecordRef from, CrmRecordRef survivor) => _movedTo[from] = survivor;

    /// <summary>Erases a contact: its entries are gone, it is refused from now on, and so is its address.</summary>
    public void Erase(CrmRecordRef contact)
    {
        ArgumentNullException.ThrowIfNull(contact);
        _erased.Add(contact);
        _entries.RemoveAll(e => Follow(e.Contact) == contact);
        foreach (var email in _contactsByEmail.Where(p => p.Value == contact).Select(static p => p.Key).ToList())
        {
            _contactsByEmail.Remove(email);
            _erasedEmails.Add(email);
        }
    }

    /// <inheritdoc />
    public Task<Guid?> NextAssigneeAsync(string name, IReadOnlyCollection<Guid> candidates, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100)
        {
            throw new FakeCrmException("Eolent.Validation");
        }

        if (candidates.Count == 0)
        {
            return Task.FromResult<Guid?>(null);
        }

        var pool = _pools.TryGetValue(moduleName + ":" + name.Trim(), out var known) ? known : _pools[moduleName + ":" + name.Trim()] = [];
        var next = candidates.Distinct().OrderBy(id => pool.TryGetValue(id, out var turn) ? turn : 0).ThenBy(static id => id).First();
        pool[next] = ++_turn;
        return Task.FromResult<Guid?>(next);
    }

    /// <inheritdoc />
    public Task<CrmRenderedTemplate> RenderTemplateAsync(Guid templateId, CrmRecordRef recipient, IReadOnlyDictionary<string, string> fields, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        ArgumentNullException.ThrowIfNull(fields);
        if (!_templates.TryGetValue(templateId, out var template))
        {
            throw new FakeCrmException("Eolent.NotFound");
        }

        if (fields.Keys.Any(k => !k.StartsWith(moduleName + ".", StringComparison.Ordinal)))
        {
            throw new FakeCrmException("Eolent.Validation");
        }

        var current = Follow(recipient);
        var mergedLead = recipient.Kind == "lead" && current.Kind == "lead" && current != recipient;
        if (_erased.Contains(current) || mergedLead)
        {
            throw new FakeCrmException(CrmErrors.ContactErased);
        }

        string Fill(string text)
        {
            foreach (var (key, value) in fields)
            {
                text = text.Replace("{{" + key + "}}", value, StringComparison.Ordinal);
            }

            return text.Contains("{{", StringComparison.Ordinal) ? throw new FakeCrmException("Eolent.Validation") : text;
        }

        return Task.FromResult(new CrmRenderedTemplate(Fill(template.Subject), Fill(template.Body), template.Language));
    }

    /// <inheritdoc />
    public Task<CrmRecordRef> FindOrCreateContactByEmailAsync(string email, string? displayName, CancellationToken cancellationToken)
    {
        var key = Normalise(email);
        if (!key.Contains('@', StringComparison.Ordinal) || key.Length > 320 || key.Any(char.IsWhiteSpace))
        {
            throw new FakeCrmException("Eolent.Validation");
        }

        if (_erasedEmails.Contains(key))
        {
            throw new FakeCrmException(CrmErrors.ContactErased);
        }

        if (!_contactsByEmail.TryGetValue(key, out var contact))
        {
            contact = _contactsByEmail[key] = new CrmRecordRef("lead", Guid.NewGuid());
        }

        return Task.FromResult(Check(Follow(contact)));
    }

    /// <inheritdoc />
    public Task<CrmRecordRef> ResolveContactAsync(CrmRecordRef contact, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contact);
        if (contact.Kind is not ("lead" or "person") || contact.Id == Guid.Empty)
        {
            throw new FakeCrmException("Eolent.Validation");
        }

        return Task.FromResult(Check(Follow(contact)));
    }

    /// <inheritdoc />
    public Task<Guid> AppendTimelineEntryAsync(CrmRecordRef contact, CrmTimelineAppend entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contact);
        ArgumentNullException.ThrowIfNull(entry);
        static bool Bad(string? text, int max, bool colon) => string.IsNullOrWhiteSpace(text) || text.Trim().Length > max || text.Any(char.IsControl) || colon && text.Contains(':', StringComparison.Ordinal);
        if (Bad(entry.RecordId, 128, true) || Bad(entry.EventId, 128, true) || Bad(entry.Kind, 100, false) || Bad(entry.Title, 255, false)
            || (string.IsNullOrWhiteSpace(entry.Link) ? null : entry.Link.Trim()) is { } link && (link.Length > 500 || !(link.StartsWith('/') && !(link.Length > 1 && link[1] is '/' or '\\') || Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")))
        {
            throw new FakeCrmException("Eolent.Validation");
        }

        var current = Check(Follow(contact));
        var key = moduleName + ":" + entry.RecordId.Trim() + ":" + entry.EventId.Trim();
        if (_entries.FirstOrDefault(e => e.Key == key) is { } first)
        {
            return Task.FromResult(first.Id);
        }

        var id = Guid.NewGuid();
        _entries.Add(new Entry(id, key, current, new CrmTimelineEntry("activity", id, entry.OccurredAt ?? DateTimeOffset.UtcNow, "module", entry.Title.Trim(), moduleName, entry.Kind.Trim(), string.IsNullOrWhiteSpace(entry.Link) ? null : entry.Link.Trim())));
        return Task.FromResult(id);
    }

    private static string Normalise(string? email) => (email ?? string.Empty).Trim().ToLowerInvariant();

    private CrmRecordRef Follow(CrmRecordRef contact)
    {
        for (var hop = 0; hop < 10 && _movedTo.TryGetValue(contact, out var next); hop++)
        {
            contact = next;
        }

        return contact;
    }

    private CrmRecordRef Check(CrmRecordRef contact) => _erased.Contains(contact) ? throw new FakeCrmException(CrmErrors.ContactErased) : contact;
}
