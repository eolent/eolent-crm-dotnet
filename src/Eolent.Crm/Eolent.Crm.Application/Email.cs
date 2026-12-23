using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Contracts;
using Eolent.Crm.Domain;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Localization;
using Eolent.Kernel.Mail;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Parties.Contracts;

namespace Eolent.Crm.Application;

/// <summary>What a list of templates is narrowed by.</summary>
/// <param name="Language">One language, or null.</param>
/// <param name="ActiveOnly">Only the active ones.</param>
public sealed record TemplateFilter(string? Language, bool ActiveOnly);

/// <summary>What a client sends to create a template (PRD E2).</summary>
public sealed record NewTemplate(string? Name, string? Language, string? Subject, string? Body, string? Purpose = null);

/// <summary>The persistence the e-mail use cases need.</summary>
public interface IEmailStore
{
    /// <summary>One tracked template, or null.</summary>
    Task<EmailTemplate?> GetTemplateAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The templates, by name and language.</summary>
    Task<IReadOnlyList<EmailTemplate>> ListTemplatesAsync(TemplateFilter filter, CancellationToken cancellationToken);

    /// <summary>The templates of one name, in every language.</summary>
    Task<IReadOnlyList<EmailTemplate>> GetTemplatesByNameAsync(string name, CancellationToken cancellationToken);

    /// <summary>One message, or null.</summary>
    Task<EmailMessage?> GetMessageAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The addresses of one message.</summary>
    Task<IReadOnlyList<EmailParticipant>> GetParticipantsAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>The leads (not merged, not converted) whose e-mail key is one of <paramref name="keys"/>: id, key and owner.</summary>
    Task<IReadOnlyList<(Guid Id, string Key, Guid? OwnerId)>> FindLeadsByEmailKeysAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken);

    /// <summary>The thread of the first message whose id is among <paramref name="messageIds"/>, or null.</summary>
    Task<Guid?> FindThreadAsync(IReadOnlyCollection<string> messageIds, CancellationToken cancellationToken);

    /// <summary>Whether a message with this id is already logged.</summary>
    Task<bool> MessageExistsAsync(string messageId, CancellationToken cancellationToken);

    /// <summary>The messages waiting for review, newest first, after a position.</summary>
    Task<(IReadOnlyList<EmailMessage> Items, bool HasMore)> ListPendingAsync(int limit, ActivityPosition? after, CancellationToken cancellationToken);

    /// <summary>One tracked message, or null.</summary>
    Task<EmailMessage?> GetTrackedMessageAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The ids of at most <paramref name="max"/> messages that still have their body in the row (PRD E5).</summary>
    Task<IReadOnlyList<Guid>> GetLegacyBodyIdsAsync(int max, CancellationToken cancellationToken);

    /// <summary>Pending messages received before <paramref name="cutoff"/>, tracked.</summary>
    Task<IReadOnlyList<EmailMessage>> GetExpiredPendingAsync(DateTimeOffset cutoff, int max, CancellationToken cancellationToken);

    /// <summary>The messages of one thread, oldest first.</summary>
    Task<IReadOnlyList<EmailMessage>> GetThreadAsync(Guid threadId, CancellationToken cancellationToken);

    /// <summary>The tracked addresses of one message.</summary>
    Task<IReadOnlyList<EmailParticipant>> GetTrackedParticipantsAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>How many messages a thread has.</summary>
    Task<int> CountThreadMessagesAsync(Guid threadId, CancellationToken cancellationToken);

    /// <summary>One tracked thread, or null.</summary>
    Task<EmailThread?> GetTrackedThreadAsync(Guid threadId, CancellationToken cancellationToken);

    /// <summary>Whether a thread with this key exists.</summary>
    Task<bool> ThreadKeyExistsAsync(string threadKey, CancellationToken cancellationToken);

    /// <summary>Up to <paramref name="max"/> messages that were read from the mailbox, tracked for removal (PRD D3).</summary>
    Task<IReadOnlyList<EmailMessage>> GetTrackedMessagesOfMailboxAsync(Guid mailboxId, int max, CancellationToken cancellationToken);

    /// <summary>Removes a thread.</summary>
    void Remove(EmailThread thread);

    /// <summary>Removes a message.</summary>
    void Remove(EmailMessage message);

    /// <summary>Removes an address of a message.</summary>
    void Remove(EmailParticipant participant);

    /// <summary>Starts tracking a template.</summary>
    void Add(EmailTemplate emailTemplate);

    /// <summary>Starts tracking a thread.</summary>
    void Add(EmailThread thread);

    /// <summary>Starts tracking a message.</summary>
    void Add(EmailMessage message);

    /// <summary>Starts tracking an address of a message.</summary>
    void Add(EmailParticipant participant);
}

/// <summary>A recipient of a message: a person or a lead.</summary>
/// <param name="Kind"><c>person</c> or <c>lead</c>.</param>
/// <param name="Id">The id.</param>
public sealed record RecipientInput(string? Kind, Guid? Id);

/// <summary>What a user sends to write a message from a record (PRD E1): a template or a subject and a body, and the people and leads it goes to. Each recipient gets a message of their own.</summary>
/// <param name="Recipients">One to twenty people or leads.</param>
/// <param name="TemplateId">A template, or null to write the subject and body.</param>
/// <param name="Subject">The subject (when no template), with merge fields.</param>
/// <param name="Body">The body (when no template), with merge fields.</param>
/// <param name="OpportunityId">An opportunity the message concerns; it is also linked and feeds <c>{{opportunity.name}}</c> and <c>{{company.name}}</c>.</param>
public sealed record SendEmail(IReadOnlyList<RecipientInput>? Recipients, Guid? TemplateId = null, string? Subject = null, string? Body = null, Guid? OpportunityId = null);

/// <summary>A message that was queued and logged.</summary>
/// <param name="MessageId">The logged message.</param>
/// <param name="ActivityId">Its <c>email</c> activity.</param>
public sealed record SentEmail(Guid MessageId, Guid ActivityId);

/// <summary>The data of <c>crm.email.sent</c>: ids only, never an address, subject or body (PRD E5).</summary>
/// <param name="MessageId">The logged message.</param>
/// <param name="Recipients">How many addresses it went to.</param>
public sealed record EmailSentEventData(Guid MessageId, int Recipients);

/// <summary>The e-mail use cases: templates and sending from a record (PRD E1, E2, E7).</summary>
public sealed partial class EmailService(
    IEmailStore store,
    IActivityStore activities,
    ILeadStore leads,
    IOpportunityStore opportunities,
    ICompanyLookup companies,
    IPersonLookup people,
    IPrincipalDirectory directory,
    IMailSender mail,
    MailBodies bodies,
    IDefaultCultureProvider cultures,
    ITenantContext tenants,
    ICallerAccessor callers,
    IUnitOfWork unit,
    IOutbox outbox,
    IAuditTrail audit,
    IIdGenerator ids,
    TimeProvider time)
{
    /// <summary>The names a template patch may carry.</summary>
    public static IReadOnlyList<string> PatchNames { get; } = ["name", "language", "subject", "body", "purpose"];

    /// <summary>The merge fields (PRD E2): the set is fixed and a template runs no code.</summary>
    public static IReadOnlyList<string> Fields { get; } = ["lead.name", "person.firstName", "company.name", "opportunity.name", "owner.name"];

    private const string Module = "crm";
    private const int MaxRecipients = 20;

    /// <summary>Creates a template; the fields it uses are checked (PRD E2).</summary>
    public Task<EmailTemplate> CreateTemplateAsync(NewTemplate request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CrmTransactions.RunAsync(unit, async token =>
        {
            var now = time.GetUtcNow();
            var template = new EmailTemplate { Id = ids.NewId(), CreatedAt = now, UpdatedAt = now, Active = true };
            Apply(template, request.Name, request.Language, request.Subject, request.Body, request.Purpose);
            if ((await store.GetTemplatesByNameAsync(template.Name, token).ConfigureAwait(false)).Any(t => string.Equals(t.Language, template.Language, StringComparison.OrdinalIgnoreCase)))
            {
                throw EolentException.Of(CrmErrors.TemplateNameTaken, 409, ("name", template.Name));
            }

            store.Add(template);
            audit.RecordAction(Module, "EmailTemplate", template.Id.ToString(), "create");
            await unit.CommitAsync(token).ConfigureAwait(false);
            return template;
        }, cancellationToken);
    }

    /// <summary>One template, or a not found error.</summary>
    public async Task<EmailTemplate> GetTemplateRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await store.GetTemplateAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>The templates.</summary>
    public Task<IReadOnlyList<EmailTemplate>> ListTemplatesAsync(TemplateFilter filter, CancellationToken cancellationToken) => store.ListTemplatesAsync(filter, cancellationToken);

    /// <summary>Changes a template by a merge patch, or turns it on or off (<paramref name="active"/>).</summary>
    public async Task UpdateTemplateAsync(EmailTemplate template, MergePatch patch, bool? active, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(patch);
        var name = patch.Apply("name", template.Name);
        var language = patch.Apply("language", template.Language);
        Apply(template, name, language, patch.Apply("subject", template.Subject), patch.Apply("body", template.Body), patch.Apply("purpose", template.Purpose));
        if (active is { } a)
        {
            template.Active = a;
        }

        if ((await store.GetTemplatesByNameAsync(template.Name, cancellationToken).ConfigureAwait(false)).Any(t => t.Id != template.Id && string.Equals(t.Language, template.Language, StringComparison.OrdinalIgnoreCase)))
        {
            throw EolentException.Of(CrmErrors.TemplateNameTaken, 409, ("name", template.Name));
        }

        template.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, "EmailTemplate", template.Id.ToString(), "update");
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            throw EolentException.Of(CrmErrors.TemplateNameTaken, 409, ("name", template.Name));
        }
    }

    /// <summary>
    /// Writes a message to each recipient and logs it (PRD E1). The message is queued through the kernel's sender inside the unit of work, so a rolled-back change sends nothing; its key is the logged message's
    /// id and holds no personal data. The From address is the tenant's and Reply-To is the sending user's address. Each message is logged as an <c>email</c> activity on the recipient's record (and the
    /// opportunity). A merge field with no value for a recipient refuses the whole request before anything is queued (PRD E2).
    /// </summary>
    public Task<IReadOnlyList<SentEmail>> SendAsync(SendEmail request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CrmTransactions.RunAsync(unit, async token =>
        {
            if (request.Recipients is null || request.Recipients.Count is 0 or > MaxRecipients)
            {
                throw new EolentValidationException([ValidationItem.Invalid("recipients")]);
            }

            var caller = callers.Current ?? throw EolentException.Unauthenticated();
            var sender = (await directory.GetContactsAsync([caller.Id], token).ConfigureAwait(false)) is { Count: > 0 } contacts ? contacts[0] : null;
            var opportunity = request.OpportunityId is { } oid ? await opportunities.GetAsync(oid, token).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem(CrmErrors.RecordInvalid, "opportunityId")]) : null;
            CompanyInfo? company = opportunity?.CompanyId is { } cid ? await companies.GetAsync(cid, token).ConfigureAwait(false) : null;
            var chosen = request.TemplateId is { } tid ? await store.GetTemplateAsync(tid, token).ConfigureAwait(false) ?? throw new EolentValidationException([ValidationItem.Invalid("templateId")]) : null;
            if (chosen is { Active: false })
            {
                throw new EolentValidationException([ValidationItem.Invalid("templateId")]);
            }

            var tenantDefault = await cultures.GetTenantDefaultAsync(tenants.CurrentTenantId, token).ConfigureAwait(false);
            var siblings = chosen is null ? [] : await store.GetTemplatesByNameAsync(chosen.Name, token).ConfigureAwait(false);
            var now = time.GetUtcNow();
            var prepared = new List<(RecipientInput Recipient, string Address, string Subject, string Text, Guid? LeadId, Guid? PersonId)>();
            for (var i = 0; i < request.Recipients.Count; i++)
            {
                var r = request.Recipients[i];
                string? address;
                string? language;
                Lead? lead = null;
                PersonInfo? person = null;
                if (r.Id is not { } rid || r.Kind is not ("person" or "lead"))
                {
                    throw new EolentValidationException([ValidationItem.Invalid($"recipients[{i}]")]);
                }

                if (r.Kind == "lead")
                {
                    lead = await leads.GetAsync(rid, token).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem(CrmErrors.RecordInvalid, $"recipients[{i}]")]);
                    (address, language) = (lead.Email, lead.Language);
                }
                else
                {
                    person = await people.GetAsync(rid, token).ConfigureAwait(false) is { IsErased: false } found ? found : throw new EolentValidationException([new ValidationItem(CrmErrors.RecordInvalid, $"recipients[{i}]")]);
                    (address, language) = (person.Email, person.Language);
                }

                if (CrmText.Clean(address) is not { } to || !MailLimits.IsAddress(to))
                {
                    throw new EolentValidationException([new ValidationItem(CrmErrors.RecipientNoAddress, $"recipients[{i}]")]);
                }

                // The template for a recipient is the one in their preferred language, then the tenant's default culture, then the one named (PRD E2).
                var template = chosen is null ? null : Pick(siblings, chosen, language, tenantDefault);
                var rawSubject = template?.Subject ?? CrmText.Clean(request.Subject);
                var rawBody = template?.Body ?? CrmText.Clean(request.Body);
                if (rawSubject is null || rawBody is null || rawSubject.Length > 255 || rawBody.Length > 20_000)
                {
                    throw new EolentValidationException([ValidationItem.Invalid(chosen is null ? "subject" : "templateId")]);
                }

                var values = new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["lead.name"] = lead?.Name,
                    ["person.firstName"] = person?.FirstName,
                    ["company.name"] = company?.Name,
                    ["opportunity.name"] = opportunity?.Name,
                    ["owner.name"] = sender?.DisplayName,
                };
                var mergedSubject = Merge(rawSubject, values, $"recipients[{i}]");

                // The merged subject is what is queued and logged, so its length and shape are checked after the fields are filled in.
                if (mergedSubject.Length > 255 || mergedSubject.AsSpan().ContainsAny('\r', '\n', '\0'))
                {
                    throw new EolentValidationException([new ValidationItem(CrmErrors.FieldInvalid, $"recipients[{i}]")]);
                }

                prepared.Add((r, to, mergedSubject, Merge(rawBody, values, $"recipients[{i}]"), lead?.Id, person?.Id));
            }

            var sent = new List<SentEmail>();
            foreach (var item in prepared)
            {
                var messageId = ids.NewId();
                var threadId = ids.NewId();
                var activityId = ids.NewId();
                var logicalId = string.Create(CultureInfo.InvariantCulture, $"crm-out-{messageId:N}");
                var html = "<p>" + WebUtility.HtmlEncode(item.Text).Replace("\n\n", "</p><p>", StringComparison.Ordinal).Replace("\n", "<br>", StringComparison.Ordinal) + "</p>";
                var result = await mail.QueueAsync(new MailMessage(string.Create(CultureInfo.InvariantCulture, $"crm:email:{messageId:N}"), [item.Address], item.Subject, item.Text, html, sender?.Email), token).ConfigureAwait(false);
                if (result == MailQueueResult.NotAvailable)
                {
                    throw EolentException.Of(CrmErrors.MailUnavailable, 409);
                }

                store.Add(new EmailThread { Id = threadId, ThreadKey = logicalId });
                store.Add(new EmailMessage { Id = messageId, ThreadId = threadId, MessageId = logicalId, Direction = MailDirections.Outbound, SentAt = now, Subject = item.Subject, BodyFileId = await bodies.StoreAsync(messageId, item.Text, token).ConfigureAwait(false), ParticipantCount = 1, SenderId = caller.Id, ActivityId = activityId });
                store.Add(new EmailParticipant { Id = ids.NewId(), MessageId = messageId, Role = "to", Address = item.Address, AddressKey = item.Address.ToLowerInvariant(), LeadId = item.LeadId, PersonId = item.PersonId });
                activities.Add(new Activity { Id = activityId, Kind = ActivityKinds.Email, Subject = item.Subject, SearchKey = item.Subject.ToLowerInvariant(), OwnerId = caller.Id, At = now, OccurredAt = now, EmailMessageId = messageId, CreatedBy = caller.Id, CreatedAt = now, UpdatedAt = now });
                var links = new List<(string Kind, Guid Id)> { item.LeadId is { } l ? (RecordKinds.Lead, l) : (RecordKinds.Person, item.PersonId!.Value) };
                if (opportunity is not null)
                {
                    links.Add((RecordKinds.Opportunity, opportunity.Id));
                }

                foreach (var (kind, id) in links)
                {
                    activities.Add(new ActivityLink { Id = ids.NewId(), ActivityId = activityId, RecordKind = kind, RecordId = id, RecordKey = RecordKinds.Key(kind, id, null, null, null) });
                }

                audit.RecordAction(Module, "EmailMessage", messageId.ToString(), "send");
                outbox.Publish(CrmEvents.EmailSent, new EmailSentEventData(messageId, 1), messageId.ToString());
                sent.Add(new SentEmail(messageId, activityId));
            }

            await unit.CommitAsync(token).ConfigureAwait(false);
            return (IReadOnlyList<SentEmail>)sent;
        }, cancellationToken);
    }

    /// <summary>The prefixes of the fields the CRM fills itself; no module's name may be one of them.</summary>
    internal static IReadOnlyList<string> ReservedPrefixes { get; } = ["lead", "person", "company", "opportunity", "owner", "crm"];

    /// <summary>
    /// Prepares a template for one recipient without sending or logging anything (PRD K1, E2): the recipient's own fields from the CRM, the caller's fields as given. A field with no value refuses the call.
    /// </summary>
    public async Task<(string Subject, string Body, string Language)> RenderAsync(Guid templateId, string recipientKind, Guid recipientId, IReadOnlyDictionary<string, string> fields, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var chosen = await store.GetTemplateAsync(templateId, cancellationToken).ConfigureAwait(false);
        if (chosen is not { Active: true })
        {
            throw new EolentValidationException([ValidationItem.Invalid("templateId")]);
        }

        Lead? lead = null;
        PersonInfo? person = null;
        string? language;
        if (recipientKind == RecordKinds.Lead)
        {
            // An erased lead has only a placeholder left and a merged lead's facts live on the survivor: neither is a recipient, as an erased person is not.
            lead = await leads.GetAsync(recipientId, cancellationToken).ConfigureAwait(false) is { ErasedAt: null, MergedIntoId: null } found ? found : throw new EolentValidationException([new ValidationItem(CrmErrors.RecordInvalid, "recipient")]);
            language = lead.Language;
        }
        else if (recipientKind == RecordKinds.Person)
        {
            person = await people.GetAsync(recipientId, cancellationToken).ConfigureAwait(false) is { IsErased: false } found ? found : throw new EolentValidationException([new ValidationItem(CrmErrors.RecordInvalid, "recipient")]);
            language = person.Language;
        }
        else
        {
            throw new EolentValidationException([ValidationItem.Invalid("recipient")]);
        }

        var siblings = await store.GetTemplatesByNameAsync(chosen.Name, cancellationToken).ConfigureAwait(false);
        var template = Pick(siblings, chosen, language, await cultures.GetTenantDefaultAsync(tenants.CurrentTenantId, cancellationToken).ConfigureAwait(false));
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["lead.name"] = lead?.Name,
            ["person.firstName"] = person?.FirstName,
        };
        foreach (var (name, value) in fields)
        {
            values[name] = value;
        }

        var subject = Merge(template.Subject, values, "fields");
        if (subject.Length > 255 || subject.AsSpan().ContainsAny('\r', '\n', '\0'))
        {
            throw new EolentValidationException([new ValidationItem(CrmErrors.FieldInvalid, "fields")]);
        }

        var body = Merge(template.Body, values, "fields");

        // The filled-in text is what the caller will queue, so its length is checked after the fields are in, like the subject's.
        return body.Length > 20_000 ? throw new EolentValidationException([new ValidationItem(CrmErrors.FieldInvalid, "fields")]) : (subject, body, template.Language);
    }

    /// <summary>The messages of one thread, oldest first.</summary>
    public Task<IReadOnlyList<EmailMessage>> GetThreadAsync(Guid threadId, CancellationToken cancellationToken) => store.GetThreadAsync(threadId, cancellationToken);

    /// <summary>One logged message with its addresses (PRD E1, E5), or a not found error.</summary>
    public async Task<(EmailMessage Message, IReadOnlyList<EmailParticipant> Participants)> GetMessageAsync(Guid id, CancellationToken cancellationToken)
    {
        var message = await store.GetMessageAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        return (message, await store.GetParticipantsAsync(id, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The body of a logged message (PRD E5); opening it is in the audit log of the files module.</summary>
    public Task<string?> ReadBodyAsync(EmailMessage message, CancellationToken cancellationToken) => bodies.ReadAsync(message, cancellationToken);

    internal static EmailTemplate Pick(IReadOnlyList<EmailTemplate> siblings, EmailTemplate chosen, string? language, string? tenantDefault)
    {
        EmailTemplate? In(string? code) => code is null ? null : siblings.FirstOrDefault(t => t.Active && string.Equals(t.Language, code, StringComparison.OrdinalIgnoreCase));
        return In(language) ?? In(tenantDefault) ?? chosen;
    }

    // Replaces {{field}} by its value; a field outside the set, or with no value, refuses the message (PRD E2): nothing is sent with a gap.
    internal static string Merge(string text, Dictionary<string, string?> values, string path)
        => FieldPattern().Replace(text, match =>
        {
            var field = match.Groups[1].Value;
            return values.TryGetValue(field, out var value) && CrmText.Clean(value) is { } clean ? clean : throw new EolentValidationException([new ValidationItem(CrmErrors.FieldInvalid, path)]);
        });

    private static void Apply(EmailTemplate template, string? name, string? language, string? subject, string? body, string? purpose)
    {
        var problems = new List<ValidationItem>();
        var cleanName = CrmText.Clean(name);
        if (cleanName is null || cleanName.Length > 100)
        {
            problems.Add(ValidationItem.Invalid("name"));
        }

        var cleanLanguage = CrmText.Clean(language)?.ToLowerInvariant();
        if (cleanLanguage is null || cleanLanguage.Length > 10)
        {
            problems.Add(ValidationItem.Invalid("language"));
        }

        var cleanSubject = CrmText.Clean(subject);
        if (cleanSubject is null || cleanSubject.Length > 255 || cleanSubject.AsSpan().ContainsAny('\r', '\n'))
        {
            problems.Add(ValidationItem.Invalid("subject"));
        }

        var cleanBody = CrmText.Clean(body);
        if (cleanBody is null || cleanBody.Length > 20_000)
        {
            problems.Add(ValidationItem.Invalid("body"));
        }

        if (CrmText.Clean(purpose) is { Length: > 50 })
        {
            problems.Add(ValidationItem.Invalid("purpose"));
        }

        foreach (var field in FieldPattern().Matches((cleanSubject ?? string.Empty) + " " + (cleanBody ?? string.Empty)).Select(static m => m.Groups[1].Value).Distinct())
        {
            if (!Fields.Contains(field) && !IsModuleField(field))
            {
                problems.Add(new ValidationItem(CrmErrors.FieldInvalid, "body"));
            }
        }

        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }

        template.Name = cleanName!;
        template.NameKey = cleanName!.ToLowerInvariant();
        template.Language = cleanLanguage!;
        template.Subject = cleanSubject!;
        template.Body = cleanBody!;
        template.Purpose = CrmText.Clean(purpose);
    }

    // A field of another module, <module>.<field> (PRD E2): the CRM cannot know the set, the module that prepares the message passes the values, and a template that is sent from a record (no values) is refused.
    private static bool IsModuleField(string field) => ModuleFieldPattern().IsMatch(field) && !ReservedPrefixes.Contains(field[..field.IndexOf('.', StringComparison.Ordinal)], StringComparer.Ordinal);

    [GeneratedRegex("^[a-z][a-z0-9-]{1,39}\\.[A-Za-z][A-Za-z0-9]{0,39}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex ModuleFieldPattern();

    [GeneratedRegex(@"\{\{\s*([^{}]*?)\s*\}\}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex FieldPattern();
}
