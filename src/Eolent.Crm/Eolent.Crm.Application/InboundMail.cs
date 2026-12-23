using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Contracts;
using Eolent.Crm.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Parties.Contracts;

namespace Eolent.Crm.Application;

/// <summary>The names of the settings of the mail part of the module.</summary>
public static class CrmMailSettings
{
    /// <summary>How long a message that matched nobody waits for review (PRD E3), in days.</summary>
    public const string UnmatchedRetentionDays = "Crm.Mail.UnmatchedRetentionDays";

    /// <summary>The secret that verifies the calls of the mail provider to the inbound endpoint (ADR 0035).</summary>
    public const string InboundSecret = "Crm.Mail.InboundSecret";
}

/// <summary>The data of <c>crm.email.received</c>: ids and counts only, never an address, subject or body (PRD E5).</summary>
/// <param name="MessageId">The logged message.</param>
/// <param name="Matched">How many records it was matched to.</param>
public sealed record EmailReceivedEventData(Guid MessageId, int Matched);

/// <summary>
/// Logs the tenant's inbound mail (PRD E3, E6): the handler of the kernel's inbound seam (ADR 0035). A message is matched to leads and people by the exact, normalised addresses in it and logged to every match as an
/// <c>email</c> activity; one that matches nobody waits on the review list. A repeat of a message id changes nothing. Replies are grouped into the thread of the message they answer. Nothing of the message is
/// written to a log, event or audit entry: only ids and counts.
/// </summary>
public sealed class CrmInboundMailHandler(
    IEmailStore store,
    IActivityStore activities,
    IPersonLookup people,
    MailBodies bodies,
    IOutbox outbox,
    IAuditTrail audit,
    IIdGenerator ids,
    TimeProvider time) : IInboundMailHandler
{
    private const string Module = "crm";
    private const int MaxAddresses = 20;

    /// <inheritdoc />
    public Task HandleAsync(InboundMailMessage message, CancellationToken cancellationToken) => HandleAsync(message, null, cancellationToken);

    /// <summary>Logs a message that was read from the mailbox <paramref name="mailboxId"/> (PRD E4), or one that came by the inbound endpoint (null); the message is erased with the mailbox (PRD D3).</summary>
    public async Task HandleAsync(InboundMailMessage message, Guid? mailboxId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        // Everything is cut to the width of its column once, here, so the lookup, the thread and the stored row agree on one value.
        var messageId = Cut(message.MessageId);
        if (await store.MessageExistsAsync(messageId, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // At most MaxAddresses addresses are matched and kept: a message to a mailing list is logged on the first ones, not by a query per address.
        var addresses = new List<(string Role, InboundMailAddress Who)> { ("from", message.From) };
        addresses.AddRange(message.To.Select(static a => ("to", a)));
        addresses.AddRange((message.Cc ?? []).Select(static a => ("cc", a)));
        addresses = [.. addresses.Take(MaxAddresses)];
        var keys = addresses.Select(static a => a.Who.Address.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
        var leadMatches = (await store.FindLeadsByEmailKeysAsync(keys, cancellationToken).ConfigureAwait(false)).ToLookup(static l => l.Key, StringComparer.Ordinal);
        var personByKey = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            foreach (var person in await people.SearchAsync(key, 5, false, cancellationToken).ConfigureAwait(false))
            {
                if (!person.IsErased && string.Equals(person.Email, key, StringComparison.OrdinalIgnoreCase) && !personByKey.ContainsKey(key))
                {
                    personByKey[key] = person.Id;
                }
            }
        }

        var now = time.GetUtcNow();
        var references = new List<string>();
        if (message.InReplyTo is not null)
        {
            references.Add(Cut(message.InReplyTo));
        }

        references.AddRange((message.References ?? []).Select(static r => Cut(r)));
        var threadId = references.Count > 0 ? await store.FindThreadAsync(references, cancellationToken).ConfigureAwait(false) : null;
        if (threadId is null)
        {
            threadId = ids.NewId();
            store.Add(new EmailThread { Id = threadId.Value, ThreadKey = messageId });
        }

        var id = ids.NewId();
        var matchedRecords = new List<(string Kind, Guid Id)>();
        Guid? owner = null;
        foreach (var (role, who) in addresses)
        {
            var key = who.Address.Trim().ToLowerInvariant();
            Guid? personId = personByKey.TryGetValue(key, out var p) ? p : null;

            // Every lead with the address gets the message (one may be closed, another open); the first match names the owner.
            var leadsHere = leadMatches[key].ToList();
            foreach (var lead in leadsHere)
            {
                owner ??= lead.OwnerId;
                if (!matchedRecords.Contains((RecordKinds.Lead, lead.Id)))
                {
                    matchedRecords.Add((RecordKinds.Lead, lead.Id));
                }
            }

            if (personId is { } pid && !matchedRecords.Contains((RecordKinds.Person, pid)))
            {
                matchedRecords.Add((RecordKinds.Person, pid));
            }

            store.Add(new EmailParticipant { Id = ids.NewId(), MessageId = id, Role = role, Address = who.Address.Trim(), AddressKey = key, LeadId = leadsHere.Count > 0 ? leadsHere[0].Id : null, PersonId = personId });
        }

        Guid? activityId = matchedRecords.Count > 0 ? ids.NewId() : null;
        var subject = message.Subject.Length > 500 ? message.Subject[..500] : message.Subject;
        store.Add(new EmailMessage
        {
            Id = id,
            ThreadId = threadId.Value,
            MessageId = messageId,
            Direction = MailDirections.Inbound,
            SentAt = message.ReceivedAt,
            Subject = subject,
            BodyFileId = await bodies.StoreAsync(id, message.Text, cancellationToken).ConfigureAwait(false),
            ParticipantCount = addresses.Count,
            AttachmentsJson = message.Attachments.Count == 0 ? null : JsonSerializer.Serialize(message.Attachments.Select(static a => new AttachmentName(a.Name, a.Size))),
            ReviewState = activityId is null ? "pending" : null,
            ActivityId = activityId,
            MailboxId = mailboxId,
        });
        if (activityId is { } aid)
        {
            AddActivity(aid, id, subject, message.ReceivedAt, owner, matchedRecords, now);
        }

        audit.RecordAction(Module, "EmailMessage", id.ToString(), "receive");
        outbox.Publish(CrmEvents.EmailReceived, new EmailReceivedEventData(id, matchedRecords.Count), id.ToString());
    }

    /// <summary>Adds the <c>email</c> activity of a message and its links.</summary>
    internal void AddActivity(Guid activityId, Guid messageId, string subject, DateTimeOffset at, Guid? owner, IEnumerable<(string Kind, Guid Id)> records, DateTimeOffset now)
    {
        var title = ActivityTitle(subject);
        activities.Add(new Activity { Id = activityId, Kind = ActivityKinds.Email, Subject = title, SearchKey = title.ToLowerInvariant(), OwnerId = owner, At = at, OccurredAt = at, EmailMessageId = messageId, CreatedAt = now, UpdatedAt = now });
        foreach (var (kind, id) in records)
        {
            activities.Add(new ActivityLink { Id = ids.NewId(), ActivityId = activityId, RecordKind = kind, RecordId = id, RecordKey = RecordKinds.Key(kind, id, null, null, null) });
        }
    }

    private static string Cut(string id) => id.Trim() is { Length: > 255 } t ? t[..255] : id.Trim();

    /// <summary>The subject of the activity: at most the 255 characters of its column, and a word when the message has none.</summary>
    internal static string ActivityTitle(string? subject) => string.IsNullOrEmpty(subject) ? "(no subject)" : subject.Length > 255 ? subject[..255] : subject;

    private sealed record AttachmentName(string Name, long Size);
}

/// <summary>The review list of inbound mail that matched nobody, and its retention (PRD E3).</summary>
public sealed class MailReviewService(
    IEmailStore store,
    IActivityStore activities,
    ActivityService activityService,
    ISettings settings,
    ITenantContext tenants,
    MailBodies bodies,
    IUnitOfWork unit,
    IAuditTrail audit,
    IIdGenerator ids,
    TimeProvider time)
{
    private const string Module = "crm";
    private const int DefaultRetentionDays = 30;

    /// <summary>A page of the messages waiting for review, newest first.</summary>
    public Task<(IReadOnlyList<EmailMessage> Items, bool HasMore)> ListAsync(int limit, ActivityPosition? after, CancellationToken cancellationToken) => store.ListPendingAsync(limit, after, cancellationToken);

    /// <summary>Links a waiting message to records: it becomes an <c>email</c> activity on each of them.</summary>
    public async Task LinkAsync(Guid messageId, IReadOnlyList<LinkInput>? links, CancellationToken cancellationToken)
    {
        var message = await PendingAsync(messageId, cancellationToken).ConfigureAwait(false);
        var wanted = await activityService.CheckLinksAsync(links, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var activityId = ids.NewId();
        activities.Add(new Activity { Id = activityId, Kind = ActivityKinds.Email, Subject = CrmInboundMailHandler.ActivityTitle(message.Subject), SearchKey = CrmInboundMailHandler.ActivityTitle(message.Subject).ToLowerInvariant(), OwnerId = null, At = message.SentAt, OccurredAt = message.SentAt, EmailMessageId = message.Id, CreatedAt = now, UpdatedAt = now });
        activityService.AddLinks(activityId, wanted);
        message.ActivityId = activityId;
        message.ReviewState = "linked";
        audit.RecordAction(Module, "EmailMessage", message.Id.ToString(), "link");
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Marks a waiting message as ignored; it is erased with the others after the retention.</summary>
    public async Task IgnoreAsync(Guid messageId, CancellationToken cancellationToken)
    {
        var message = await PendingAsync(messageId, cancellationToken).ConfigureAwait(false);
        message.ReviewState = "ignored";
        audit.RecordAction(Module, "EmailMessage", message.Id.ToString(), "ignore");
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Erases the messages that waited longer than <c>Crm.Mail.UnmatchedRetentionDays</c> (default 30) with their addresses; returns how many.</summary>
    public async Task<int> PurgeAsync(int max, CancellationToken cancellationToken)
    {
        var days = await settings.GetAsync<int>(CrmMailSettings.UnmatchedRetentionDays, new SettingContext(tenants.CurrentTenantId), cancellationToken).ConfigureAwait(false);
        var cutoff = time.GetUtcNow().AddDays(-(days <= 0 ? DefaultRetentionDays : days));
        var expired = await store.GetExpiredPendingAsync(cutoff, max, cancellationToken).ConfigureAwait(false);
        foreach (var message in expired)
        {
            foreach (var participant in await store.GetTrackedParticipantsAsync(message.Id, cancellationToken).ConfigureAwait(false))
            {
                store.Remove(participant);
            }

            await bodies.DropAsync(message.Id, cancellationToken).ConfigureAwait(false);
            store.Remove(message);
        }

        // The thread is keyed by the raw Message-ID of its first message: when no message of it is left, the thread goes too, so the header does not outlive the erasure.
        foreach (var group in expired.GroupBy(static m => m.ThreadId))
        {
            if (await store.CountThreadMessagesAsync(group.Key, cancellationToken).ConfigureAwait(false) == group.Count() && await store.GetTrackedThreadAsync(group.Key, cancellationToken).ConfigureAwait(false) is { } thread)
            {
                store.Remove(thread);
            }
        }

        if (expired.Count > 0)
        {
            audit.RecordAction(Module, "EmailMessage", "unmatched", "purge");
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return expired.Count;
    }

    private async Task<EmailMessage> PendingAsync(Guid id, CancellationToken cancellationToken)
    {
        var message = await store.GetTrackedMessageAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        return message.ReviewState == "pending" ? message : throw EolentException.Of(CrmErrors.NotPending, 409);
    }
}

/// <summary>The job <c>Crm.Mail.Retention.Run</c> (per tenant, daily): erases the unreviewed messages past their retention (PRD E3).</summary>
public sealed class MailRetentionJob(MailReviewService service) : Eolent.Kernel.Jobs.IJob
{
    /// <summary>The job's manifest name.</summary>
    public const string Name = "Crm.Mail.Retention.Run";

    /// <inheritdoc />
    public async Task RunAsync(Eolent.Kernel.Jobs.JobContext context, CancellationToken cancellationToken) => await service.PurgeAsync(500, cancellationToken).ConfigureAwait(false);
}
