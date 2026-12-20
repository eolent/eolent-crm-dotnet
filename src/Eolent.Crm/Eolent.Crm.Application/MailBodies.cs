using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Domain;
using Eolent.Files.Contracts;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Persistence;

namespace Eolent.Crm.Application;

/// <summary>
/// The body of a logged message is a file of the message in the files module (PRD E5, ADR 0029), not a column of the message's row. The text is never logged, never put in an
/// event, an audit entry or an exception message. Storing and removing join the caller's unit of work.
/// </summary>
public sealed class MailBodies(IRecordFiles files)
{
    /// <summary>The audit resource type the files of a message belong to.</summary>
    public const string OwnerType = "Crm.EmailMessage";

    /// <summary>The name of the file of a body.</summary>
    public const string FileName = "body.txt";

    /// <summary>The most characters of a body that are kept; the rest is cut (a body this long is not a message a person wrote).</summary>
    public const int MaxChars = 1_000_000;

    /// <summary>Stores <paramref name="text"/> as the body of <paramref name="messageId"/> and returns the file, or null when there is no text.</summary>
    public async Task<Guid?> StoreAsync(Guid messageId, string? text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var kept = text.Length <= MaxChars ? text : text[..(char.IsHighSurrogate(text[MaxChars - 1]) ? MaxChars - 1 : MaxChars)];
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(kept));
        await using (stream.ConfigureAwait(false))
        {
            var file = await files.AddAsync(new FileOwner(OwnerType, messageId), new FileUpload(FileName, stream), cancellationToken).ConfigureAwait(false);
            return file.Id;
        }
    }

    /// <summary>The body of <paramref name="message"/>, or null when it has none (or was erased). A message that was logged before bodies went to files still has its text in the row.</summary>
    public async Task<string?> ReadAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.BodyFileId is not { } fileId)
        {
            return message.Body;
        }

        var opened = await files.OpenAsync(new FileOwner(OwnerType, message.Id), fileId, cancellationToken).ConfigureAwait(false);
        if (opened is null)
        {
            return null;
        }

        await using (opened.ConfigureAwait(false))
        {
            using var reader = new StreamReader(opened.Content, Encoding.UTF8);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Removes the body of <paramref name="messageId"/> in the caller's unit of work; its content stays in the store for the module's retention (seven days at least).</summary>
    public Task DropAsync(Guid messageId, CancellationToken cancellationToken) => files.RemoveAllAsync(new FileOwner(OwnerType, messageId), cancellationToken);
}

/// <summary>
/// Moves the bodies that were logged before they went to the files module out of the message rows and into files (PRD E5). It is safe to run again and while mail arrives: a row
/// is moved in a transaction of its own, a row that was erased in the meantime is left alone, and a message without a body in its row is not touched.
/// </summary>
public sealed class MailBodyMoveService(IEmailStore store, MailBodies bodies, IUnitOfWork unit, TimeProvider time)
{
    private const int Batch = 100;

    /// <summary>Moves bodies in batches until none is left or <paramref name="budget"/> has passed, and returns how many were moved. The budget is checked between messages.</summary>
    public async Task<int> RunAsync(TimeSpan budget, CancellationToken cancellationToken)
    {
        var deadline = time.GetUtcNow() + budget;
        var moved = 0;
        while (time.GetUtcNow() < deadline)
        {
            var ids = await store.GetLegacyBodyIdsAsync(Batch, cancellationToken).ConfigureAwait(false);
            if (ids.Count == 0)
            {
                break;
            }

            var movedInBatch = 0;
            foreach (var id in ids)
            {
                if (time.GetUtcNow() >= deadline)
                {
                    return moved + movedInBatch;
                }

                var done = await CrmTransactions.RunAsync(unit, async token =>
                {
                    var message = await store.GetTrackedMessageAsync(id, token).ConfigureAwait(false);
                    if (message?.Body is null || message.BodyFileId is not null)
                    {
                        return false;
                    }

                    message.BodyFileId = await bodies.StoreAsync(id, message.Body, token).ConfigureAwait(false);
                    message.Body = null;
                    await unit.CommitAsync(token).ConfigureAwait(false);
                    return true;
                }, cancellationToken).ConfigureAwait(false);
                if (done)
                {
                    movedInBatch++;
                }
            }

            moved += movedInBatch;

            // A batch in which nothing moved (every row was erased or moved by someone else meanwhile) ends the run, so it cannot spin.
            if (movedInBatch == 0)
            {
                break;
            }
        }

        return moved;
    }
}

/// <summary>The job <c>Crm.Mail.MoveBodies</c> (per tenant, daily): moves the bodies that are still in message rows into files until none is left or eight minutes have passed (the job's timeout is ten), so a backlog drains in the first runs and not at a fixed number a day (PRD E5).</summary>
public sealed class MailBodyMoveJob(MailBodyMoveService service) : IJob
{
    /// <summary>The job's manifest name.</summary>
    public const string Name = "Crm.Mail.MoveBodies";

    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(8);

    /// <inheritdoc />
    public async Task RunAsync(JobContext context, CancellationToken cancellationToken) => await service.RunAsync(Budget, cancellationToken).ConfigureAwait(false);
}
