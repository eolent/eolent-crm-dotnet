using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Events;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;

namespace Eolent.Crm.Application;

/// <summary>The data of the <c>crm.lead.erased</c>, <c>crm.opportunity.erased</c> and <c>crm.party.erased</c> events: the identifier only.</summary>
/// <param name="Id">The erased record, or the party whose data was erased.</param>
public sealed record ErasedEventData(Guid Id);

/// <summary>The tracked rows erasure changes (PRD D1 to D4); the service decides what to clear.</summary>
public interface IErasureStore
{
    /// <summary>The profile of a party, tracked, or null.</summary>
    Task<CrmProfile?> GetProfileAsync(string partyKind, Guid partyId, CancellationToken cancellationToken);

    /// <summary>The stage changes of a profile, tracked.</summary>
    Task<IReadOnlyList<StageChange>> GetStageChangesAsync(Guid profileId, CancellationToken cancellationToken);

    /// <summary>The tags of a record, tracked.</summary>
    Task<IReadOnlyList<Tag>> GetTagsAsync(string recordKind, Guid recordId, CancellationToken cancellationToken);

    /// <summary>The score entries of a target (<c>person:&lt;id&gt;</c>, <c>company:&lt;id&gt;</c>), tracked.</summary>
    Task<IReadOnlyList<ScoreEntry>> GetScoreEntriesAsync(string targetKey, CancellationToken cancellationToken);

    /// <summary>The signals about a record, tracked.</summary>
    Task<IReadOnlyList<Signal>> GetSignalsAsync(string recordKind, Guid recordId, CancellationToken cancellationToken);

    /// <summary>The consent records of an address, tracked.</summary>
    Task<IReadOnlyList<ConsentRecord>> GetConsentAsync(string addressKey, CancellationToken cancellationToken);

    /// <summary>The suppression of an address, tracked, or null.</summary>
    Task<Suppression?> GetSuppressionAsync(string addressKey, CancellationToken cancellationToken);

    /// <summary>The mail participants that are this lead or person, or carry this address, tracked.</summary>
    Task<IReadOnlyList<EmailParticipant>> GetParticipantsAsync(string recordKind, Guid recordId, string? addressKey, CancellationToken cancellationToken);

    /// <summary>The messages with these ids, tracked.</summary>
    Task<IReadOnlyList<EmailMessage>> GetMessagesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The number of participants a message has now (the removals made in this unit of work are not counted).</summary>
    Task<int> CountParticipantsAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>The activities linked to the record and to nothing else, tracked.</summary>
    Task<IReadOnlyList<Activity>> GetActivitiesOnlyLinkedToAsync(string recordKind, Guid recordId, CancellationToken cancellationToken);

    /// <summary>The links of one activity, tracked.</summary>
    Task<IReadOnlyList<ActivityLink>> GetLinksOfActivityAsync(Guid activityId, CancellationToken cancellationToken);

    /// <summary>The activities that log these messages, tracked.</summary>
    Task<IReadOnlyList<Activity>> GetActivitiesOfMessagesAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken);

    /// <summary>The contacts of an opportunity, tracked.</summary>
    Task<IReadOnlyList<OpportunityContact>> GetContactsAsync(Guid opportunityId, CancellationToken cancellationToken);

    /// <summary>The related documents of an opportunity, tracked.</summary>
    Task<IReadOnlyList<OpportunityDocument>> GetDocumentsAsync(Guid opportunityId, CancellationToken cancellationToken);

    /// <summary>Deletes a row.</summary>
    void Remove(object entity);
}

/// <summary>Erasure on a data-protection request (PRD D1 to D4). It is in place, idempotent and cannot be undone; ids stay so that references hold.</summary>
public sealed class ErasureService(
    ILeadStore leads,
    IOpportunityStore opportunities,
    IErasureStore store,
    IUnitOfWork unit,
    IAuditTrail audit,
    IOutbox outbox,
    MailBodies bodies,
    SuppressionHasher hasher,
    TimeProvider time)
{
    private const string Module = "crm";
    private const string Placeholder = "[erased]";

    /// <summary>Erases the personal data of a lead (PRD D1). A repeat changes nothing.</summary>
    public async Task EraseLeadAsync(Guid leadId, CancellationToken cancellationToken)
    {
        var lead = await leads.GetAsync(leadId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        if (lead.ErasedAt is not null)
        {
            return;
        }

        var key = lead.EmailKey;
        lead.Name = Placeholder;
        lead.Email = null;
        lead.EmailKey = null;
        lead.Phone = null;
        lead.Company = null;
        lead.Note = null;
        lead.SearchKey = null;
        lead.DisqualifyReason = null;
        lead.OpenMarker = Lead.MarkerFor(lead.Id, lead.Status, null);
        lead.ErasedAt = time.GetUtcNow();
        lead.UpdatedAt = lead.ErasedAt.Value;
        foreach (var change in await leads.GetHistoryAsync(lead.Id, cancellationToken).ConfigureAwait(false))
        {
            change.Reason = null;
        }

        await ClearSignalsAsync(RecordKinds.Lead, lead.Id, cancellationToken).ConfigureAwait(false);
        await RemoveTagsAsync(RecordKinds.Lead, lead.Id, cancellationToken).ConfigureAwait(false);
        await ClearBodiesAsync(RecordKinds.Lead, lead.Id, cancellationToken).ConfigureAwait(false);
        await ClearMailAsync(RecordKinds.Lead, lead.Id, key, cancellationToken).ConfigureAwait(false);
        if (key is not null)
        {
            foreach (var record in await store.GetConsentAsync(key, cancellationToken).ConfigureAwait(false))
            {
                store.Remove(record);
            }

            // An address that must not get mail stays blocked (PRD D1): the entry keeps a keyed hash and nothing readable.
            if (await store.GetSuppressionAsync(key, cancellationToken).ConfigureAwait(false) is { } suppression)
            {
                var hashed = await hasher.HashAsync(key, cancellationToken, warnWhenKeyMissing: true).ConfigureAwait(false);
                if (await store.GetSuppressionAsync(hashed, cancellationToken).ConfigureAwait(false) is null)
                {
                    suppression.AddressKey = hashed;
                    suppression.AddedBy = null;
                }
                else
                {
                    store.Remove(suppression);
                }
            }
        }

        audit.RecordAction(Module, "Lead", lead.Id.ToString(), "erase");
        outbox.Publish(CrmEvents.LeadErased, new ErasedEventData(lead.Id), lead.Id.ToString());
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Erases the personal data of an opportunity (PRD D1): the name, the contacts, the related-document titles and the bodies of the activities linked only to it; stage, value, dates and history stay.</summary>
    public async Task EraseOpportunityAsync(Guid opportunityId, CancellationToken cancellationToken)
    {
        var opportunity = await opportunities.GetAsync(opportunityId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        if (opportunity.ErasedAt is not null)
        {
            return;
        }

        opportunity.Name = Placeholder;
        opportunity.SearchKey = null;
        opportunity.ErasedAt = time.GetUtcNow();
        opportunity.UpdatedAt = opportunity.ErasedAt.Value;
        await RemoveTagsAsync(RecordKinds.Opportunity, opportunity.Id, cancellationToken).ConfigureAwait(false);
        foreach (var contact in await store.GetContactsAsync(opportunity.Id, cancellationToken).ConfigureAwait(false))
        {
            store.Remove(contact);
        }

        foreach (var document in await store.GetDocumentsAsync(opportunity.Id, cancellationToken).ConfigureAwait(false))
        {
            store.Remove(document);
        }

        var only = await store.GetActivitiesOnlyLinkedToAsync(RecordKinds.Opportunity, opportunity.Id, cancellationToken).ConfigureAwait(false);
        foreach (var activity in only)
        {
            activity.Body = null;
        }

        // Logged mail follows the rule of D1: a message loses its text only when nobody is left on it.
        var messageIds = only.Where(static a => a.EmailMessageId is not null).Select(static a => a.EmailMessageId!.Value).ToList();
        if (messageIds.Count > 0)
        {
            var emptied = new List<Guid>();
            foreach (var message in await store.GetMessagesAsync(messageIds, cancellationToken).ConfigureAwait(false))
            {
                if (await store.CountParticipantsAsync(message.Id, cancellationToken).ConfigureAwait(false) == 0)
                {
                    await ClearMessageAsync(message, cancellationToken).ConfigureAwait(false);
                    emptied.Add(message.Id);
                }
            }

            foreach (var activity in only.Where(a => a.EmailMessageId is { } m && emptied.Contains(m)))
            {
                activity.Subject = Placeholder;
            }
        }

        audit.RecordAction(Module, "Opportunity", opportunity.Id.ToString(), "erase");
        outbox.Publish(CrmEvents.OpportunityErased, new ErasedEventData(opportunity.Id), opportunity.Id.ToString());
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Erases what this module keeps about a Parties person or company that was erased (PRD D2): the signal data and the party's rows in logged mail. Run again for the same party it changes nothing more.</summary>
    public async Task ErasePartyAsync(string partyKind, Guid partyId, CancellationToken cancellationToken)
    {
        if (partyKind is not (RecordKinds.Person or RecordKinds.Company))
        {
            throw new ArgumentException("A party is a person or a company.", nameof(partyKind));
        }

        var changed = await ClearSignalsAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false);
        changed |= await ClearProfileAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false);
        if (partyKind == RecordKinds.Person)
        {
            // Logged mail names a lead or a person, never a company, so there is nothing of a company to remove from it.
            changed |= await ClearMailAsync(partyKind, partyId, null, cancellationToken).ConfigureAwait(false);
        }

        changed |= await RemoveModuleEntriesAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false);
        if (changed)
        {
            audit.RecordAction(Module, "Signal", partyId.ToString(), "erase-party");
            outbox.Publish(CrmEvents.PartyErased, new ErasedEventData(partyId), partyId.ToString());
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RemoveTagsAsync(string recordKind, Guid recordId, CancellationToken cancellationToken)
    {
        foreach (var tag in await store.GetTagsAsync(recordKind, recordId, cancellationToken).ConfigureAwait(false))
        {
            store.Remove(tag);
        }
    }

    // The profile of an erased party (PRD D2, D4): owner and stage cleared, its stage changes, tags and score entries removed. The row stays, marked, so a later first use does not read as new.
    private async Task<bool> ClearProfileAsync(string partyKind, Guid partyId, CancellationToken cancellationToken)
    {
        var changed = false;
        foreach (var tag in await store.GetTagsAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false))
        {
            store.Remove(tag);
            changed = true;
        }

        foreach (var entry in await store.GetScoreEntriesAsync(RecordKinds.Key(partyKind, partyId, null, null, null), cancellationToken).ConfigureAwait(false))
        {
            store.Remove(entry);
            changed = true;
        }

        if (await store.GetProfileAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false) is { } profile && profile.ErasedAt is null)
        {
            foreach (var change in await store.GetStageChangesAsync(profile.Id, cancellationToken).ConfigureAwait(false))
            {
                store.Remove(change);
            }

            profile.OwnerId = null;
            profile.LifecycleStage = null;
            profile.ErasedAt = time.GetUtcNow();
            profile.UpdatedAt = profile.ErasedAt.Value;
            changed = true;
        }

        return changed;
    }

    private async Task<bool> ClearSignalsAsync(string kind, Guid id, CancellationToken cancellationToken)
    {
        var changed = false;
        foreach (var signal in await store.GetSignalsAsync(kind, id, cancellationToken).ConfigureAwait(false))
        {
            if (signal.Data is not null)
            {
                signal.Data = null;
                changed = true;
            }
        }

        return changed;
    }

    private async Task ClearBodiesAsync(string kind, Guid id, CancellationToken cancellationToken)
    {
        foreach (var activity in await store.GetActivitiesOnlyLinkedToAsync(kind, id, cancellationToken).ConfigureAwait(false))
        {
            if (activity.Kind == ActivityKinds.Module)
            {
                await RemoveModuleEntryAsync(activity, cancellationToken).ConfigureAwait(false);
                continue;
            }

            activity.Body = null;
        }
    }

    // Another module's line about a contact is gone with the contact: its title is the module's own text and may name the person.
    private async Task RemoveModuleEntryAsync(Activity activity, CancellationToken cancellationToken)
    {
        foreach (var link in await store.GetLinksOfActivityAsync(activity.Id, cancellationToken).ConfigureAwait(false))
        {
            store.Remove(link);
        }

        store.Remove(activity);
    }

    private async Task<bool> RemoveModuleEntriesAsync(string kind, Guid id, CancellationToken cancellationToken)
    {
        var removed = false;
        foreach (var activity in (await store.GetActivitiesOnlyLinkedToAsync(kind, id, cancellationToken).ConfigureAwait(false)).Where(static a => a.Kind == ActivityKinds.Module))
        {
            await RemoveModuleEntryAsync(activity, cancellationToken).ConfigureAwait(false);
            removed = true;
        }

        return removed;
    }

    // Removes the participant rows of the record (and of the address), then clears subject, stored body and attachment names of every message that has no participant left (D4).
    private async Task<bool> ClearMailAsync(string kind, Guid id, string? addressKey, CancellationToken cancellationToken)
    {
        var participants = await store.GetParticipantsAsync(kind, id, addressKey, cancellationToken).ConfigureAwait(false);
        if (participants.Count == 0)
        {
            return false;
        }

        var messageIds = participants.Select(static p => p.MessageId).Distinct().ToList();
        var removed = participants.GroupBy(static p => p.MessageId).ToDictionary(static g => g.Key, static g => g.Count());
        foreach (var participant in participants)
        {
            store.Remove(participant);
        }

        var emptied = new List<Guid>();
        foreach (var message in await store.GetMessagesAsync(messageIds, cancellationToken).ConfigureAwait(false))
        {
            var remaining = await store.CountParticipantsAsync(message.Id, cancellationToken).ConfigureAwait(false) - removed[message.Id];
            message.ParticipantCount = Math.Max(0, remaining);
            if (remaining <= 0)
            {
                await ClearMessageAsync(message, cancellationToken).ConfigureAwait(false);
                emptied.Add(message.Id);
            }
        }

        if (emptied.Count > 0)
        {
            foreach (var activity in await store.GetActivitiesOfMessagesAsync(emptied, cancellationToken).ConfigureAwait(false))
            {
                activity.Subject = Placeholder;
                activity.Body = null;
            }
        }

        return true;
    }

    private async Task ClearMessageAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        message.Subject = null;
        message.Body = null;
        message.BodyFileId = null;
        message.AttachmentsJson = null;
        await bodies.DropAsync(message.Id, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Reacts to the erasure of a Parties person or company (PRD D2): <c>parties.person.erased</c> and <c>parties.company.erased</c> erase what this module keeps about the party. Delivery is at least once and a repeat changes nothing.</summary>
public sealed class PartyErasedSubscriber(ErasureService erasure) : IEventSubscriber
{
    /// <inheritdoc />
    public IReadOnlyCollection<string> EventTypes { get; } = ["parties.person.erased", "parties.company.erased"];

    /// <inheritdoc />
    public async Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var data = envelope.Data.Deserialize<ErasedEventData>(JsonSerializerOptions.Web) ?? throw new InvalidOperationException("The erased event has no data.");
        await erasure.ErasePartyAsync(envelope.Type == "parties.person.erased" ? RecordKinds.Person : RecordKinds.Company, data.Id, cancellationToken).ConfigureAwait(false);
    }
}
