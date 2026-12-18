using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Persistence;

namespace Eolent.Crm.Application;

/// <summary>
/// Runs a use case that two requests may race on in a serialisable transaction and repeats it from the start when a unique index rejects the save (PRD X4): the repeat finds what the winner wrote, so its
/// own checks answer with the winner's record (the duplicate error names the winner's lead, the option defaults are not installed twice). A violation that survives the repeats is thrown to the caller.
/// </summary>
public static class CrmTransactions
{
    private const int Attempts = 3;

    /// <summary>Runs <paramref name="work"/> and repeats it after a unique violation, at most three times.</summary>
    public static async Task<T> RunAsync<T>(IUnitOfWork unit, Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unit);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await unit.ExecuteSerializableAsync(work, cancellationToken).ConfigureAwait(false);
            }
            catch (UniqueViolationException) when (attempt < Attempts)
            {
                // Run again with a clean change tracker: the winner's rows are there now.
            }
        }
    }
}
