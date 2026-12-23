using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Contracts;
using Eolent.Crm.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Parties.Contracts;

namespace Eolent.Crm.Application;

/// <summary>The person a lead becomes: an existing Parties person by id, or the facts of a new one (the lead's own name, address, phone and language fill what is not given) (PRD L5).</summary>
/// <param name="Id">An existing person; the other properties are then ignored.</param>
/// <param name="FirstName">The first name; the lead's name without its last word when empty.</param>
/// <param name="LastName">The last name; the last word of the lead's name when empty.</param>
/// <param name="Title">The title.</param>
/// <param name="ConfirmDistinct">Confirms that a namesake is a different human (Parties P3).</param>
public sealed record ConvertPersonInput(Guid? Id = null, string? FirstName = null, string? LastName = null, string? Title = null, bool ConfirmDistinct = false);

/// <summary>The company a lead becomes: an existing one by id, or the facts of a new one (PRD L5). A conversion with no company input makes no company (a private individual).</summary>
/// <param name="Id">An existing company; the other properties are then ignored.</param>
/// <param name="Name">The name; the lead's company name when empty.</param>
/// <param name="Kind"><c>legalEntity</c> (the default) or <c>naturalPerson</c>.</param>
/// <param name="RegistrationNumber">The registration number.</param>
/// <param name="TaxNumber">The tax number.</param>
/// <param name="Country">The country (ISO 3166-1 alpha-2); the lead's country when empty. Parties needs one when a registration or tax number is given.</param>
public sealed record ConvertCompanyInput(Guid? Id = null, string? Name = null, string? Kind = null, string? RegistrationNumber = null, string? TaxNumber = null, string? Country = null);

/// <summary>The opportunity a conversion may make (PRD L5); the pipeline and stage default as in O2.</summary>
/// <param name="Name">The name; the lead's company name, else its name, when empty.</param>
/// <param name="PipelineId">The pipeline.</param>
/// <param name="StageId">The open stage.</param>
/// <param name="Value">The value.</param>
/// <param name="Currency">The currency.</param>
/// <param name="ExpectedClose">The expected close date.</param>
public sealed record ConvertOpportunityInput(string? Name = null, Guid? PipelineId = null, Guid? StageId = null, decimal? Value = null, string? Currency = null, DateOnly? ExpectedClose = null);

/// <summary>What a client sends to convert a lead (PRD L5).</summary>
/// <param name="Person">The person.</param>
/// <param name="Company">The company, or null for none.</param>
/// <param name="Opportunity">An opportunity to make, or null for none.</param>
/// <param name="RelationshipCode">The relationship name of the membership of the person in the company; <c>contact</c> when empty.</param>
/// <param name="Position">The position text of that membership.</param>
/// <param name="Membership">Whether to link the person to the company (the default); false for an existing person and company that are linked already, or that need no link.</param>
public sealed record ConvertLead(ConvertPersonInput? Person = null, ConvertCompanyInput? Company = null, ConvertOpportunityInput? Opportunity = null, string? RelationshipCode = null, string? Position = null, bool Membership = true);

/// <summary>The data of <c>crm.lead.converted</c>: ids only (PRD AU2).</summary>
/// <param name="LeadId">The lead.</param>
/// <param name="PersonId">The person.</param>
/// <param name="CompanyId">The company, or null.</param>
/// <param name="OpportunityId">The opportunity, or null.</param>
public sealed record LeadConvertedEventData(Guid LeadId, Guid PersonId, Guid? CompanyId, Guid? OpportunityId);

/// <summary>
/// Converts a lead (PRD L5, X3): creates or finds the person and company in Parties through <see cref="IPartyWriter"/>, optionally makes an opportunity, moves the lead's activities to the person and makes the lead
/// <c>converted</c>. Each create carries an id derived from the lead and the step, and the lead stores the ids as the steps finish, so a conversion that stopped half way is finished by repeating the call.
/// </summary>
public sealed class LeadConversionService(
    IPartyWriter writer,
    IPersonLookup people,
    ICompanyLookup companies,
    OpportunityService opportunities,
    OptionService options,
    IActivityStore activities,
    ILeadStore leads,
    ICallerAccessor callers,
    IUnitOfWork unit,
    IOutbox outbox,
    IAuditTrail audit,
    IIdGenerator ids,
    TimeProvider time)
{
    private const string Module = "crm";
    private const string Entity = "Lead";

    /// <summary>The id a step of a conversion uses in Parties and for the opportunity (a name-based UUID, version 8, of <c>crm-convert:&lt;leadId&gt;:&lt;step&gt;</c>, PRD X3).</summary>
    public static Guid DerivedId(Guid leadId, string step)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"crm-convert:{leadId:D}:{step}"));
        Span<byte> guid = stackalloc byte[16];
        bytes.AsSpan(0, 16).CopyTo(guid);
        guid[6] = (byte)((guid[6] & 0x0F) | 0x80);
        guid[8] = (byte)((guid[8] & 0x3F) | 0x80);
        return new Guid(guid, bigEndian: true);
    }

    /// <summary>Converts the lead and returns it (PRD L5). Parties' own refusals stop the conversion and name the existing record; the steps that finished before stay and a repeat completes the rest.</summary>
    public async Task<Lead> ConvertAsync(Lead lead, ConvertLead request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lead);
        ArgumentNullException.ThrowIfNull(request);
        if (LeadStatuses.IsFinal(lead.Status))
        {
            throw EolentException.Of(CrmErrors.LeadFinal, 409);
        }

        var personInput = request.Person ?? new ConvertPersonInput();
        await CheckExistingAsync(personInput.Id, request.Company?.Id, cancellationToken).ConfigureAwait(false);
        await CheckInputsAsync(lead, personInput, request, cancellationToken).ConfigureAwait(false);

        // Step 1: the person.
        var personId = lead.ConvertedPersonId ?? personInput.Id ?? DerivedId(lead.Id, "person");
        if (lead.ConvertedPersonId is null)
        {
            if (personInput.Id is null)
            {
                var (first, last) = SplitName(lead.Name);
                await writer.CreatePersonAsync(personId, new NewPerson(CrmText.Clean(personInput.FirstName) ?? first, CrmText.Clean(personInput.LastName) ?? last, CrmText.Clean(personInput.Title), lead.Email, lead.Phone, PartyLanguage(lead), null, personInput.ConfirmDistinct), cancellationToken).ConfigureAwait(false);
            }

            lead.ConvertedPersonId = personId;
            await StoreAsync(lead, cancellationToken).ConfigureAwait(false);
        }

        // Step 2: the company, when asked for.
        var companyInput = request.Company;
        Guid? companyId = lead.ConvertedCompanyId;
        if (companyInput is not null && companyId is null)
        {
            companyId = companyInput.Id ?? DerivedId(lead.Id, "company");
            if (companyInput.Id is null)
            {
                await writer.CreateCompanyAsync(companyId.Value, new NewCompany(CompanyName(lead, companyInput), CrmText.Clean(companyInput.Kind) ?? "legalEntity", CrmText.Clean(companyInput.RegistrationNumber), CrmText.Clean(companyInput.TaxNumber), CrmText.Clean(companyInput.Country) ?? lead.Country, null, null, PartyLanguage(lead), null), cancellationToken).ConfigureAwait(false);
            }

            lead.ConvertedCompanyId = companyId;
            await StoreAsync(lead, cancellationToken).ConfigureAwait(false);
        }

        // Step 3: the membership, unless both records were there already.
        if (companyId is { } company && lead.ConvertedMembershipId is null && request.Membership)
        {
            var membershipId = DerivedId(lead.Id, "membership");
            await writer.CreateMembershipAsync(membershipId, new NewMembership(company, personId, CrmText.Clean(request.RelationshipCode) ?? "contact", DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime), CrmText.Clean(request.Position)), cancellationToken).ConfigureAwait(false);
            lead.ConvertedMembershipId = membershipId;
            await StoreAsync(lead, cancellationToken).ConfigureAwait(false);
        }

        // Step 4: the opportunity, with an id derived from the lead so a repeat finds it.
        if (request.Opportunity is { } opportunityInput && lead.ConvertedOpportunityId is null)
        {
            var opportunityId = DerivedId(lead.Id, "opportunity");
            await opportunities.CreateWithIdAsync(opportunityId, NewOpportunityFor(lead, opportunityInput, companyId, personId, await OpportunitySourceAsync(lead, cancellationToken).ConfigureAwait(false)), cancellationToken).ConfigureAwait(false);
            lead.ConvertedOpportunityId = opportunityId;
            await StoreAsync(lead, cancellationToken).ConfigureAwait(false);
        }

        // Step 5, in one commit: the activities move to the person, the lead becomes converted (PRD L5).
        await MoveLinksAsync(lead.Id, personId, cancellationToken).ConfigureAwait(false);
        var from = lead.Status;
        var now = time.GetUtcNow();
        lead.Status = LeadStatuses.Converted;
        lead.DisqualifyReason = null;
        lead.OpenMarker = Lead.MarkerFor(lead.Id, lead.Status, lead.EmailKey);
        lead.ConvertedAt = now;
        lead.UpdatedAt = now;
        leads.Add(new LeadStatusChange { Id = ids.NewId(), LeadId = lead.Id, FromStatus = from, ToStatus = lead.Status, At = now, By = callers.Current?.Id });
        audit.RecordAction(Module, Entity, lead.Id.ToString(), "convert");
        outbox.Publish(CrmEvents.LeadConverted, new LeadConvertedEventData(lead.Id, personId, lead.ConvertedCompanyId, lead.ConvertedOpportunityId), lead.Id.ToString());
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return lead;
    }

    // Parties keeps a language of at most 10 characters; a longer tag of the lead is left out rather than refused.
    private static string? PartyLanguage(Lead lead) => lead.Language is { Length: <= 10 } language ? language : null;

    private static string? CompanyName(Lead lead, ConvertCompanyInput input) => CrmText.Clean(input.Name) ?? lead.Company;

    private static NewOpportunity NewOpportunityFor(Lead lead, ConvertOpportunityInput input, Guid? companyId, Guid? personId, string? source)
        => new(CrmText.Clean(input.Name) ?? lead.Company ?? lead.Name, companyId, personId, input.PipelineId, input.StageId, input.Value, input.Currency, input.ExpectedClose, Source: source);

    // The opportunity keeps the lead's source while that source is still active in the tenant's list; a source that was deactivated since the lead was created must not make the conversion impossible, so the opportunity gets the default.
    private async Task<string?> OpportunitySourceAsync(Lead lead, CancellationToken cancellationToken)
    {
        try
        {
            return await options.ResolveSourceAsync(lead.Source, cancellationToken).ConfigureAwait(false);
        }
        catch (EolentValidationException)
        {
            return null;
        }
    }

    // Everything that can be checked here is checked before the first call to Parties, so a 400 means nothing was created (what only Parties or the stored records can refuse is refused later and a repeat finishes the rest).
    private async Task CheckInputsAsync(Lead lead, ConvertPersonInput person, ConvertLead request, CancellationToken cancellationToken)
    {
        var problems = new List<ValidationItem>();
        if (lead.ConvertedPersonId is null && person.Id is null)
        {
            var (first, last) = SplitName(lead.Name);
            var firstName = CrmText.Clean(person.FirstName) ?? first;
            var lastName = CrmText.Clean(person.LastName) ?? last;
            if (firstName is null || firstName.Length > 100)
            {
                problems.Add(ValidationItem.Invalid("person.firstName"));
            }

            if (lastName is null || lastName.Length > 100)
            {
                problems.Add(ValidationItem.Invalid("person.lastName"));
            }

            if (CrmText.Clean(person.Title)?.Length > 50)
            {
                problems.Add(ValidationItem.Invalid("person.title"));
            }
        }

        if (request.Company is { Id: null } company && lead.ConvertedCompanyId is null)
        {
            var name = CompanyName(lead, company);
            if (name is null || name.Length > 255)
            {
                problems.Add(ValidationItem.Invalid("company.name"));
            }

            var kind = CrmText.Clean(company.Kind) ?? "legalEntity";
            if (kind is not ("legalEntity" or "naturalPerson"))
            {
                problems.Add(ValidationItem.Invalid("company.kind"));
            }

            if ((CrmText.Clean(company.RegistrationNumber) ?? CrmText.Clean(company.TaxNumber)) is not null && (CrmText.Clean(company.Country) ?? lead.Country) is null)
            {
                problems.Add(ValidationItem.Required("company.country"));
            }
        }

        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }

        if (request.Opportunity is { } opportunity && lead.ConvertedOpportunityId is null)
        {
            await opportunities.CheckNewAsync(NewOpportunityFor(lead, opportunity, null, null, await OpportunitySourceAsync(lead, cancellationToken).ConfigureAwait(false)), cancellationToken).ConfigureAwait(false);
        }
    }

    // An existing record named in the call must be an active one of Parties (the same check as an opportunity's parties, PRD O2).
    private async Task CheckExistingAsync(Guid? personId, Guid? companyId, CancellationToken cancellationToken)
    {
        var problems = new List<ValidationItem>();
        if (personId is { } p && await people.GetAsync(p, cancellationToken).ConfigureAwait(false) is not { Status: "active", IsErased: false })
        {
            problems.Add(new ValidationItem(CrmErrors.PartyInvalid, "person.id"));
        }

        if (companyId is { } c && await companies.GetAsync(c, cancellationToken).ConfigureAwait(false) is not { Status: "active", IsErased: false })
        {
            problems.Add(new ValidationItem(CrmErrors.PartyInvalid, "company.id"));
        }

        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }
    }

    private async Task StoreAsync(Lead lead, CancellationToken cancellationToken)
    {
        lead.UpdatedAt = time.GetUtcNow();
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // Collisions never fail the move (PRD L5): an activity that already has a link to the person keeps that one link and loses the lead's.
    private async Task MoveLinksAsync(Guid leadId, Guid personId, CancellationToken cancellationToken)
    {
        var fromKey = RecordKinds.Key(RecordKinds.Lead, leadId, null, null, null);
        var toKey = RecordKinds.Key(RecordKinds.Person, personId, null, null, null);
        var links = await activities.GetLinksToRecordAsync(fromKey, cancellationToken).ConfigureAwait(false);
        if (links.Count == 0)
        {
            return;
        }

        var already = await activities.GetLinkedActivityIdsAsync(toKey, cancellationToken).ConfigureAwait(false);
        foreach (var link in links)
        {
            if (already.Contains(link.ActivityId))
            {
                activities.Remove(link);
                continue;
            }

            link.RecordKind = RecordKinds.Person;
            link.RecordId = personId;
            link.RecordKey = toKey;
        }
    }

    private static (string? First, string? Last) SplitName(string? name)
    {
        var text = CrmText.Clean(name);
        if (text is null)
        {
            return (null, null);
        }

        var at = text.LastIndexOf(' ');
        return at < 0 ? (null, text) : (text[..at].Trim(), text[(at + 1)..]);
    }
}
