using System;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.Crm.Domain;

/// <summary>The states of a mailbox (PRD E4).</summary>
public static class MailboxStatuses
{
    /// <summary>The job reads it.</summary>
    public const string Active = "active";

    /// <summary>It failed repeatedly; the job leaves it alone until an administrator turns it on again.</summary>
    public const string Failed = "failed";

    /// <summary>It is being removed with its records (PRD D3); the job leaves it alone.</summary>
    public const string Removing = "removing";
}

/// <summary>A mailbox of the tenant that the module reads over IMAP to log mail (PRD E4). The password is a secret of the record (ADR 0026): written, never read.</summary>
public sealed class Mailbox : ITenantScoped, IVersioned
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>A name for people to tell mailboxes apart.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The IMAP server.</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>The port; the connection is always TLS (implicit on 993, otherwise STARTTLS, which is required).</summary>
    public int Port { get; set; }

    /// <summary>The login name.</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>The password, protected under the record's purpose. Never returned, audited, published or logged.</summary>
    [AuditIgnore]
    public string ProtectedPassword { get; set; } = string.Empty;

    /// <summary>When the password was last set.</summary>
    public DateTimeOffset PasswordSetAt { get; set; }

    /// <summary>One of <see cref="MailboxStatuses"/>.</summary>
    public string Status { get; set; } = MailboxStatuses.Active;

    /// <summary>How many runs in a row failed.</summary>
    public int FailureCount { get; set; }

    /// <summary>When the mailbox was marked failed.</summary>
    public DateTimeOffset? FailedAt { get; set; }

    /// <summary>When the last run that read it ended without a failure.</summary>
    public DateTimeOffset? LastPolledAt { get; set; }

    /// <summary>The concurrency token and the version the API shows.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Bookkeeping that changes with every change.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A folder of a mailbox and the position read in it (PRD E4).</summary>
public sealed class MailboxFolder : ITenantScoped
{
    /// <summary>The identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The mailbox.</summary>
    public Guid MailboxId { get; set; }

    /// <summary>The folder's name on the server.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The server's UIDVALIDITY of the folder when the position was taken; null before the first read.</summary>
    public long? UidValidity { get; set; }

    /// <summary>The highest UID read; null before the first read.</summary>
    public long? LastUid { get; set; }
}
