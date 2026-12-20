using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Application;
using Eolent.Kernel.Http;
using Eolent.Kernel.Mail;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;

namespace Eolent.Crm.Infrastructure;

/// <summary>
/// The only code of the module that opens an IMAP connection (PRD E4). The server's address goes through the outgoing-address check of the client <see cref="ClientName"/> and the connection is made
/// to the address that passed; TLS is required (implicit on port 993, otherwise STARTTLS, and a server that does not offer it is refused). The folder is opened read-only (EXAMINE), so nothing is
/// marked as read, changed or deleted on the server. No protocol log is kept and no exception text of the server leaves this class unchecked: callers log the type only.
/// </summary>
public sealed class ImapMailboxReader(OutgoingAddressGuard guard, TimeProvider time) : IMailboxReader
{
    /// <summary>The name of the outgoing client of the mailboxes.</summary>
    public const string ClientName = "crm-imap";

    private const int MaxTextLength = 100_000;
    private const long MaxMessageBytes = 10L * 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <inheritdoc />
    public async Task<MailboxRead> ReadAsync(MailboxConnection connection, string folder, long? knownUidValidity, long? afterUid, int max, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrEmpty(folder);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        var check = await guard.ForClient(ClientName).CheckAsync(new Uri($"https://{connection.Host}:{connection.Port}"), timeout.Token).ConfigureAwait(false);
        if (!check.Allowed)
        {
            throw new InvalidOperationException("The mailbox address is not allowed.");
        }

        Socket? socket = null;
        foreach (var address in check.Addresses)
        {
            var candidate = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await candidate.ConnectAsync(address, connection.Port, timeout.Token).ConfigureAwait(false);
                socket = candidate;
                break;
            }
            catch (SocketException)
            {
                candidate.Dispose();
            }
        }

        if (socket is null)
        {
            throw new IOException("The mailbox server cannot be reached.");
        }

        using var client = new ImapClient { Timeout = (int)Timeout.TotalMilliseconds };
        await client.ConnectAsync(socket, connection.Host, connection.Port, connection.Port == 993 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, timeout.Token).ConfigureAwait(false);
        await client.AuthenticateAsync(connection.UserName, connection.Password, timeout.Token).ConfigureAwait(false);
        var mailFolder = await client.GetFolderAsync(folder, timeout.Token).ConfigureAwait(false);
        await mailFolder.OpenAsync(FolderAccess.ReadOnly, timeout.Token).ConfigureAwait(false);
        var validity = (long)mailFolder.UidValidity;
        // UIDNEXT is optional in IMAP: without it the end of the folder is its highest UID, never an assumed 0 (which would read the whole folder on the first run).
        var end = mailFolder.UidNext is { } next ? next.Id - 1L : (await mailFolder.SearchAsync(SearchQuery.All, timeout.Token).ConfigureAwait(false)).Select(static u => (long)u.Id).DefaultIfEmpty(0L).Max();
        MailboxRead result;
        if (knownUidValidity != validity || afterUid is null)
        {
            result = new MailboxRead(validity, end, Reset: true, [], More: false);
        }
        else
        {
            var range = new UniqueIdRange(new UniqueId((uint)Math.Min(afterUid.Value + 1, uint.MaxValue - 1)), UniqueId.MaxValue);

            // Only the UIDs and sizes are fetched for the range (a few bytes a message); a message is downloaded in full only when it is within the size limit, so one large attachment cannot fill the memory.
            var summaries = (await mailFolder.FetchAsync(range, MessageSummaryItems.UniqueId | MessageSummaryItems.Size, timeout.Token).ConfigureAwait(false)).Where(u => u.UniqueId.Id > afterUid.Value).OrderBy(static u => u.UniqueId.Id).ToList();
            var items = new List<MailboxItem>();
            foreach (var summary in summaries.Take(max))
            {
                if (summary.Size is > MaxMessageBytes)
                {
                    // Too large to read: it is not logged, and the position moves past it.
                    items.Add(new MailboxItem(summary.UniqueId.Id, null));
                    continue;
                }

                var mime = await mailFolder.GetMessageAsync(summary.UniqueId, timeout.Token).ConfigureAwait(false);
                items.Add(new MailboxItem(summary.UniqueId.Id, Convert(mime, connection, folder, validity, summary.UniqueId.Id, time.GetUtcNow())));
            }

            result = new MailboxRead(validity, items.Count > 0 ? items[^1].Uid : afterUid.Value, Reset: false, items, summaries.Count > max);
        }

        try
        {
            await client.DisconnectAsync(quit: true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or SocketException or ServiceNotConnectedException or OperationCanceledException or ProtocolException)
        {
            // Everything was read; a failed LOGOUT changes nothing.
        }

        return result;
    }

    internal static InboundMailMessage? Convert(MimeMessage mime, MailboxConnection connection, string folder, long validity, long uid, DateTimeOffset now)
    {
        var from = mime.From.Mailboxes.FirstOrDefault();
        if (from is null)
        {
            return null;
        }

        var to = mime.To.Mailboxes.Select(Address).ToList();
        if (to.Count == 0 && connection.UserName.Contains('@', StringComparison.Ordinal))
        {
            // A blind copy has no To header: the mailbox's own address stands for the recipient.
            to.Add(new InboundMailAddress(connection.UserName));
        }

        // A message without a Message-Id gets one that is stable for the folder, so a repeat is still recognised.
        var messageId = string.IsNullOrWhiteSpace(mime.MessageId) ? $"imap:{connection.Host}:{folder}:{validity}:{uid}" : mime.MessageId;
        var attachments = mime.Attachments.OfType<MimePart>().Select(static a => new InboundMailAttachment(a.FileName ?? "attachment", a.ContentType.MimeType, SizeOf(a))).ToList();
        var text = mime.TextBody;
        return new InboundMailMessage(
            messageId,
            Address(from),
            to,
            mime.Subject ?? string.Empty,
            mime.Date == DateTimeOffset.MinValue ? now : mime.Date,
            attachments,
            mime.InReplyTo,
            [.. mime.References],
            [.. mime.Cc.Mailboxes.Select(Address)],
            text is { Length: > MaxTextLength } ? text[..MaxTextLength] : text);
    }

    private static InboundMailAddress Address(MailboxAddress address) => new(address.Address, string.IsNullOrWhiteSpace(address.Name) ? null : address.Name);

    private static long SizeOf(MimePart part)
    {
        try
        {
            return part.Content?.Stream is { CanSeek: true } stream ? stream.Length : 0;
        }
        catch (NotSupportedException)
        {
            return 0;
        }
    }
}
