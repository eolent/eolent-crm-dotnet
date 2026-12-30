using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Contracts;
using Eolent.Crm.Domain;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Parties.Contracts;

namespace Eolent.Crm.Application;

/// <summary>The names of the settings the signals use.</summary>
public static class CrmSignalSettings
{
    /// <summary>Whether an address that matches nobody creates a lead (PRD S1); default on.</summary>
    public const string CreateLeadForUnknown = "Crm.Signals.CreateLeadForUnknown";
}

/// <summary>What a list of signals is narrowed by.</summary>
/// <param name="Kind">One signal kind, or null.</param>
/// <param name="RecordKind"><c>lead</c>, <c>person</c> or <c>company</c>, or null.</param>
/// <param name="RecordId">The record of that kind, or null.</param>
public sealed record SignalFilter(string? Kind, string? RecordKind, Guid? RecordId);

/// <summary>A page of signals, newest first.</summary>
public sealed record SignalPage(IReadOnlyList<Signal> Items, bool HasMore);

/// <summary>The persistence the signal use cases need.</summary>
public interface ISignalStore
{
    /// <summary>The signal of this kind and external id, or null.</summary>
    Task<Signal?> FindAsync(string kind, string externalId, CancellationToken cancellationToken);

    /// <summary>One signal, or null.</summary>
    Task<Signal?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>A page of signals, newest first, after a position.</summary>
    Task<SignalPage> ListAsync(SignalFilter filter, int limit, ActivityPosition? after, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new signal.</summary>
    void Add(Signal signal);
}

/// <summary>The data of <c>crm.signal.recorded</c>: ids and the kind only, never the signal's data (PRD S2).</summary>
/// <param name="SignalId">The signal.</param>
/// <param name="Kind">The kind code.</param>
/// <param name="LeadId">The lead, or null.</param>
/// <param name="PersonId">The person, or null.</param>
/// <param name="CompanyId">The company, or null.</param>
public sealed record SignalEventData(Guid SignalId, string Kind, Guid? LeadId, Guid? PersonId, Guid? CompanyId);

/// <summary>The result of recording a signal.</summary>
/// <param name="Signal">The stored signal.</param>
/// <param name="Created">False when the kind and external id were recorded before.</param>
public sealed record RecordedSignal(Signal Signal, bool Created);

/// <summary>Records and reads signals (PRD S1 to S4).</summary>
public sealed class SignalService(
    ISignalStore store,
    ILeadStore leads,
    LeadService leadService,
    OptionService options,
    IPersonLookup people,
    ICompanyLookup companies,
    ISettings settings,
    ITenantContext tenants,
    ICallerAccessor callers,
    IUnitOfWork unit,
    IOutbox outbox,
    IIdGenerator ids,
    TimeProvider time,
    RuleEngine rules)
{
    private const int MaxData = 4096;

    /// <summary>Records a signal (PRD S1). A repeat of the kind and external id returns the stored signal and writes nothing.</summary>
    public async Task<RecordedSignal> RecordAsync(NewSignal request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var problems = new List<ValidationItem>();
        var externalId = CrmText.Clean(request.ExternalId);
        if (externalId is null || externalId.Length > 100)
        {
            problems.Add(ValidationItem.Invalid("externalId"));
        }

        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }

        await options.EnsureInstalledAsync(OptionKinds.SignalKind, cancellationToken).ConfigureAwait(false);
        var kind = await options.RequireActiveAsync(OptionKinds.SignalKind, CrmText.Clean(request.Kind) ?? throw new EolentValidationException([ValidationItem.Required("kind")]), "kind", cancellationToken).ConfigureAwait(false)!;
        if (await store.FindAsync(kind!, externalId!, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return new RecordedSignal(existing, false);
        }

        var data = CheckData(request.Data);
        (Guid? LeadId, Guid? PersonId, Guid? CompanyId) subject;
        try
        {
            subject = await ResolveSubjectAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (EolentException ex) when (ex.Code == CrmErrors.LeadDuplicate)
        {
            // A request with the same kind and external id created the lead for this address a moment ago: it returns that signal, or attaches to that lead (S1, X2).
            if (await store.FindAsync(kind!, externalId!, cancellationToken).ConfigureAwait(false) is { } winner)
            {
                return new RecordedSignal(winner, false);
            }

            subject = await ResolveSubjectAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var (leadId, personId, companyId) = subject;
        var now = time.GetUtcNow();
        var signal = new Signal
        {
            Id = ids.NewId(),
            Kind = kind!,
            OccurredAt = request.OccurredAt ?? now,
            ExternalId = externalId!,
            LeadId = leadId,
            PersonId = personId,
            CompanyId = companyId,
            Data = data,
            RecordedAt = now,
            RecordedBy = callers.Current?.Id,
        };
        try
        {
            await CrmTransactions.RunAsync(unit, async token =>
            {
                store.Add(signal);
                outbox.Publish(CrmEvents.SignalRecorded, new SignalEventData(signal.Id, signal.Kind, signal.LeadId, signal.PersonId, signal.CompanyId), signal.Id.ToString());
                await unit.CommitAsync(token).ConfigureAwait(false);
                return signal;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // Two requests with the same kind and external id raced: the one that lost returns the one that won (S1, X2).
            return new RecordedSignal(await store.FindAsync(kind!, externalId!, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound(), false);
        }

        // The rules run after the signal is stored and never stop it (PRD RL2, RL7).
        await rules.RunAsync(new RuleTrigger(RuleTriggers.Signal, "signal:" + signal.Id.ToString("D", System.Globalization.CultureInfo.InvariantCulture), signal.LeadId, signal.PersonId is not null ? RecordKinds.Person : signal.CompanyId is not null ? RecordKinds.Company : null, signal.PersonId ?? signal.CompanyId, signal.Kind, signal.Id), cancellationToken).ConfigureAwait(false);
        return new RecordedSignal(signal, true);
    }

    /// <summary>One signal, or a not found error.</summary>
    public async Task<Signal> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>A page of signals, newest first.</summary>
    public Task<SignalPage> ListAsync(SignalFilter filter, int limit, ActivityPosition? after, CancellationToken cancellationToken) => store.ListAsync(filter, limit, after, cancellationToken);

    // Exactly one subject; a lead that was converted is reached through the person it became; an address is attached to the open lead or the person that has it, or creates a lead (S1).
    private async Task<(Guid? LeadId, Guid? PersonId, Guid? CompanyId)> ResolveSubjectAsync(NewSignal request, CancellationToken cancellationToken)
    {
        var email = CrmText.EmailKey(request.Email);
        var given = new[] { request.LeadId is not null, request.PersonId is not null, request.CompanyId is not null, email is not null }.Count(static x => x);
        if (given != 1)
        {
            throw new EolentValidationException([ValidationItem.Invalid("leadId"), ValidationItem.Invalid("personId"), ValidationItem.Invalid("companyId"), ValidationItem.Invalid("email")]);
        }

        if (request.LeadId is { } leadId)
        {
            var lead = await leads.GetAsync(leadId, cancellationToken).ConfigureAwait(false) ?? throw new EolentValidationException([ValidationItem.Invalid("leadId")]);
            return lead.Status == LeadStatuses.Converted && lead.ConvertedPersonId is { } converted ? (null, converted, null) : (lead.Id, null, null);
        }

        if (request.PersonId is { } personId)
        {
            return await people.GetAsync(personId, cancellationToken).ConfigureAwait(false) is { IsErased: false } ? (null, personId, null) : throw new EolentValidationException([new ValidationItem(CrmErrors.PartyInvalid, "personId")]);
        }

        if (request.CompanyId is { } companyId)
        {
            return await companies.GetAsync(companyId, cancellationToken).ConfigureAwait(false) is { IsErased: false } ? (null, null, companyId) : throw new EolentValidationException([new ValidationItem(CrmErrors.PartyInvalid, "companyId")]);
        }

        if (!CrmText.LooksLikeEmail(email!))
        {
            throw new EolentValidationException([ValidationItem.Invalid("email")]);
        }

        if (await leads.FindOpenByEmailAsync(email!, null, cancellationToken).ConfigureAwait(false) is { } open)
        {
            return (open.Id, null, null);
        }

        foreach (var person in await people.SearchAsync(email!, 5, false, cancellationToken).ConfigureAwait(false))
        {
            if (!person.IsErased && string.Equals(person.Email, email, StringComparison.OrdinalIgnoreCase))
            {
                return (null, person.Id, null);
            }
        }

        if (!await settings.GetAsync<bool>(CrmSignalSettings.CreateLeadForUnknown, new SettingContext(tenants.CurrentTenantId), cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Of(CrmErrors.SignalUnknownSubject, 422);
        }

        return (await leadService.CreateLeadAsync(new NewLead(null, email, Source: "product"), cancellationToken).ConfigureAwait(false), null, null);
    }

    private static string? CheckData(JsonElement? data)
    {
        if (data is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new EolentValidationException([ValidationItem.Invalid("data")]);
        }

        var text = element.GetRawText();
        return System.Text.Encoding.UTF8.GetByteCount(text) > MaxData ? throw new EolentValidationException([ValidationItem.Invalid("data")]) : text;
    }
}

/// <summary>What other modules use of the CRM (PRD K1): the operations of the Contracts over the module's own services.</summary>
public sealed class CrmFacade(LeadService leads, SignalService signals, ActivityService activities, ProfileService profiles, RoundRobin roundRobin, EmailService email, ContactDirectory contacts, ICallerAccessor callers, IPermissionChecker permissions) : ICrm
{
    /// <inheritdoc />
    public ICrmModuleClient ForModule(string moduleName)
    {
        if (moduleName is null || !System.Text.RegularExpressions.Regex.IsMatch(moduleName, "^[a-z][a-z0-9-]{1,39}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)) || EmailService.ReservedPrefixes.Contains(moduleName))
        {
            throw new ArgumentException("A module name is lower-case letters, digits and hyphens, starting with a letter, and not one the CRM reserves.", nameof(moduleName));
        }

        return new CrmModuleClient(moduleName, roundRobin, email, contacts, activities, callers, permissions);
    }

    /// <inheritdoc />
    public Task<Guid> CreateLeadAsync(NewLead lead, CancellationToken cancellationToken) => leads.CreateLeadAsync(lead, cancellationToken);

    /// <inheritdoc />
    public async Task<Guid> RecordSignalAsync(NewSignal signal, CancellationToken cancellationToken) => (await signals.RecordAsync(signal, cancellationToken).ConfigureAwait(false)).Signal.Id;

    /// <inheritdoc />
    public async Task<Guid> LogActivityAsync(CrmRecordRef record, string kind, string subject, string? body, CancellationToken cancellationToken)
    {
        CheckRecord(record);
        return (await activities.CreateAsync(new NewActivity(kind, subject, body, Links: [new LinkInput(record.Kind, record.Id)]), cancellationToken).ConfigureAwait(false)).Activity.Id;
    }

    /// <inheritdoc />
    public async Task<CrmProfileInfo> GetProfileAsync(string partyKind, Guid partyId, CancellationToken cancellationToken)
    {
        // Like the HTTP operation, a profile is read only by a caller who may (fail closed with no caller).
        var caller = callers.Current;
        if (caller is null || !await permissions.HasAsync(caller, "Crm.Profiles.Read", cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Forbidden();
        }

        var view = await profiles.GetAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false);
        return new CrmProfileInfo(view.PartyKind, view.PartyId, view.Profile?.OwnerId, view.Profile?.LifecycleStage, view.Tags, view.Score);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CrmTimelineEntry>> GetTimelineAsync(CrmRecordRef record, int limit, CancellationToken cancellationToken)
    {
        CheckRecord(record);
        if (limit is < 1 or > 100)
        {
            throw new Eolent.Kernel.Errors.EolentValidationException([Eolent.Kernel.Errors.ValidationItem.Invalid("limit")]);
        }

        // The rules of the HTTP timeline hold here too, and with no caller nothing is shown (fail closed).
        var access = await TimelineAccess.ForAsync(callers, permissions, cancellationToken).ConfigureAwait(false);
        if (!access.Activities)
        {
            throw EolentException.Forbidden();
        }

        var page = await activities.TimelineAsync(RecordKinds.Key(record.Kind, record.Id, null, null, null), limit, null, cancellationToken, access.Signals).ConfigureAwait(false);
        return [.. page.Items.Select(i => new CrmTimelineEntry(i.Type, i.Id, i.At, i.Kind, i.Kind == ActivityKinds.Email && !access.Mail ? null : i.Subject, i.Module, i.SourceKind, i.Link))];
    }

    private static void CheckRecord(CrmRecordRef record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Kind is not (RecordKinds.Lead or RecordKinds.Person or RecordKinds.Company or RecordKinds.Opportunity) || record.Id == Guid.Empty)
        {
            throw new Eolent.Kernel.Errors.EolentValidationException([Eolent.Kernel.Errors.ValidationItem.Invalid("record")]);
        }
    }
}

/// <summary>The client of one module (PRD K1): its round-robin pools are named <c>&lt;module&gt;:&lt;name&gt;</c> and its template fields <c>&lt;module&gt;.&lt;field&gt;</c>.</summary>
internal sealed class CrmModuleClient(string moduleName, RoundRobin roundRobin, EmailService email, ContactDirectory contacts, ActivityService activities, ICallerAccessor callers, IPermissionChecker permissions) : ICrmModuleClient
{
    /// <inheritdoc />
    public string ModuleName => moduleName;

    /// <inheritdoc />
    public async Task<Guid?> NextAssigneeAsync(string name, IReadOnlyCollection<Guid> candidates, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100 || name.Any(char.IsControl))
        {
            throw new Eolent.Kernel.Errors.EolentValidationException([Eolent.Kernel.Errors.ValidationItem.Invalid("name")]);
        }

        return await roundRobin.NextAsync(moduleName + ":" + name.Trim(), candidates, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<CrmRenderedTemplate> RenderTemplateAsync(Guid templateId, CrmRecordRef recipient, IReadOnlyDictionary<string, string> fields, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        ArgumentNullException.ThrowIfNull(fields);

        // A person or agent needs Crm.Email.Send. With no caller the work is the system's (a webhook, a job or an event handler, as in CallerEvents): a rule that someone with the right to
        // write rules set up, such as a trigger that answers a ticket which arrived by mail. Rendering only fills the text; sending is a separate step with its own checks.
        var caller = callers.Current;
        if (caller is not null && !await permissions.HasAsync(caller, "Crm.Email.Send", cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Forbidden();
        }

        // Only this module's own fields: it cannot fill the CRM's or another module's.
        if (fields.Keys.Any(k => !k.StartsWith(moduleName + ".", StringComparison.Ordinal)))
        {
            throw new Eolent.Kernel.Errors.EolentValidationException([Eolent.Kernel.Errors.ValidationItem.Invalid("fields")]);
        }

        var (subject, body, language) = await email.RenderAsync(templateId, recipient.Kind, recipient.Id, fields, cancellationToken).ConfigureAwait(false);
        return new CrmRenderedTemplate(subject, body, language);
    }

    /// <inheritdoc />
    public Task<CrmRecordRef> FindOrCreateContactByEmailAsync(string email, string? displayName, CancellationToken cancellationToken)
        => contacts.FindOrCreateByEmailAsync(email, displayName, cancellationToken);

    /// <inheritdoc />
    public Task<CrmRecordRef> ResolveContactAsync(CrmRecordRef contact, CancellationToken cancellationToken) => contacts.ResolveAsync(contact, cancellationToken);

    /// <inheritdoc />
    public async Task<Guid> AppendTimelineEntryAsync(CrmRecordRef contact, CrmTimelineAppend entry, CancellationToken cancellationToken)
        => await activities.AppendModuleEntryAsync(moduleName, await contacts.ResolveAsync(contact, cancellationToken).ConfigureAwait(false), entry, cancellationToken).ConfigureAwait(false);
}
