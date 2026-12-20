using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Contracts;
using Eolent.Kernel.Errors;

namespace Eolent.Crm.Application;

/// <summary>One row of an import (PRD I1): the facts of a lead. The source is always <c>import</c> and the owner is the importing user.</summary>
public sealed record ImportRow(string? Name, string? Email, string? Phone = null, string? CompanyName = null, string? Country = null, string? Language = null, string? Note = null);

/// <summary>What happens to one row.</summary>
public static class ImportOutcomes
{
    /// <summary>The row makes a new lead.</summary>
    public const string Create = "create";

    /// <summary>An open lead has the address already (PRD L4), or an earlier row of the file has it; the row is skipped.</summary>
    public const string Duplicate = "duplicate";

    /// <summary>The row breaks a rule of a lead made by hand; the paths say which.</summary>
    public const string Invalid = "invalid";
}

/// <summary>The result for one row, numbered from 1 in the order of the file.</summary>
/// <param name="Row">The row number.</param>
/// <param name="Outcome">See <see cref="ImportOutcomes"/>.</param>
/// <param name="ExistingId">The lead that holds the address, for a duplicate of an existing lead.</param>
/// <param name="Errors">The body paths that are wrong, for an invalid row.</param>
/// <param name="LeadId">The lead made, once the import was confirmed and the row created one.</param>
public sealed record ImportRowResult(int Row, string Outcome, Guid? ExistingId, IReadOnlyList<string> Errors, Guid? LeadId = null);

/// <summary>
/// Imports leads from rows in two steps (PRD I1): <see cref="CheckAsync"/> reads and checks the rows and writes nothing; <see cref="ImportAsync"/> repeats the check and creates the rows that are fine, each as a lead made by hand
/// with the source <c>import</c>. An import never changes an existing lead. At most 1,000 rows a call.
/// </summary>
public sealed class LeadImportService(LeadService leads)
{
    /// <summary>The most rows one call takes.</summary>
    public const int MaxRows = 1000;

    private const string ImportSource = "import";

    /// <summary>Checks the rows and writes nothing.</summary>
    public async Task<IReadOnlyList<ImportRowResult>> CheckAsync(IReadOnlyList<ImportRow>? rows, CancellationToken cancellationToken)
    {
        rows = CheckSize(rows);

        // One query for every address of the file, not one per row.
        var open = await leads.FindOpenByEmailKeysAsync([.. rows.Select(static r => CrmText.EmailKey(r.Email)).OfType<string>().Distinct(StringComparer.Ordinal)], cancellationToken).ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<ImportRowResult>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            results.Add(await CheckRowAsync(i + 1, rows[i], open, seen, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }

    /// <summary>
    /// Checks the rows once and creates the ones that are fine, each in its own commit; the answer says what each row did. The import is not atomic: a failure part way leaves the rows before it created, and the same call
    /// repeated reports those rows as duplicates (with <c>existingId</c>) and creates only the rest, so a retry never makes a lead twice.
    /// </summary>
    public async Task<IReadOnlyList<ImportRowResult>> ImportAsync(IReadOnlyList<ImportRow>? rows, CancellationToken cancellationToken)
    {
        var checks = await CheckAsync(rows, cancellationToken).ConfigureAwait(false);
        var results = new List<ImportRowResult>(checks.Count);
        foreach (var check in checks)
        {
            if (check.Outcome != ImportOutcomes.Create)
            {
                results.Add(check);
                continue;
            }

            try
            {
                var lead = await leads.CreateAsync(ToLead(rows![check.Row - 1]), cancellationToken).ConfigureAwait(false);
                results.Add(check with { LeadId = lead.Id });
            }
            catch (EolentValidationException ex)
            {
                results.Add(check with { Outcome = ImportOutcomes.Invalid, Errors = Paths(ex) });
            }
            catch (EolentException ex) when (ex.Code == CrmErrors.LeadDuplicate)
            {
                // Another request took the address between the check and the write.
                results.Add(check with { Outcome = ImportOutcomes.Duplicate });
            }
        }

        return results;
    }

    private static IReadOnlyList<ImportRow> CheckSize(IReadOnlyList<ImportRow>? rows)
    {
        if (rows is null || rows.Count == 0 || rows.Count > MaxRows || rows.Any(static r => r is null))
        {
            throw new EolentValidationException([ValidationItem.Invalid("rows")]);
        }

        return rows;
    }

    private async Task<ImportRowResult> CheckRowAsync(int number, ImportRow row, IReadOnlyDictionary<string, Guid> open, HashSet<string> seen, CancellationToken cancellationToken)
    {
        try
        {
            await leads.ValidateAsync(ToLead(row), cancellationToken).ConfigureAwait(false);
        }
        catch (EolentValidationException ex)
        {
            return new ImportRowResult(number, ImportOutcomes.Invalid, null, Paths(ex));
        }

        var key = CrmText.EmailKey(row.Email);
        if (key is not null)
        {
            if (open.TryGetValue(key, out var existing))
            {
                return new ImportRowResult(number, ImportOutcomes.Duplicate, existing, []);
            }

            if (!seen.Add(key))
            {
                return new ImportRowResult(number, ImportOutcomes.Duplicate, null, []);
            }
        }

        return new ImportRowResult(number, ImportOutcomes.Create, null, []);
    }

    private static NewLead ToLead(ImportRow row) => new(row.Name, row.Email, row.Phone, row.CompanyName, row.Country, row.Language, ImportSource, row.Note);

    private static IReadOnlyList<string> Paths(EolentValidationException ex) => [.. ex.Items.Select(static i => i.BodyPath ?? i.Code)];
}
