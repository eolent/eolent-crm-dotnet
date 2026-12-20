using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Crm.Domain;

/// <summary>An e-mail template with merge fields (PRD E2).</summary>
public sealed class EmailTemplate : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The name, unique per tenant and language.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The name in lower case, so names are unique without regard to case.</summary>
    public string NameKey { get; set; } = string.Empty;

    /// <summary>The language (a culture code such as <c>en</c> or <c>cs</c>).</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>The subject, with merge fields.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>The body, with merge fields.</summary>
    public string Body { get; set; } = string.Empty;

    /// <summary>Whether the template can be used.</summary>
    public bool Active { get; set; } = true;

    /// <summary>The consent purpose of nurture steps that use the template, if any.</summary>
    public string? Purpose { get; set; }

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A conversation: messages grouped by their reply headers (PRD E6).</summary>
public sealed class EmailThread : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The id of the first message, unique per tenant.</summary>
    public string ThreadKey { get; set; } = string.Empty;
}

/// <summary>The directions of a logged message.</summary>
public static class MailDirections
{
    /// <summary>Sent from the CRM.</summary>
    public const string Outbound = "outbound";

    /// <summary>Received and logged.</summary>
    public const string Inbound = "inbound";
}

/// <summary>A logged message (PRD E1, E3, E5). Its addresses, subject and body are never written to a log, trace, event or audit entry.</summary>
public sealed class EmailMessage : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The thread.</summary>
    public Guid ThreadId { get; set; }

    /// <summary>The message's id, unique per tenant, so a repeat is the same message (PRD E3, X4). A sent message has an id of this module's own: the mail contract does not report the one it sets.</summary>
    public string MessageId { get; set; } = string.Empty;

    /// <summary>See <see cref="MailDirections"/>.</summary>
    public string Direction { get; set; } = string.Empty;

    /// <summary>When it was sent or received.</summary>
    public DateTimeOffset SentAt { get; set; }

    /// <summary>The subject; cleared by erasure.</summary>
    public string? Subject { get; set; }

    /// <summary>
    /// The body of a message that was logged before bodies went to the files module (PRD E5); cleared by erasure. New messages never write it, and the job
    /// <c>Crm.Mail.MoveBodies</c> moves the rows that still have it into files. The column goes in a later release.
    /// </summary>
    public string? Body { get; set; }

    /// <summary>The file of the files module that holds the body (PRD E5, ADR 0029), or null when the message has no body or it was erased.</summary>
    public Guid? BodyFileId { get; set; }

    /// <summary>How many addresses the message has.</summary>
    public int ParticipantCount { get; set; }

    /// <summary>The names and sizes of the attachments as JSON; their content is not kept (PRD E5).</summary>
    public string? AttachmentsJson { get; set; }

    /// <summary>For an inbound message that matched nobody: <c>pending</c> until a user links or ignores it, then <c>linked</c> or <c>ignored</c>; null for a message that was logged. Pending messages are erased after the retention (PRD E3).</summary>
    public string? ReviewState { get; set; }

    /// <summary>The user who sent it, for an outbound message.</summary>
    public Guid? SenderId { get; set; }

    /// <summary>The <c>email</c> activity that shows it on the records.</summary>
    public Guid? ActivityId { get; set; }

    /// <summary>The mailbox the message was read from (PRD E4), or null; the message is erased with the mailbox (PRD D3).</summary>
    public Guid? MailboxId { get; set; }
}

/// <summary>An address on a logged message and the record it was matched to (PRD E1, E3). Erasure removes the row.</summary>
public sealed class EmailParticipant : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The message.</summary>
    public Guid MessageId { get; set; }

    /// <summary><c>from</c>, <c>to</c>, <c>cc</c> or <c>bcc</c>.</summary>
    public string Role { get; set; } = string.Empty;

    /// <summary>The address as written.</summary>
    public string Address { get; set; } = string.Empty;

    /// <summary>The address in lower case, for matching.</summary>
    public string AddressKey { get; set; } = string.Empty;

    /// <summary>The matched lead.</summary>
    public Guid? LeadId { get; set; }

    /// <summary>The matched person.</summary>
    public Guid? PersonId { get; set; }
}
