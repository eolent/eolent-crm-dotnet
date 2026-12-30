using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Eolent.Crm.Contracts;

/// <summary>What another module or the customer's own product gives when it creates a lead (PRD K1, L1). At least a name or an e-mail address is required; nothing else is.</summary>
/// <param name="Name">The name of the person.</param>
/// <param name="Email">The e-mail address.</param>
/// <param name="Phone">The phone number.</param>
/// <param name="CompanyName">The name of the company, as text.</param>
/// <param name="Country">An ISO 3166-1 alpha-2 country code.</param>
/// <param name="Language">The preferred language, a BCP 47 tag.</param>
/// <param name="Source">A code of the tenant's list of lead sources; <c>other</c> when empty.</param>
/// <param name="Note">A free note.</param>
/// <param name="OwnerId">An active user who owns the lead; the caller owns it when empty (PRD L6).</param>
public sealed record NewLead(string? Name, string? Email, string? Phone = null, string? CompanyName = null, string? Country = null, string? Language = null, string? Source = null, string? Note = null, Guid? OwnerId = null);

/// <summary>A signal to record (PRD S1): a fact about one lead, person, company or e-mail address.</summary>
/// <param name="Kind">A code of the tenant's list of signal kinds.</param>
/// <param name="ExternalId">The caller's own id of the fact, unique per kind: a repeat is the same signal.</param>
/// <param name="OccurredAt">When it happened; now when empty.</param>
/// <param name="LeadId">The lead it is about.</param>
/// <param name="PersonId">The Parties person it is about.</param>
/// <param name="CompanyId">The Parties company it is about.</param>
/// <param name="Email">An address: it is attached to the lead or person that has it, or creates a lead when the tenant setting <c>Crm.Signals.CreateLeadForUnknown</c> is on.</param>
/// <param name="Data">A JSON object of at most 4 KiB; keep personal data out of it.</param>
public sealed record NewSignal(string? Kind, string? ExternalId, DateTimeOffset? OccurredAt = null, Guid? LeadId = null, Guid? PersonId = null, Guid? CompanyId = null, string? Email = null, System.Text.Json.JsonElement? Data = null);

/// <summary>A record of the CRM or Parties an activity or a timeline belongs to (PRD K1).</summary>
/// <param name="Kind"><c>lead</c>, <c>person</c>, <c>company</c> or <c>opportunity</c>.</param>
/// <param name="Id">The record.</param>
public sealed record CrmRecordRef(string Kind, Guid Id);

/// <summary>One line of a record's timeline (PRD K1, A5): never an address, body or signal data.</summary>
/// <param name="Type"><c>activity</c>, <c>leadStatus</c>, <c>opportunityStage</c> or <c>signal</c>.</param>
/// <param name="Id">The id of the activity, change or signal.</param>
/// <param name="At">When it happened.</param>
/// <param name="Kind">For an activity its kind, for a signal its kind.</param>
/// <param name="Subject">For an activity its subject.</param>
/// <param name="Module">For an entry another module wrote (<c>Kind</c> is <c>module</c>) the module.</param>
/// <param name="SourceKind">For such an entry the module's own kind of event.</param>
/// <param name="Link">For such an entry the link to the module's record.</param>
public sealed record CrmTimelineEntry(string Type, Guid Id, DateTimeOffset At, string? Kind, string? Subject, string? Module = null, string? SourceKind = null, string? Link = null);

/// <summary>The CRM's facts about a Parties person or company (PRD K1, P1): the empty defaults when it has none.</summary>
/// <param name="PartyKind"><c>person</c> or <c>company</c>.</param>
/// <param name="PartyId">The party.</param>
/// <param name="OwnerId">The owner, or null.</param>
/// <param name="LifecycleStage">The stage code, or null.</param>
/// <param name="Tags">The tags in alphabetical order.</param>
/// <param name="Score">The sum of the live score entries.</param>
public sealed record CrmProfileInfo(string PartyKind, Guid PartyId, Guid? OwnerId, string? LifecycleStage, IReadOnlyList<string> Tags, int Score);

/// <summary>A template prepared for one recipient (PRD K1, E2): nothing is sent or logged by preparing it.</summary>
/// <param name="Subject">The subject with every field filled in.</param>
/// <param name="Body">The body with every field filled in.</param>
/// <param name="Language">The language of the template that was used: the recipient's, then the tenant's default, then the one named.</param>
public sealed record CrmRenderedTemplate(string Subject, string Body, string Language);

/// <summary>An entry a module writes on the timeline of a contact (PRD K1, M4).</summary>
/// <param name="RecordId">The module's own id of the record the entry is about, for example a ticket id (at most 128 characters, no colon).</param>
/// <param name="EventId">The module's own id of the event, unique within the record (at most 128 characters, no colon): a repeat of the same module, record and event is the same entry.</param>
/// <param name="Kind">The module's own kind of event, for example <c>ticket.created</c> (at most 100 characters).</param>
/// <param name="Title">The line the timeline shows (at most 255 characters); keep personal data out of it.</param>
/// <param name="Link">A link to the module's record: a relative path starting with a single <c>/</c> or an http(s) address; null for none.</param>
/// <param name="OccurredAt">When it happened; now when empty.</param>
public sealed record CrmTimelineAppend(string RecordId, string EventId, string Kind, string Title, string? Link = null, DateTimeOffset? OccurredAt = null);

/// <summary>
/// What a module uses of the CRM under its own name (PRD K1): <see cref="ICrm.ForModule"/> gives it. Modules of one application are trusted code (ADR 0009); the name keeps their pools and fields
/// from colliding by mistake and is not a defence against a hostile module.
/// </summary>
public interface ICrmModuleClient
{
    /// <summary>The module's name.</summary>
    string ModuleName { get; }

    /// <summary>
    /// The next person of the pool <c>&lt;module&gt;:&lt;name&gt;</c> among <paramref name="candidates"/>, the active people the caller names: the one assigned longest ago, and a person never assigned first
    /// (ties by id). It returns null for no candidate. The turn is recorded in the caller's unit of work and saved with it, writes no rule firing, and the caller assigns once per record.
    /// </summary>
    Task<Guid?> NextAssigneeAsync(string name, IReadOnlyCollection<Guid> candidates, CancellationToken cancellationToken);

    /// <summary>
    /// Prepares the template <paramref name="templateId"/> for <paramref name="recipient"/> (a person or a lead): the template of the recipient's language, then the tenant's default. The CRM fills its own
    /// fields about the recipient and the caller's <paramref name="fields"/>, each named <c>&lt;module&gt;.&lt;field&gt;</c> with this module's name; a field with no value refuses the call (400), never an empty gap.
    /// A person or an agent needs <c>Crm.Email.Send</c>; with no caller (a webhook, a job, an event handler) it renders as the system.
    /// </summary>
    Task<CrmRenderedTemplate> RenderTemplateAsync(Guid templateId, CrmRecordRef recipient, IReadOnlyDictionary<string, string> fields, CancellationToken cancellationToken);

    /// <summary>
    /// The contact that has this e-mail address, found or made (PRD K1), in the current tenant: a Parties <c>person</c>, else a <c>lead</c> of any status (an open one first), followed to the lead it was merged into
    /// or the person it became; with none, a new lead with <paramref name="displayName"/> and the address. The id is stable: keep it, and call <see cref="ResolveContactAsync"/> before you use it later.
    /// A contact that was erased and an address kept only as a keyed hash of an erased contact are refused with the error <c>Crm.Contacts.Erased</c> (422); an invalid address is a validation error.
    /// Like <see cref="ICrm.CreateLeadAsync"/> and <see cref="ICrm.LogActivityAsync"/> it asks for no CRM permission: a module is trusted code of the same application (ADR 0009) and a user of that module, a support agent, needs no right in the CRM to have a requester.
    /// </summary>
    Task<CrmRecordRef> FindOrCreateContactByEmailAsync(string email, string? displayName, CancellationToken cancellationToken);

    /// <summary>The record a contact id you stored stands for now: the contact itself, the lead it was merged into or the person it became. Unknown is not found (404), erased is <c>Crm.Contacts.Erased</c> (422), a kind other than <c>lead</c> or <c>person</c> is a validation error.</summary>
    Task<CrmRecordRef> ResolveContactAsync(CrmRecordRef contact, CancellationToken cancellationToken);

    /// <summary>
    /// Writes an entry of this module on the timeline of <paramref name="contact"/> (a <c>lead</c> or <c>person</c>, followed to the lead it was merged into or the person it became) and returns its id. It is
    /// idempotent per this module, <see cref="CrmTimelineAppend.RecordId"/> and <see cref="CrmTimelineAppend.EventId"/>: a repeat writes nothing and returns the first entry's id. A merge moves the entry with
    /// the contact's other history and erasing the contact removes it, so <see cref="ICrm.GetTimelineAsync"/> never shows the entries of an erased contact. An erased contact is refused (<c>Crm.Contacts.Erased</c>, 422).
    /// Like the other writes of this contract it asks for no CRM permission: a module is trusted code of the same application (ADR 0009).
    /// </summary>
    Task<Guid> AppendTimelineEntryAsync(CrmRecordRef contact, CrmTimelineAppend entry, CancellationToken cancellationToken);
}

/// <summary>
/// What other modules may use of the CRM (PRD K1, ADR 0009): the module is an optional dependency (ADR 0023), so a module that offers leads works without it. More operations (signals, profiles,
/// activities, the timeline) follow with the steps of the plan that build them.
/// </summary>
public interface ICrm
{
    /// <summary>Creates a lead with the same rules as the HTTP operation and returns its id. An e-mail address that an open lead has already is refused (PRD L4).</summary>
    Task<Guid> CreateLeadAsync(NewLead lead, CancellationToken cancellationToken);

    /// <summary>Records a signal (PRD S1) and returns its id; a repeat of a kind and external id returns the id of the signal recorded the first time and writes nothing. A kind the tenant does not have is refused (S4).</summary>
    Task<Guid> RecordSignalAsync(NewSignal signal, CancellationToken cancellationToken);

    /// <summary>Logs a <c>call</c>, <c>meeting</c>, <c>task</c> or <c>note</c> on a record (PRD K1, A1) and returns its id; the caller owns it. The record has to exist.</summary>
    Task<Guid> LogActivityAsync(CrmRecordRef record, string kind, string subject, string? body, CancellationToken cancellationToken);

    /// <summary>The CRM's profile of a person or company (PRD K1, P1): owner, lifecycle stage, tags and score; the empty defaults when it has none. The party has to exist.</summary>
    Task<CrmProfileInfo> GetProfileAsync(string partyKind, Guid partyId, CancellationToken cancellationToken);

    /// <summary>The client a module uses under its own name (PRD K1); <c>crm</c> is reserved for the CRM's own rules, and a name is lower-case letters, digits and hyphens, starting with a letter.</summary>
    ICrmModuleClient ForModule(string moduleName);

    /// <summary>The newest items of a record's timeline (PRD K1, A5), at most <paramref name="limit"/> (1 to 100), newest first, for a module to show on its own record page.</summary>
    Task<IReadOnlyList<CrmTimelineEntry>> GetTimelineAsync(CrmRecordRef record, int limit, CancellationToken cancellationToken);
}
