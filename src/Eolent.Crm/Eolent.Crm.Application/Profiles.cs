using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Contracts;
using Eolent.Crm.Domain;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Parties.Contracts;

namespace Eolent.Crm.Application;

/// <summary>The events of profiles and tags (PRD section 7): ids only.</summary>
public static class CrmProfileEvents
{
    /// <summary>A party's owner changed.</summary>
    public const string OwnerChanged = "crm.profile.owner-changed";

    /// <summary>A party's lifecycle stage changed; the data names the rule and the signal when they caused it.</summary>
    public const string StageChanged = "crm.profile.stage-changed";
}

/// <summary>The data of the profile events: ids only, never a name, an address or a stage the caller could not read.</summary>
/// <param name="ProfileId">The profile.</param>
/// <param name="PartyKind"><c>person</c> or <c>company</c>.</param>
/// <param name="PartyId">The party.</param>
/// <param name="RuleId">For a stage change, the rule that caused it.</param>
/// <param name="SignalId">For a stage change, the signal that fired the rule.</param>
public sealed record ProfileEventData(Guid ProfileId, string PartyKind, Guid PartyId, Guid? RuleId = null, Guid? SignalId = null);

/// <summary>A profile with its tags and score, as read (PRD P1, P4, P5). A party with no profile has the empty defaults.</summary>
/// <param name="Profile">The stored profile, or null when there is none.</param>
/// <param name="PartyKind"><c>person</c> or <c>company</c>.</param>
/// <param name="PartyId">The party.</param>
/// <param name="Tags">The labels, in alphabetical order.</param>
/// <param name="Score">The sum of the live score entries.</param>
/// <param name="Entries">The entries that make it up, newest first.</param>
public sealed record ProfileView(CrmProfile? Profile, string PartyKind, Guid PartyId, IReadOnlyList<string> Tags, int Score, IReadOnlyList<ScoreEntry> Entries);

/// <summary>A tag label of the tenant and how many records carry it.</summary>
/// <param name="Label">The alphabetically first spelling of the label (spellings differing in case or accents count as one).</param>
/// <param name="Count">How many records have it.</param>
public sealed record TagCount(string Label, int Count);

/// <summary>The persistence profiles and tags need.</summary>
public interface IProfileStore
{
    /// <summary>The tracked profile of a party, or null.</summary>
    Task<CrmProfile?> FindAsync(string partyKind, Guid partyId, CancellationToken cancellationToken);

    /// <summary>Starts tracking a profile.</summary>
    void Add(CrmProfile profile);

    /// <summary>Starts tracking a stage change.</summary>
    void Add(StageChange change);

    /// <summary>The stage changes of a profile, oldest first.</summary>
    Task<IReadOnlyList<StageChange>> GetChangesAsync(Guid profileId, CancellationToken cancellationToken);

    /// <summary>The tracked tags of a record.</summary>
    Task<IReadOnlyList<Tag>> GetTagsAsync(string recordKind, Guid recordId, CancellationToken cancellationToken);

    /// <summary>Starts tracking a tag.</summary>
    void Add(Tag tag);

    /// <summary>Removes a tag.</summary>
    void Remove(Tag tag);

    /// <summary>The labels of the tenant with their counts, most used first.</summary>
    Task<IReadOnlyList<TagCount>> ListTagsAsync(CancellationToken cancellationToken);
}

/// <summary>Profiles: owner and lifecycle stage with its history (PRD P1 to P3, P5).</summary>
public sealed class ProfileService(
    IProfileStore store,
    IRuleStore scores,
    OptionService options,
    IPrincipalDirectory directory,
    IPersonLookup people,
    ICompanyLookup companies,
    ICallerAccessor callers,
    IUnitOfWork unit,
    IOutbox outbox,
    IAuditTrail audit,
    IIdGenerator ids,
    TimeProvider time)
{
    private const string Module = "crm";
    private const string Entity = "CrmProfile";

    /// <summary>Reads a party's profile with its tags and score; a party that has none returns the empty defaults (PRD P1).</summary>
    public async Task<ProfileView> GetAsync(string partyKind, Guid partyId, CancellationToken cancellationToken)
    {
        await RequirePartyAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false);
        return await ViewAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The tracked profile, or null (for a version check).</summary>
    public Task<CrmProfile?> FindAsync(string partyKind, Guid partyId, CancellationToken cancellationToken) => store.FindAsync(CheckKind(partyKind), partyId, cancellationToken);

    /// <summary>The stage changes of a party, oldest first.</summary>
    public async Task<IReadOnlyList<StageChange>> GetChangesAsync(string partyKind, Guid partyId, CancellationToken cancellationToken)
    {
        await RequirePartyAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false);
        return await store.FindAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false) is { } profile ? await store.GetChangesAsync(profile.Id, cancellationToken).ConfigureAwait(false) : [];
    }

    /// <summary>Sets or clears the owner (PRD P2): an active user; audited; a change publishes <c>crm.profile.owner-changed</c>. An erased party is refused (<see cref="CrmErrors.ProfileErased"/>).</summary>
    public async Task<ProfileView> SetOwnerAsync(string partyKind, Guid partyId, Guid? ownerId, CancellationToken cancellationToken, Action<IVersioned>? precondition = null)
    {
        await RequirePartyAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false);
        if (ownerId is { } owner && (await directory.GetContactsAsync([owner], cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            throw new EolentValidationException([new ValidationItem(CrmErrors.OwnerInvalid, "ownerId")]);
        }

        // Two first changes of one party at once race on the unique index: the one that lost runs again, finds the profile and changes it.
        await CrmTransactions.RunAsync(unit, async token =>
        {
            var profile = await EnsureProfileAsync(partyKind, partyId, precondition, token).ConfigureAwait(false);
            if (profile.OwnerId != ownerId)
            {
                profile.OwnerId = ownerId;
                profile.UpdatedAt = time.GetUtcNow();
                audit.RecordAction(Module, Entity, profile.Id.ToString(), "set-owner");
                outbox.Publish(CrmProfileEvents.OwnerChanged, new ProfileEventData(profile.Id, partyKind, partyId), profile.Id.ToString());
            }

            await unit.CommitAsync(token).ConfigureAwait(false);
            return 0;
        }, cancellationToken).ConfigureAwait(false);
        return await ViewAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Moves the lifecycle stage (PRD P3): a code of the tenant's active list; every change is kept and publishes <c>crm.profile.stage-changed</c>. The same stage changes nothing. An erased party is refused.</summary>
    public Task<ProfileView> SetStageAsync(string partyKind, Guid partyId, string? stage, CancellationToken cancellationToken, Action<IVersioned>? precondition = null)
        => SetStageAsync(partyKind, partyId, stage, null, null, cancellationToken, precondition);

    /// <summary>Moves the lifecycle stage on behalf of a rule and the signal that fired it (PRD P3, RL5); the user is then null.</summary>
    public async Task<ProfileView> SetStageAsync(string partyKind, Guid partyId, string? stage, Guid? ruleId, Guid? signalId, CancellationToken cancellationToken, Action<IVersioned>? precondition = null)
    {
        await RequirePartyAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false);
        var wanted = CrmText.Clean(stage) ?? throw new EolentValidationException([ValidationItem.Required("stage")]);
        await CrmTransactions.RunAsync(unit, async token =>
        {
            // The first use of the tenant installs the default stages; inside the unit so two first changes at once repeat instead of failing on the unique index.
            var code = await options.RequireActiveAsync(OptionKinds.LifecycleStage, wanted, "stage", token).ConfigureAwait(false);
            var profile = await EnsureProfileAsync(partyKind, partyId, precondition, token).ConfigureAwait(false);
            if (!string.Equals(profile.LifecycleStage, code, StringComparison.Ordinal))
            {
                var now = time.GetUtcNow();
                store.Add(new StageChange { Id = ids.NewId(), ProfileId = profile.Id, FromStage = profile.LifecycleStage, ToStage = code!, ChangedAt = now, ChangedBy = ruleId is null ? callers.Current?.Id : null, RuleId = ruleId, SignalId = signalId });
                profile.LifecycleStage = code;
                profile.UpdatedAt = now;
                audit.RecordAction(Module, Entity, profile.Id.ToString(), "set-stage");
                outbox.Publish(CrmProfileEvents.StageChanged, new ProfileEventData(profile.Id, partyKind, partyId, ruleId, signalId), profile.Id.ToString());
            }

            await unit.CommitAsync(token).ConfigureAwait(false);
            return 0;
        }, cancellationToken).ConfigureAwait(false);
        return await ViewAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Refuses to write to an erased party (PRD D2): its profile stays cleared, its tags stay removed.</summary>
    internal async Task RequireNotErasedAsync(string partyKind, Guid partyId, CancellationToken cancellationToken)
    {
        var erased = await store.FindAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false) is { ErasedAt: not null }
            || (partyKind == RecordKinds.Person && await people.GetAsync(partyId, cancellationToken).ConfigureAwait(false) is { IsErased: true })
            || (partyKind == RecordKinds.Company && await companies.GetAsync(partyId, cancellationToken).ConfigureAwait(false) is { IsErased: true });
        if (erased)
        {
            throw EolentException.Of(CrmErrors.ProfileErased, 422);
        }
    }

    /// <summary>Whether a Parties person or company exists, active or not.</summary>
    internal async Task RequirePartyAsync(string partyKind, Guid partyId, CancellationToken cancellationToken)
    {
        var exists = CheckKind(partyKind) == RecordKinds.Person
            ? await people.GetAsync(partyId, cancellationToken).ConfigureAwait(false) is not null
            : await companies.GetAsync(partyId, cancellationToken).ConfigureAwait(false) is not null;
        if (!exists)
        {
            throw EolentException.NotFound();
        }
    }

    private static string CheckKind(string partyKind) => partyKind is RecordKinds.Person or RecordKinds.Company ? partyKind : throw EolentException.NotFound();

    private async Task<CrmProfile> EnsureProfileAsync(string partyKind, Guid partyId, Action<IVersioned>? precondition, CancellationToken cancellationToken)
    {
        await RequireNotErasedAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false);
        if (await store.FindAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            // Compared here, inside the write transaction, so two requests with the same tag cannot both pass.
            precondition?.Invoke(existing);
            return existing;
        }

        var now = time.GetUtcNow();
        var profile = new CrmProfile { Id = ids.NewId(), PartyKind = partyKind, PartyId = partyId, CreatedAt = now, UpdatedAt = now };
        store.Add(profile);
        audit.RecordAction(Module, Entity, profile.Id.ToString(), "create");
        return profile;
    }

    private async Task<ProfileView> ViewAsync(string partyKind, Guid partyId, CancellationToken cancellationToken)
    {
        var profile = await store.FindAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false);
        var tags = (await store.GetTagsAsync(partyKind, partyId, cancellationToken).ConfigureAwait(false)).Select(static t => t.Label).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var key = RecordKinds.Key(partyKind, partyId, null, null, null);
        var entries = await scores.GetEntriesAsync(key, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        return new ProfileView(profile, partyKind, partyId, tags, entries.Where(e => e.ExpiresAt is null || e.ExpiresAt > now).Sum(static e => e.Points), entries);
    }
}

/// <summary>Tags on leads, opportunities, people and companies (PRD P4).</summary>
public sealed class TagService(
    IProfileStore store,
    ILeadStore leads,
    IOpportunityStore opportunities,
    ProfileService profiles,
    IUnitOfWork unit,
    IAuditTrail audit,
    IIdGenerator ids)
{
    private const int MaxTags = 50;
    private const int MaxLabel = 50;

    /// <summary>The tags of a record.</summary>
    public async Task<IReadOnlyList<string>> GetAsync(string recordKind, Guid recordId, CancellationToken cancellationToken)
    {
        await RequireRecordAsync(recordKind, recordId, cancellationToken).ConfigureAwait(false);
        return [.. (await store.GetTagsAsync(recordKind, recordId, cancellationToken).ConfigureAwait(false)).Select(static t => t.Label).Order(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Adds a tag (PRD P4): up to 50 tags of up to 50 characters (code points), matched without regard to case and accents; a tag the record has already changes nothing. The count and the insert run in one serialisable unit, so two adds at once cannot pass the limit together. An erased party, lead or opportunity is refused.</summary>
    public async Task<IReadOnlyList<string>> AddAsync(string recordKind, Guid recordId, string? label, CancellationToken cancellationToken)
    {
        if (await RequireRecordAsync(recordKind, recordId, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Of(CrmErrors.ProfileErased, 422);
        }

        if (recordKind is RecordKinds.Person or RecordKinds.Company)
        {
            await profiles.RequireNotErasedAsync(recordKind, recordId, cancellationToken).ConfigureAwait(false);
        }

        var text = CrmText.Clean(label);
        if (text is null || text.EnumerateRunes().Count() > MaxLabel)
        {
            throw new EolentValidationException([ValidationItem.Invalid("label")]);
        }

        var key = KeyOf(text);
        await CrmTransactions.RunAsync(unit, async token =>
        {
            var existing = await store.GetTagsAsync(recordKind, recordId, token).ConfigureAwait(false);
            if (existing.All(t => t.LabelKey != key))
            {
                if (existing.Count >= MaxTags)
                {
                    throw EolentException.Of(CrmErrors.TagLimit, 422);
                }

                store.Add(new Tag { Id = ids.NewId(), RecordKind = recordKind, RecordId = recordId, Label = text, LabelKey = key });
                audit.RecordAction("crm", "Tag", recordId.ToString(), "add");
                await unit.CommitAsync(token).ConfigureAwait(false);
            }

            return 0;
        }, cancellationToken).ConfigureAwait(false);
        return await GetAsync(recordKind, recordId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes a tag; one the record does not have changes nothing.</summary>
    public async Task<IReadOnlyList<string>> RemoveAsync(string recordKind, Guid recordId, string? label, CancellationToken cancellationToken)
    {
        await RequireRecordAsync(recordKind, recordId, cancellationToken).ConfigureAwait(false);
        var key = KeyOf(CrmText.Clean(label) ?? throw new EolentValidationException([ValidationItem.Required("label")]));
        var tag = (await store.GetTagsAsync(recordKind, recordId, cancellationToken).ConfigureAwait(false)).FirstOrDefault(t => t.LabelKey == key);
        if (tag is not null)
        {
            store.Remove(tag);
            audit.RecordAction("crm", "Tag", recordId.ToString(), "remove");
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return await GetAsync(recordKind, recordId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The tenant's labels with how many records carry each, most used first, at most 500.</summary>
    public Task<IReadOnlyList<TagCount>> ListAsync(CancellationToken cancellationToken) => store.ListTagsAsync(cancellationToken);

    /// <summary>The comparison key of a label: lower case, without accents.</summary>
    public static string KeyOf(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        var decomposed = label.Trim().Normalize(NormalizationForm.FormD);
        var stripped = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                stripped.Append(c);
            }
        }

        return stripped.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }

    // Whether the record exists (404 when not); true when it is a lead or an opportunity that was erased, read from the row the lookup loads.
    private async Task<bool> RequireRecordAsync(string recordKind, Guid recordId, CancellationToken cancellationToken)
    {
        switch (recordKind)
        {
            case RecordKinds.Lead:
                return (await leads.GetAsync(recordId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound()).ErasedAt is not null;
            case RecordKinds.Opportunity:
                return (await opportunities.GetAsync(recordId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound()).ErasedAt is not null;
            case RecordKinds.Person or RecordKinds.Company:
                await profiles.RequirePartyAsync(recordKind, recordId, cancellationToken).ConfigureAwait(false);
                return false;
            default:
                throw EolentException.NotFound();
        }
    }
}
