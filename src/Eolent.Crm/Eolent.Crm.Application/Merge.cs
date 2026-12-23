using System;
using System.Linq;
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

namespace Eolent.Crm.Application;

/// <summary>The data of <c>crm.lead.merged</c>: ids only (PRD AU2).</summary>
/// <param name="SurvivorId">The lead that stays.</param>
/// <param name="MergedId">The lead that became <c>merged</c>.</param>
public sealed record LeadMergedEventData(Guid SurvivorId, Guid MergedId);

/// <summary>
/// Merges two leads that are not final (PRD I2): the surviving lead keeps its own facts and gains the other's activities, signals, score entries and tags, with the collision rule of L5 (what the survivor has already stays,
/// the other's duplicate is dropped). Consent is per address and needs no move (C1). The other lead becomes <c>merged</c> and points at the survivor. One commit; audited; it cannot be undone.
/// </summary>
public sealed class LeadMergeService(
    ILeadStore leads,
    IActivityStore activities,
    IErasureStore rows,
    ICallerAccessor callers,
    IUnitOfWork unit,
    IOutbox outbox,
    IAuditTrail audit,
    IIdGenerator ids,
    TimeProvider time)
{
    private const string Module = "crm";
    private const string Entity = "Lead";

    /// <summary>Merges <paramref name="otherId"/> into <paramref name="survivorId"/> and returns the survivor.</summary>
    public async Task<Lead> MergeAsync(Guid survivorId, Guid otherId, CancellationToken cancellationToken)
    {
        if (survivorId == otherId)
        {
            throw new EolentValidationException([ValidationItem.Invalid("otherLeadId")]);
        }

        // Two merges that cross (A into B and B into A) cannot both win: the second finds a final lead, or loses on the concurrency token and runs again.
        return await CrmTransactions.RunAsync(unit, async token =>
        {
            var survivor = await leads.GetAsync(survivorId, token).ConfigureAwait(false) ?? throw EolentException.NotFound();
            var other = await leads.GetAsync(otherId, token).ConfigureAwait(false) ?? throw new EolentValidationException([ValidationItem.Invalid("otherLeadId")]);
            if (LeadStatuses.IsFinal(survivor.Status) || LeadStatuses.IsFinal(other.Status))
            {
                throw EolentException.Of(CrmErrors.LeadFinal, 409);
            }

            if (survivor.ErasedAt is not null || other.ErasedAt is not null)
            {
                throw EolentException.Of(CrmErrors.LeadErased, 422);
            }

            var now = time.GetUtcNow();
            await MoveLinksAsync(other.Id, survivor.Id, token).ConfigureAwait(false);
            await MoveSignalsAsync(other.Id, survivor.Id, token).ConfigureAwait(false);
            await MoveScoreAsync(survivor, other, now, token).ConfigureAwait(false);
            await MoveTagsAsync(other.Id, survivor.Id, token).ConfigureAwait(false);

            var from = other.Status;
            other.Status = LeadStatuses.Merged;
            other.DisqualifyReason = null;
            other.OpenMarker = Lead.MarkerFor(other.Id, other.Status, other.EmailKey);
            other.MergedIntoId = survivor.Id;
            other.MergedAt = now;
            other.UpdatedAt = now;
            survivor.UpdatedAt = now;
            leads.Add(new LeadStatusChange { Id = ids.NewId(), LeadId = other.Id, FromStatus = from, ToStatus = other.Status, At = now, By = callers.Current?.Id });
            audit.RecordAction(Module, Entity, other.Id.ToString(), "merge");
            audit.RecordAction(Module, Entity, survivor.Id.ToString(), "merge-in");
            outbox.Publish(CrmEvents.LeadMerged, new LeadMergedEventData(survivor.Id, other.Id), survivor.Id.ToString());
            await unit.CommitAsync(token).ConfigureAwait(false);
            return survivor;
        }, cancellationToken).ConfigureAwait(false);
    }

    // An activity that already has a link to the survivor keeps that one link and loses the other lead's (PRD L5).
    private async Task MoveLinksAsync(Guid fromId, Guid toId, CancellationToken cancellationToken)
    {
        var fromKey = RecordKinds.Key(RecordKinds.Lead, fromId, null, null, null);
        var toKey = RecordKinds.Key(RecordKinds.Lead, toId, null, null, null);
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

            link.RecordId = toId;
            link.RecordKey = toKey;
        }
    }

    // A signal is one fact about one record and is never dropped: it is about the survivor now.
    private async Task MoveSignalsAsync(Guid fromId, Guid toId, CancellationToken cancellationToken)
    {
        foreach (var signal in await rows.GetSignalsAsync(RecordKinds.Lead, fromId, cancellationToken).ConfigureAwait(false))
        {
            signal.LeadId = toId;
        }
    }

    // A score entry for a rule and trigger the survivor already has is dropped (the survivor's stays); the others move, and the survivor's score is the sum of its live entries.
    private async Task MoveScoreAsync(Lead survivor, Lead other, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var fromKey = RecordKinds.Key(RecordKinds.Lead, other.Id, null, null, null);
        var toKey = RecordKinds.Key(RecordKinds.Lead, survivor.Id, null, null, null);
        var theirs = await rows.GetScoreEntriesAsync(fromKey, cancellationToken).ConfigureAwait(false);
        var mine = await rows.GetScoreEntriesAsync(toKey, cancellationToken).ConfigureAwait(false);
        var have = mine.Select(static e => (e.RuleId, e.TriggerKey)).ToHashSet();
        foreach (var entry in theirs)
        {
            if (!have.Add((entry.RuleId, entry.TriggerKey)))
            {
                rows.Remove(entry);
                continue;
            }

            entry.TargetKey = toKey;
            entry.LeadId = survivor.Id;
            mine = [.. mine, entry];
        }

        survivor.Score = mine.Where(e => e.ExpiresAt is null || e.ExpiresAt > now).Sum(static e => e.Points);
        other.Score = 0;
    }

    // A tag the survivor already has is dropped (PRD L5).
    private async Task MoveTagsAsync(Guid fromId, Guid toId, CancellationToken cancellationToken)
    {
        var have = (await rows.GetTagsAsync(RecordKinds.Lead, toId, cancellationToken).ConfigureAwait(false)).Select(static t => t.LabelKey).ToHashSet(StringComparer.Ordinal);
        foreach (var tag in await rows.GetTagsAsync(RecordKinds.Lead, fromId, cancellationToken).ConfigureAwait(false))
        {
            if (!have.Add(tag.LabelKey))
            {
                rows.Remove(tag);
                continue;
            }

            tag.RecordId = toId;
        }
    }
}
