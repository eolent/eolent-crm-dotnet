using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Domain;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Parties.Contracts;

namespace Eolent.Crm.Application;

/// <summary>Settings of the nurture steps (PRD RL6, C4).</summary>
public static class CrmNurtureSettings
{
    /// <summary>The public address of the application, such as <c>https://crm.example.com</c>: the unsubscribe link of a message that is not one-to-one starts with it. Without it no such message is sent.</summary>
    public const string UnsubscribeBaseUrl = "Crm.Unsubscribe.BaseUrl";
}

/// <summary>Makes the link a message that is not one-to-one carries (PRD C4).</summary>
public interface IUnsubscribeLinks
{
    /// <summary>A signed token for an address of a tenant.</summary>
    string CreateToken(Guid tenantId, string addressKey);
}

/// <summary>Sends the nurture steps that are due (PRD RL6): one template to one recipient, only under the conditions of C3, with the unsubscribe link of C4. A step that may not be sent is marked skipped and a note on the recipient says why.</summary>
public sealed class NurtureService(
    IRuleStore rules,
    IEmailStore email,
    IActivityStore activities,
    ILeadStore leads,
    IPersonLookup people,
    IPrincipalDirectory directory,
    ConsentService consent,
    IUnsubscribeLinks links,
    ISettings settings,
    IDefaultCultureProvider cultures,
    ITenantContext tenants,
    IMailSender mail,
    MailBodies bodies,
    IUnitOfWork unit,
    IOutbox outbox,
    IAuditTrail audit,
    IIdGenerator ids,
    TimeProvider time,
    Microsoft.Extensions.Logging.ILogger<NurtureService> log)
{
    private const string Module = "crm";

    private static readonly Action<Microsoft.Extensions.Logging.ILogger, Guid, Exception?> StepFailed = Microsoft.Extensions.Logging.LoggerMessage.Define<Guid>(Microsoft.Extensions.Logging.LogLevel.Warning, new Microsoft.Extensions.Logging.EventId(1, "NurtureStepFailed"), "The nurture step {Step} failed and stays pending.");

    /// <summary>Handles the steps that are due, at most <paramref name="max"/>; returns how many were sent.</summary>
    public async Task<int> RunDueAsync(int max, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var sent = 0;
        foreach (var due in await rules.GetDueNurtureAsync(now, max, cancellationToken).ConfigureAwait(false))
        {
            var id = due.Id;
            try
            {
                // Each step runs alone, serialisable and from a clean change tracker: two overlapping runs cannot both send it (the second finds it done), and one step that fails leaves the others alone.
                if (await CrmTransactions.RunAsync(unit, async token => await rules.FindNurtureStepAsync(id, token).ConfigureAwait(false) is { State: NurtureStates.Pending } step && await HandleAsync(step, now, token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false))
                {
                    sent++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                StepFailed(log, id, ex);
            }
        }

        return sent;
    }

    private async Task<bool> HandleAsync(NurtureStep step, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var rule = await rules.FindAsync(step.RuleId, cancellationToken).ConfigureAwait(false);
        Lead? lead = null;
        PersonInfo? person = null;
        string? address = null;
        string? language = null;
        Guid? owner = null;
        if (step.LeadId is { } leadId)
        {
            lead = await leads.GetAsync(leadId, cancellationToken).ConfigureAwait(false);
            if (lead is { ErasedAt: null })
            {
                (address, language, owner) = (lead.Email, lead.Language, lead.OwnerId);
            }
        }
        else if (step.PersonId is { } personId)
        {
            person = await people.GetAsync(personId, cancellationToken).ConfigureAwait(false);
            if (person is { Status: "active", IsErased: false })
            {
                (address, language) = (person.Email, person.Language);
            }
        }

        var closed = (lead is null || lead.ErasedAt is not null || lead.Status is LeadStatuses.Disqualified or LeadStatuses.Converted or LeadStatuses.Merged) && (person is null || person.Status != "active" || person.IsErased);
        if (rule is null || closed)
        {
            return await SkipAsync(step, "recipientClosed", owner, now, cancellationToken).ConfigureAwait(false);
        }

        using var action = JsonDocument.Parse(rule.Action);
        var purpose = RuleSpecs.Str(action.RootElement, "purpose")!;
        var template = Guid.TryParse(RuleSpecs.Str(action.RootElement, "templateId"), out var templateId) ? await email.GetTemplateAsync(templateId, cancellationToken).ConfigureAwait(false) : null;
        if (template is not { Active: true })
        {
            return await SkipAsync(step, "noTemplate", owner, now, cancellationToken).ConfigureAwait(false);
        }

        if (CrmText.Clean(address) is not { } to || !MailLimits.IsAddress(to))
        {
            return await SkipAsync(step, "noAddress", owner, now, cancellationToken).ConfigureAwait(false);
        }

        var verdict = await consent.CanSendBulkAsync(to, purpose, cancellationToken).ConfigureAwait(false);
        if (!verdict.Allowed)
        {
            return await SkipAsync(step, verdict.Reason!, owner, now, cancellationToken).ConfigureAwait(false);
        }

        var baseUrl = CrmText.Clean(await settings.GetAsync<string>(CrmNurtureSettings.UnsubscribeBaseUrl, new SettingContext(tenants.CurrentTenantId), cancellationToken).ConfigureAwait(false));
        if (baseUrl is null || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var root) || root.Scheme is not ("https" or "http"))
        {
            return await SkipAsync(step, "noUnsubscribeLink", owner, now, cancellationToken).ConfigureAwait(false);
        }

        var siblings = await email.GetTemplatesByNameAsync(template.Name, cancellationToken).ConfigureAwait(false);
        var chosen = EmailService.Pick(siblings, template, language, await cultures.GetTenantDefaultAsync(tenants.CurrentTenantId, cancellationToken).ConfigureAwait(false));
        var ownerName = owner is { } ownerId && await directory.GetContactsAsync([ownerId], cancellationToken).ConfigureAwait(false) is { Count: > 0 } found ? found[0].DisplayName : null;
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["lead.name"] = lead?.Name, ["person.firstName"] = person?.FirstName, ["company.name"] = null, ["opportunity.name"] = null, ["owner.name"] = ownerName };
        string subject;
        string text;
        try
        {
            subject = EmailService.Merge(chosen.Subject, values, "template");
            text = EmailService.Merge(chosen.Body, values, "template");
        }
        catch (Eolent.Kernel.Errors.EolentValidationException)
        {
            return await SkipAsync(step, "noTemplate", owner, now, cancellationToken).ConfigureAwait(false);
        }

        var key = to.ToLowerInvariant();
        var link = new Uri(root, "/hooks/crm/unsubscribe/" + Uri.EscapeDataString(links.CreateToken(tenants.RequireTenantId(), key))).ToString();
        text += "\n\nUnsubscribe: " + link;
        var messageId = ids.NewId();
        var threadId = ids.NewId();
        var activityId = ids.NewId();
        var logicalId = string.Create(CultureInfo.InvariantCulture, $"crm-out-{messageId:N}");
        var html = "<p>" + WebUtility.HtmlEncode(text).Replace("\n\n", "</p><p>", StringComparison.Ordinal).Replace("\n", "<br>", StringComparison.Ordinal) + "</p>";
        if (await mail.QueueAsync(new MailMessage(string.Create(CultureInfo.InvariantCulture, $"crm:nurture:{step.Id:N}"), [to], subject, text, html), cancellationToken).ConfigureAwait(false) == MailQueueResult.NotAvailable)
        {
            // Mail is not set up: the step stays pending and is tried again at the next run.
            return false;
        }

        email.Add(new EmailThread { Id = threadId, ThreadKey = logicalId });
        email.Add(new EmailMessage { Id = messageId, ThreadId = threadId, MessageId = logicalId, Direction = MailDirections.Outbound, SentAt = now, Subject = subject, BodyFileId = await bodies.StoreAsync(messageId, text, cancellationToken).ConfigureAwait(false), ParticipantCount = 1, ActivityId = activityId });
        email.Add(new EmailParticipant { Id = ids.NewId(), MessageId = messageId, Role = "to", Address = to, AddressKey = key, LeadId = step.LeadId, PersonId = step.PersonId });
        activities.Add(new Activity { Id = activityId, Kind = ActivityKinds.Email, Subject = subject, SearchKey = subject.ToLowerInvariant(), OwnerId = owner, At = now, OccurredAt = now, EmailMessageId = messageId, CreatedAt = now, UpdatedAt = now });
        Link(activityId, step);
        step.State = NurtureStates.Sent;
        step.ActivityId = activityId;
        step.ProcessedAt = now;
        audit.RecordAction(Module, "EmailMessage", messageId.ToString(), "send-nurture");
        outbox.Publish(CrmEvents.EmailSent, new EmailSentEventData(messageId, 1), messageId.ToString());
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    // Nothing is sent: the step is closed and a note on the recipient records why (PRD C3).
    private async Task<bool> SkipAsync(NurtureStep step, string reason, Guid? owner, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var activityId = ids.NewId();
        var subject = "Nurture step not sent: " + reason;
        activities.Add(new Activity { Id = activityId, Kind = ActivityKinds.Note, Subject = subject, SearchKey = subject.ToLowerInvariant(), OwnerId = owner, At = now, OccurredAt = now, CreatedAt = now, UpdatedAt = now });
        Link(activityId, step);
        step.State = NurtureStates.Skipped;
        step.Reason = reason;
        step.ActivityId = activityId;
        step.ProcessedAt = now;
        audit.RecordAction(Module, "Rule", step.RuleId.ToString(), "nurture-skipped");
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return false;
    }

    private void Link(Guid activityId, NurtureStep step)
    {
        var (kind, id) = step.LeadId is { } lead ? (RecordKinds.Lead, lead) : (RecordKinds.Person, step.PersonId!.Value);
        activities.Add(new ActivityLink { Id = ids.NewId(), ActivityId = activityId, RecordKind = kind, RecordId = id, RecordKey = RecordKinds.Key(kind, id, null, null, null) });
    }
}

/// <summary>The job <c>Crm.Nurture.Send.Run</c> (per tenant, every 15 minutes): sends the nurture steps that are due (PRD RL6).</summary>
public sealed class NurtureJob(NurtureService service) : Eolent.Kernel.Jobs.IJob
{
    /// <summary>The job's manifest name.</summary>
    public const string Name = "Crm.Nurture.Send.Run";

    private const int MaxPerRun = 200;

    /// <inheritdoc />
    public async Task RunAsync(Eolent.Kernel.Jobs.JobContext context, CancellationToken cancellationToken) => await service.RunDueAsync(MaxPerRun, cancellationToken).ConfigureAwait(false);
}
