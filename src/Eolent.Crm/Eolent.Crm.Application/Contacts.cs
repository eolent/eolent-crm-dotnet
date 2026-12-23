using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Contracts;
using Eolent.Crm.Domain;
using Eolent.Kernel.Errors;
using Eolent.Parties.Contracts;

namespace Eolent.Crm.Application;

/// <summary>
/// The requester directory other modules use (PRD K1): the contact for an address, found or made, and the current record of a contact id. A contact is a Parties person or a lead; an id a module stored
/// keeps working after the lead was merged into another or converted into a person, because <see cref="ResolveAsync"/> follows it.
/// </summary>
public sealed class ContactDirectory(ILeadStore leads, LeadService leadService, IPersonLookup people, IConsentStore consent, SuppressionHasher hasher)
{
    // A merge chain is short (a lead merges into a survivor that is not itself merged); the limit only stops a corrupt cycle.
    private const int MaxHops = 10;

    /// <summary>
    /// The contact that has this address: a Parties person, else a lead of any status (an open one first), followed to the lead it was merged into or the person it became; none of that makes a new lead
    /// with <paramref name="displayName"/>. An address whose contact was erased and kept only as a keyed hash is refused (422 <see cref="CrmErrors.ContactErased"/>). An address with no trace starts again
    /// as a new contact: erasure keeps nothing readable (PRD D1), so the directory cannot know it was once somebody else's.
    /// </summary>
    public async Task<CrmRecordRef> FindOrCreateByEmailAsync(string? email, string? displayName, CancellationToken cancellationToken)
    {
        var key = CrmText.EmailKey(email);
        if (key is null || !CrmText.LooksLikeEmail(key))
        {
            throw new EolentValidationException([ValidationItem.Invalid("email")]);
        }

        if (await FindAsync(key, cancellationToken).ConfigureAwait(false) is { } found)
        {
            return found;
        }

        var hashed = await hasher.HashAsync(key, cancellationToken).ConfigureAwait(false);
        if (await consent.FindSuppressionAsync(hashed, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw EolentException.Of(CrmErrors.ContactErased, 422);
        }

        try
        {
            return new CrmRecordRef(RecordKinds.Lead, await leadService.CreateLeadAsync(new NewLead(CrmText.Clean(displayName), email!.Trim()), cancellationToken).ConfigureAwait(false));
        }
        catch (EolentException duplicate) when (duplicate.Code == CrmErrors.LeadDuplicate)
        {
            // Another request made the lead for this address between the search and the insert: it is the contact.
            var winner = await FindAsync(key, cancellationToken).ConfigureAwait(false);
            if (winner is null)
            {
                throw;
            }

            return winner;
        }
    }

    /// <summary>The record a stored contact id stands for now: itself, or the lead it was merged into, or the person it became. An erased contact is refused (422 <see cref="CrmErrors.ContactErased"/>).</summary>
    public async Task<CrmRecordRef> ResolveAsync(CrmRecordRef contact, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contact);
        if (contact.Id == Guid.Empty)
        {
            throw new EolentValidationException([ValidationItem.Invalid("contact")]);
        }

        switch (contact.Kind)
        {
            case RecordKinds.Lead:
                return await FollowAsync(await leads.GetAsync(contact.Id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound(), cancellationToken).ConfigureAwait(false);
            case RecordKinds.Person:
                return await people.GetAsync(contact.Id, cancellationToken).ConfigureAwait(false) switch
                {
                    null => throw EolentException.NotFound(),
                    { IsErased: true } => throw EolentException.Of(CrmErrors.ContactErased, 422),
                    _ => contact,
                };
            default:
                throw new EolentValidationException([ValidationItem.Invalid("contact")]);
        }
    }

    private async Task<CrmRecordRef?> FindAsync(string key, CancellationToken cancellationToken)
    {
        // The search is by name or address and not exact: ask for as many as it gives, so that the one with exactly this address is not cut off by others that merely contain it.
        foreach (var person in await people.SearchAsync(key, IPersonLookup.MaxItems, true, cancellationToken).ConfigureAwait(false))
        {
            if (!person.IsErased && string.Equals(person.Email, key, StringComparison.OrdinalIgnoreCase))
            {
                return new CrmRecordRef(RecordKinds.Person, person.Id);
            }
        }

        // An open lead is the one being worked; otherwise the one touched last.
        var lead = await leads.FindOpenByEmailAsync(key, null, cancellationToken).ConfigureAwait(false);
        if (lead is null)
        {
            var any = await leads.FindByEmailAsync(key, cancellationToken).ConfigureAwait(false);
            lead = any.Count == 0 ? null : any[0];
        }

        return lead is null ? null : await FollowAsync(lead, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CrmRecordRef> FollowAsync(Lead lead, CancellationToken cancellationToken)
    {
        for (var hop = 0; hop < MaxHops; hop++)
        {
            if (lead.ErasedAt is not null)
            {
                throw EolentException.Of(CrmErrors.ContactErased, 422);
            }

            if (lead is { Status: LeadStatuses.Merged, MergedIntoId: { } survivor })
            {
                lead = await leads.GetAsync(survivor, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
                continue;
            }

            if (lead is { Status: LeadStatuses.Converted, ConvertedPersonId: { } personId })
            {
                return await people.GetAsync(personId, cancellationToken).ConfigureAwait(false) switch
                {
                    null => throw EolentException.NotFound(),
                    { IsErased: true } => throw EolentException.Of(CrmErrors.ContactErased, 422),
                    _ => new CrmRecordRef(RecordKinds.Person, personId),
                };
            }

            return new CrmRecordRef(RecordKinds.Lead, lead.Id);
        }

        throw EolentException.NotFound();
    }
}
