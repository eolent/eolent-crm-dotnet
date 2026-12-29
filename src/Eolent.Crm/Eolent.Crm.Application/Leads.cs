using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Contracts;
using Eolent.Crm.Domain;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;

namespace Eolent.Crm.Application;

/// <summary>The position after which the next page of leads starts.</summary>
public sealed record LeadPosition(DateTimeOffset CreatedAt, Guid Id);

/// <summary>What a list of leads is narrowed by.</summary>
/// <param name="Status">One status, or null for every one that is not final.</param>
/// <param name="OwnerId">One owner, or null.</param>
/// <param name="Unassigned">True for leads with no owner.</param>
/// <param name="Source">One source code, or null.</param>
/// <param name="Text">A text searched in the name, e-mail and company name.</param>
public sealed record LeadFilter(string? Status, Guid? OwnerId, bool Unassigned, string? Source, string? Text);

/// <summary>A page of leads, newest first.</summary>
public sealed record LeadPage(IReadOnlyList<Lead> Items, bool HasMore);

/// <summary>The persistence the lead use cases need.</summary>
public interface ILeadStore
{
    /// <summary>One tracked lead, or null.</summary>
    Task<Lead?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The open lead with this normalised address, or null (PRD L4).</summary>
    Task<Lead?> FindOpenByEmailAsync(string emailKey, Guid? except, CancellationToken cancellationToken);

    /// <summary>The leads of any status with this normalised address (an erased lead has none), the one touched last first.</summary>
    Task<IReadOnlyList<Lead>> FindByEmailAsync(string emailKey, CancellationToken cancellationToken);

    /// <summary>The open leads with these normalised addresses, by address, in one query (PRD L4).</summary>
    Task<IReadOnlyDictionary<string, Guid>> FindOpenByEmailKeysAsync(IReadOnlyCollection<string> emailKeys, CancellationToken cancellationToken);

    /// <summary>A page of leads.</summary>
    Task<LeadPage> ListAsync(LeadFilter filter, int limit, LeadPosition? after, CancellationToken cancellationToken, bool descending = true);

    /// <summary>How many leads match.</summary>
    Task<int> CountAsync(LeadFilter filter, CancellationToken cancellationToken);

    /// <summary>The status changes of a lead, oldest first.</summary>
    Task<IReadOnlyList<LeadStatusChange>> GetHistoryAsync(Guid leadId, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new lead.</summary>
    void Add(Lead lead);

    /// <summary>Starts tracking a status change.</summary>
    void Add(LeadStatusChange change);
}

/// <summary>The data of the events of a lead: ids only, never an address, a name or a note (PRD AU2).</summary>
/// <param name="LeadId">The lead.</param>
public sealed record LeadEventData(Guid LeadId);

/// <summary>The data of <c>crm.lead.status-changed</c>.</summary>
/// <param name="LeadId">The lead.</param>
/// <param name="From">The status before.</param>
/// <param name="To">The status after.</param>
public sealed record LeadStatusEventData(Guid LeadId, string From, string To);

/// <summary>The names of the events of the module.</summary>
public static class CrmEvents
{
    /// <summary>A lead was created.</summary>
    public const string LeadCreated = "crm.lead.created";

    /// <summary>A lead was changed.</summary>
    public const string LeadUpdated = "crm.lead.updated";

    /// <summary>A lead got an owner from a rule or a module (ids only).</summary>
    public const string LeadAssigned = "crm.lead.assigned";

    /// <summary>A lead changed status.</summary>
    public const string LeadStatusChanged = "crm.lead.status-changed";

    /// <summary>A lead was converted to a person, and maybe a company and an opportunity (ids only).</summary>
    public const string LeadConverted = "crm.lead.converted";

    /// <summary>A lead was merged into another (ids only, PRD I2).</summary>
    public const string LeadMerged = "crm.lead.merged";

    /// <summary>A lead was erased on a data-protection request (PRD D1).</summary>
    public const string LeadErased = "crm.lead.erased";

    /// <summary>An opportunity was erased on a data-protection request (PRD D1).</summary>
    public const string OpportunityErased = "crm.opportunity.erased";

    /// <summary>What the module kept about an erased Parties person or company was erased (PRD D2).</summary>
    public const string PartyErased = "crm.party.erased";

    /// <summary>A signal was recorded (ids and the kind only, never its data).</summary>
    public const string SignalRecorded = "crm.signal.recorded";

    /// <summary>An opportunity was created.</summary>
    public const string OpportunityCreated = "crm.opportunity.created";

    /// <summary>An opportunity was changed.</summary>
    public const string OpportunityUpdated = "crm.opportunity.updated";

    /// <summary>An opportunity moved to another stage.</summary>
    public const string OpportunityStageChanged = "crm.opportunity.stage-changed";

    /// <summary>An e-mail was received and logged or put on the review list (ids and counts only).</summary>
    public const string EmailReceived = "crm.email.received";

    /// <summary>A mailbox failed repeatedly and was marked failed (the mailbox id only, never a credential).</summary>
    public const string MailboxFailed = "crm.mailbox.failed";

    /// <summary>An e-mail was sent from the CRM (ids only).</summary>
    public const string EmailSent = "crm.email.sent";

    /// <summary>An activity was created.</summary>
    public const string ActivityCreated = "crm.activity.created";

    /// <summary>An activity was changed, linked again, done or opened again.</summary>
    public const string ActivityUpdated = "crm.activity.updated";

    /// <summary>An activity was deleted.</summary>
    public const string ActivityDeleted = "crm.activity.deleted";
}

/// <summary>The lead use cases (PRD L1, L2, L4, L6, L7, X1, X4).</summary>
public sealed class LeadService(
    ILeadStore store,
    OptionService options,
    IPrincipalDirectory directory,
    ICallerAccessor callers,
    IUnitOfWork unit,
    IOutbox outbox,
    IAuditTrail audit,
    IIdGenerator ids,
    TimeProvider time,
    RuleEngine rules)
{
    /// <summary>The names a lead patch may carry.</summary>
    public static IReadOnlyList<string> PatchNames { get; } = ["name", "email", "phone", "companyName", "country", "language", "source", "note", "ownerId"];

    private const string Module = "crm";
    private const string Entity = "Lead";

    /// <summary>Creates a lead and returns its id (<see cref="ICrm.CreateLeadAsync"/>).</summary>
    public async Task<Guid> CreateLeadAsync(NewLead lead, CancellationToken cancellationToken)
        => (await CreateAsync(lead, cancellationToken).ConfigureAwait(false)).Id;

    /// <summary>Creates a lead and commits (a race on the one-open-lead-per-address index becomes the duplicate error, PRD X4).</summary>
    public async Task<Lead> CreateAsync(NewLead request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // A race with another request for the same address loses on the unique index and runs again: the check then finds the winner and names it.
        Lead created;
        try
        {
            created = await CrmTransactions.RunAsync(unit, async token =>
            {
                var lead = await BuildAsync(request, token).ConfigureAwait(false);
                store.Add(lead);
                store.Add(Change(lead, null, lead.Status, null));
                audit.RecordAction(Module, Entity, lead.Id.ToString(), "create");
                outbox.Publish(CrmEvents.LeadCreated, new LeadEventData(lead.Id), lead.Id.ToString());
                await unit.CommitAsync(token).ConfigureAwait(false);
                return lead;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // Still losing after the repeats: the same answer, naming the lead that won.
            throw await DuplicateAsync(CrmText.EmailKey(request.Email), null, cancellationToken).ConfigureAwait(false);
        }

        // The rules run after the lead is saved and never stop it (PRD RL2, RL7).
        await rules.RunAsync(new RuleTrigger(RuleTriggers.LeadCreated, "lead-created:" + created.Id.ToString("D", CultureInfo.InvariantCulture), created.Id), cancellationToken).ConfigureAwait(false);
        return created;
    }

    /// <summary>One lead, or a not found error.</summary>
    public async Task<Lead> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>The status changes of a lead.</summary>
    public Task<IReadOnlyList<LeadStatusChange>> HistoryAsync(Guid id, CancellationToken cancellationToken) => store.GetHistoryAsync(id, cancellationToken);

    /// <summary>Changes the facts of a lead by a merge patch and commits.</summary>
    public async Task UpdateAsync(Lead lead, MergePatch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lead);
        ArgumentNullException.ThrowIfNull(patch);
        RefuseFinal(lead);
        var name = CrmText.Clean(patch.Apply("name", lead.Name));
        var email = CrmText.Clean(patch.Apply("email", lead.Email));
        var phone = CrmText.Clean(patch.Apply("phone", lead.Phone));
        var company = CrmText.Clean(patch.Apply("companyName", lead.Company));
        var note = CrmText.Clean(patch.Apply("note", lead.Note));
        var country = CrmText.Clean(patch.Apply("country", lead.Country));
        var language = CrmText.Clean(patch.Apply("language", lead.Language));
        CheckNameOrEmail(name, email);
        CheckFacts(name, email, phone, company, note, country, language);
        var key = CrmText.EmailKey(email);
        if (key is not null && key != lead.EmailKey && LeadStatuses.IsOpen(lead.Status))
        {
            await RefuseDuplicateAsync(key, lead.Id, cancellationToken).ConfigureAwait(false);
        }

        lead.Name = name;
        lead.Email = email;
        lead.EmailKey = key;
        lead.Phone = phone;
        lead.Company = company;
        lead.Country = country?.ToUpperInvariant();
        lead.Language = language;
        lead.Note = note;
        lead.SearchKey = CrmText.SearchKey(name, key, company);
        if (patch.Has("source"))
        {
            lead.Source = await options.ResolveSourceAsync(CrmText.Clean(patch.Apply("source", null)), cancellationToken).ConfigureAwait(false);
        }

        if (patch.Has("ownerId"))
        {
            lead.OwnerId = await ReadOwnerAsync(patch.Apply("ownerId", null), cancellationToken).ConfigureAwait(false);
        }

        lead.OpenMarker = Lead.MarkerFor(lead.Id, lead.Status, lead.EmailKey);
        lead.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, Entity, lead.Id.ToString(), "update");
        outbox.Publish(CrmEvents.LeadUpdated, new LeadEventData(lead.Id), lead.Id.ToString());
        await CommitDuplicateAwareAsync(lead, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Moves a lead to another status (PRD L2) and commits; <c>disqualified</c> needs a reason from the tenant's list.</summary>
    public async Task SetStatusAsync(Lead lead, string? status, string? reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lead);
        RefuseFinal(lead);
        if (status is null || !LeadStatuses.CanMove(lead.Status, status))
        {
            throw EolentException.Of(CrmErrors.LeadStatusInvalid, 422, ("from", lead.Status), ("to", status ?? string.Empty));
        }

        string? code = null;
        if (status == LeadStatuses.Disqualified)
        {
            code = await options.RequireActiveAsync(OptionKinds.DisqualifyReason, CrmText.Clean(reason) ?? throw new EolentValidationException([ValidationItem.Required("reason")]), "reason", cancellationToken).ConfigureAwait(false);
        }

        if (LeadStatuses.IsOpen(status) && !LeadStatuses.IsOpen(lead.Status) && lead.EmailKey is not null)
        {
            // Back to an open status: the address must still be free (PRD L4).
            await RefuseDuplicateAsync(lead.EmailKey, lead.Id, cancellationToken).ConfigureAwait(false);
        }

        var from = lead.Status;
        lead.Status = status;
        lead.DisqualifyReason = code;
        lead.OpenMarker = Lead.MarkerFor(lead.Id, status, lead.EmailKey);
        lead.UpdatedAt = time.GetUtcNow();
        var change = Change(lead, from, status, code);
        store.Add(change);
        audit.RecordAction(Module, Entity, lead.Id.ToString(), "set-status");
        outbox.Publish(CrmEvents.LeadStatusChanged, new LeadStatusEventData(lead.Id, from, status), lead.Id.ToString());
        await CommitDuplicateAwareAsync(lead, cancellationToken).ConfigureAwait(false);
        await rules.RunAsync(new RuleTrigger(RuleTriggers.StatusChanged, "status:" + change.Id.ToString("D", CultureInfo.InvariantCulture), lead.Id, ToStatus: status), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A page of leads and whether more follow.</summary>
    public Task<LeadPage> ListAsync(LeadFilter filter, int limit, LeadPosition? after, CancellationToken cancellationToken, bool descending = true) => store.ListAsync(filter, limit, after, cancellationToken, descending);

    /// <summary>How many leads match.</summary>
    public Task<int> CountAsync(LeadFilter filter, CancellationToken cancellationToken) => store.CountAsync(filter, cancellationToken);

    /// <summary>Checks what <see cref="CreateAsync"/> checks of the lead's own fields and its source, and writes nothing, so a caller that must do something else first can refuse a bad lead before it does. A duplicate address is not a field problem and is still answered by the create.</summary>
    public async Task ValidateAsync(NewLead request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = CrmText.Clean(request.Name);
        var email = CrmText.Clean(request.Email);
        CheckNameOrEmail(name, email);
        CheckFacts(name, email, CrmText.Clean(request.Phone), CrmText.Clean(request.CompanyName), CrmText.Clean(request.Note), CrmText.Clean(request.Country), CrmText.Clean(request.Language));
        await options.ResolveSourceAsync(CrmText.Clean(request.Source), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The open leads of these addresses, by normalised address, in one query (PRD L4), for a caller that checks many before it writes.</summary>
    public Task<IReadOnlyDictionary<string, Guid>> FindOpenByEmailKeysAsync(IReadOnlyCollection<string> emailKeys, CancellationToken cancellationToken)
        => emailKeys.Count == 0 ? Task.FromResult<IReadOnlyDictionary<string, Guid>>(new Dictionary<string, Guid>()) : store.FindOpenByEmailKeysAsync(emailKeys, cancellationToken);

    private async Task<Lead> BuildAsync(NewLead request, CancellationToken cancellationToken)
    {
        var name = CrmText.Clean(request.Name);
        var email = CrmText.Clean(request.Email);
        CheckNameOrEmail(name, email);
        CheckFacts(name, email, CrmText.Clean(request.Phone), CrmText.Clean(request.CompanyName), CrmText.Clean(request.Note), CrmText.Clean(request.Country), CrmText.Clean(request.Language));
        var key = CrmText.EmailKey(email);
        if (key is not null)
        {
            await RefuseDuplicateAsync(key, null, cancellationToken).ConfigureAwait(false);
        }

        var source = await options.ResolveSourceAsync(CrmText.Clean(request.Source), cancellationToken).ConfigureAwait(false);
        var caller = callers.Current?.Id;
        var owner = request.OwnerId is { } given ? await ReadOwnerAsync(given.ToString(), cancellationToken).ConfigureAwait(false) : await DefaultOwnerAsync(caller, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var id = ids.NewId();
        return new Lead
        {
            Id = id,
            Name = name,
            Email = email,
            EmailKey = key,
            OpenMarker = Lead.MarkerFor(id, LeadStatuses.New, key),
            SearchKey = CrmText.SearchKey(name, key, CrmText.Clean(request.CompanyName)),
            Phone = CrmText.Clean(request.Phone),
            Company = CrmText.Clean(request.CompanyName),
            Country = CrmText.Clean(request.Country)?.ToUpperInvariant(),
            Language = CrmText.Clean(request.Language),
            Source = source,
            Note = CrmText.Clean(request.Note),
            OwnerId = owner,
            Status = LeadStatuses.New,
            CreatedBy = caller,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private LeadStatusChange Change(Lead lead, string? from, string to, string? reason) => new() { Id = ids.NewId(), LeadId = lead.Id, FromStatus = from, ToStatus = to, Reason = reason, At = time.GetUtcNow(), By = callers.Current?.Id };

    private static void RefuseFinal(Lead lead)
    {
        if (LeadStatuses.IsFinal(lead.Status))
        {
            throw EolentException.Of(CrmErrors.LeadFinal, 409);
        }
    }

    private static void CheckNameOrEmail(string? name, string? email)
    {
        if (name is null && email is null)
        {
            throw new EolentValidationException([ValidationItem.Required("name"), ValidationItem.Required("email")]);
        }
    }

    private static void CheckFacts(string? name, string? email, string? phone, string? company, string? note, string? country, string? language)
    {
        var problems = new List<ValidationItem>();
        void Max(string? value, int max, string path)
        {
            if (value is not null && value.Length > max)
            {
                problems.Add(ValidationItem.Invalid(path));
            }
        }

        Max(name, 200, "name");
        Max(email, 320, "email");
        Max(phone, 50, "phone");
        Max(company, 200, "companyName");
        Max(note, 2000, "note");
        Max(language, 35, "language");
        if (email is not null && !CrmText.LooksLikeEmail(email))
        {
            problems.Add(ValidationItem.Invalid("email"));
        }

        if (country is not null && !(country.Length == 2 && country.All(char.IsAsciiLetter)))
        {
            problems.Add(ValidationItem.Invalid("country"));
        }

        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }
    }

    private async Task RefuseDuplicateAsync(string key, Guid? except, CancellationToken cancellationToken)
    {
        if (await store.FindOpenByEmailAsync(key, except, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            throw EolentException.Of(CrmErrors.LeadDuplicate, 409, ("existingId", existing.Id));
        }
    }

    private async Task<EolentException> DuplicateAsync(string? key, Guid? except, CancellationToken cancellationToken)
    {
        var winner = key is null ? null : await store.FindOpenByEmailAsync(key, except, cancellationToken).ConfigureAwait(false);
        return EolentException.Of(CrmErrors.LeadDuplicate, 409, ("existingId", winner?.Id ?? Guid.Empty));
    }

    private async Task CommitDuplicateAwareAsync(Lead lead, CancellationToken cancellationToken)
    {
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // The unique index on the open marker backs the check that ran first (PRD X4): the same answer, naming the lead that won, never a 500.
            throw await DuplicateAsync(lead.EmailKey, lead.Id, cancellationToken).ConfigureAwait(false);
        }
    }

    // The owner: null clears it; otherwise an active user of the tenant (PRD L6).
    private async Task<Guid?> ReadOwnerAsync(string? text, CancellationToken cancellationToken)
    {
        if (CrmText.Clean(text) is null)
        {
            return null;
        }

        if (!Guid.TryParse(text, CultureInfo.InvariantCulture, out var id))
        {
            throw new EolentValidationException([ValidationItem.Invalid("ownerId")]);
        }

        var contacts = await directory.GetContactsAsync([id], cancellationToken).ConfigureAwait(false);
        if (contacts.Count == 0)
        {
            throw new EolentValidationException([new ValidationItem(CrmErrors.OwnerInvalid, "ownerId")]);
        }

        return id;
    }

    // With no owner given, the creator owns the lead when they are an active user; a service has none (the lead then appears in the unassigned view).
    private async Task<Guid?> DefaultOwnerAsync(Guid? caller, CancellationToken cancellationToken)
    {
        if (caller is not { } id)
        {
            return null;
        }

        var contacts = await directory.GetContactsAsync([id], cancellationToken).ConfigureAwait(false);
        return contacts.Count == 0 ? null : id;
    }
}
