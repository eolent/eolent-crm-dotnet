using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;

namespace Eolent.Crm.Application;

/// <summary>A page of suppressions, newest first.</summary>
public sealed record SuppressionPage(IReadOnlyList<Suppression> Items, bool HasMore);

/// <summary>The persistence consent and suppression need.</summary>
public interface IConsentStore
{
    /// <summary>The consent records of an address, newest first.</summary>
    Task<IReadOnlyList<ConsentRecord>> GetConsentAsync(string addressKey, CancellationToken cancellationToken);

    /// <summary>The consent records of an address in force, tracked, for one purpose or all.</summary>
    Task<IReadOnlyList<ConsentRecord>> GetInForceAsync(string addressKey, string? purpose, CancellationToken cancellationToken);

    /// <summary>Whether a record in force exists for the address and purpose.</summary>
    Task<bool> HasInForceAsync(string addressKey, string purpose, CancellationToken cancellationToken);

    /// <summary>The suppression of an address, tracked, or null.</summary>
    Task<Suppression?> FindSuppressionAsync(string addressKey, CancellationToken cancellationToken);

    /// <summary>One tracked suppression, or null.</summary>
    Task<Suppression?> GetSuppressionAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>A page of suppressions, newest first, for one address or all.</summary>
    Task<SuppressionPage> ListSuppressionsAsync(string? addressKey, int limit, ActivityPosition? after, CancellationToken cancellationToken);

    /// <summary>Starts tracking a consent record.</summary>
    void Add(ConsentRecord record);

    /// <summary>Starts tracking a suppression.</summary>
    void Add(Suppression suppression);

    /// <summary>Removes a suppression.</summary>
    void Remove(Suppression suppression);
}

/// <summary>What a client sends to record consent (PRD C1).</summary>
/// <param name="Address">The e-mail address.</param>
/// <param name="Purpose">The purpose: lower case letters, digits and hyphens.</param>
/// <param name="Basis"><c>consent</c> (default), <c>legitimateInterest</c> or <c>contract</c>.</param>
/// <param name="GivenAt">When; now when empty.</param>
/// <param name="Source">Where from.</param>
public sealed record NewConsent(string? Address, string? Purpose, string? Basis = null, DateTimeOffset? GivenAt = null, string? Source = null);

/// <summary>What a message that is not one-to-one needs (PRD C3): a verdict with the reason it may not be sent.</summary>
/// <param name="Allowed">Whether it may be sent.</param>
/// <param name="Reason"><c>suppressed</c> or <c>noConsent</c> when it may not.</param>
public sealed record BulkVerdict(bool Allowed, string? Reason);

/// <summary>Consent, the suppression list and the unsubscribe link (PRD C1 to C4). Whether and for which messages the law requires this is confirmed with an attorney (C5).</summary>
public sealed partial class ConsentService(IConsentStore store, ICallerAccessor callers, IUnitOfWork unit, IAuditTrail audit, IIdGenerator ids, TimeProvider time, SuppressionHasher hasher)
{
    private const string Module = "crm";

    /// <summary>Checks a consent request the way <see cref="RecordAsync"/> does and writes nothing, so a caller can refuse a bad one before it does anything else.</summary>
    public static void Validate(NewConsent request) => Check(request);

    private static (string Key, string Purpose, string Basis, string? Source) Check(NewConsent request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var key = CheckAddress(request.Address);
        var purpose = CheckPurpose(request.Purpose);
        var basis = CrmText.Clean(request.Basis) ?? ConsentBases.Consent;
        var source = CrmText.Clean(request.Source);
        if (!ConsentBases.All.Contains(basis) || source?.Length > 100)
        {
            throw new EolentValidationException([ValidationItem.Invalid(ConsentBases.All.Contains(basis) ? "source" : "basis")]);
        }

        return (key, purpose, basis, source);
    }

    /// <summary>Records consent or another lawful basis for an address and purpose (PRD C1); a new record, never a change.</summary>
    public async Task<ConsentRecord> RecordAsync(NewConsent request, CancellationToken cancellationToken)
    {
        var (key, purpose, basis, source) = Check(request);
        var record = new ConsentRecord { Id = ids.NewId(), AddressKey = key, Purpose = purpose, Basis = basis, GivenAt = request.GivenAt ?? time.GetUtcNow(), Source = source };
        store.Add(record);
        audit.RecordAction(Module, "ConsentRecord", record.Id.ToString(), "record");
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return record;
    }

    /// <summary>Withdraws what is in force for an address, for one purpose or all (PRD C1); returns how many records were withdrawn.</summary>
    public async Task<int> WithdrawAsync(string? address, string? purpose, CancellationToken cancellationToken)
    {
        var key = CheckAddress(address);
        var wanted = CrmText.Clean(purpose) is null ? null : CheckPurpose(purpose);
        var count = await WithdrawCoreAsync(key, wanted, cancellationToken).ConfigureAwait(false);
        if (count > 0)
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return count;
    }

    /// <summary>The records of an address, newest first.</summary>
    public Task<IReadOnlyList<ConsentRecord>> ListAsync(string? address, CancellationToken cancellationToken) => store.GetConsentAsync(CheckAddress(address), cancellationToken);

    /// <summary>A page of suppressions.</summary>
    public Task<SuppressionPage> ListSuppressionsAsync(string? address, int limit, ActivityPosition? after, CancellationToken cancellationToken)
        => store.ListSuppressionsAsync(CrmText.Clean(address) is null ? null : CheckAddress(address), limit, after, cancellationToken);

    /// <summary>Adds an address to the suppression list (PRD C2), audited; an address already there keeps its first entry.</summary>
    public async Task<(Suppression Suppression, bool Created)> SuppressAsync(string? address, string? reason, CancellationToken cancellationToken)
    {
        var key = CheckAddress(address);
        var why = CrmText.Clean(reason) ?? SuppressionReasons.Manual;
        if (!SuppressionReasons.All.Contains(why))
        {
            throw new EolentValidationException([ValidationItem.Invalid("reason")]);
        }

        return await SuppressCoreAsync(key, why, callers.Current?.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes an address from the suppression list (PRD C2), audited.</summary>
    public async Task RemoveSuppressionAsync(Guid id, CancellationToken cancellationToken)
    {
        var suppression = await store.GetSuppressionAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        store.Remove(suppression);
        audit.RecordAction(Module, "Suppression", suppression.Id.ToString(), "remove");
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether the address is suppressed.</summary>
    public async Task<bool> IsSuppressedAsync(string address, CancellationToken cancellationToken)
        => CrmText.EmailKey(address) is { } key && await FindAnySuppressionAsync(key, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>Whether a message that is not one-to-one may be sent (PRD C3): the address is not suppressed and a record for the purpose exists that has not been withdrawn.</summary>
    public async Task<BulkVerdict> CanSendBulkAsync(string address, string purpose, CancellationToken cancellationToken)
    {
        var key = CrmText.EmailKey(address) ?? throw new EolentValidationException([ValidationItem.Invalid("address")]);
        if (await FindAnySuppressionAsync(key, cancellationToken).ConfigureAwait(false) is not null)
        {
            return new BulkVerdict(false, "suppressed");
        }

        return await store.HasInForceAsync(key, purpose, cancellationToken).ConfigureAwait(false) ? new BulkVerdict(true, null) : new BulkVerdict(false, "noConsent");
    }

    /// <summary>What the unsubscribe link does (PRD C4): the address is suppressed (<c>unsubscribed</c>) and every purpose it consented to is withdrawn, in one commit. A repeat changes nothing.</summary>
    public async Task UnsubscribeAsync(string addressKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(addressKey);
        await SuppressCoreAsync(addressKey, SuppressionReasons.Unsubscribed, null, cancellationToken, withdrawAll: true).ConfigureAwait(false);
    }

    private async Task<(Suppression Suppression, bool Created)> SuppressCoreAsync(string key, string reason, Guid? by, CancellationToken cancellationToken, bool withdrawAll = false)
    {
        var existing = await FindAnySuppressionAsync(key, cancellationToken).ConfigureAwait(false);
        var withdrawn = withdrawAll ? await WithdrawCoreAsync(key, null, cancellationToken).ConfigureAwait(false) : 0;
        if (existing is not null)
        {
            if (withdrawn > 0)
            {
                await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return (existing, false);
        }

        var suppression = new Suppression { Id = ids.NewId(), AddressKey = key, Reason = reason, AddedAt = time.GetUtcNow(), AddedBy = by };
        store.Add(suppression);
        audit.RecordAction(Module, "Suppression", suppression.Id.ToString(), "add");
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // Two requests added the same address: the one that lost answers with the one that won.
            return (await store.FindSuppressionAsync(key, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound(), false);
        }

        return (suppression, true);
    }

    /// <summary>The suppression of an address: the entry of the address itself or, after the lead it belonged to was erased (PRD D1), the entry that keeps only a keyed hash of it.</summary>
    private async Task<Suppression?> FindAnySuppressionAsync(string key, CancellationToken cancellationToken)
        => await store.FindSuppressionAsync(key, cancellationToken).ConfigureAwait(false)
            ?? await store.FindSuppressionAsync(await hasher.HashAsync(key, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    private async Task<int> WithdrawCoreAsync(string key, string? purpose, CancellationToken cancellationToken)
    {
        var records = await store.GetInForceAsync(key, purpose, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        foreach (var record in records)
        {
            record.WithdrawnAt = now;
            audit.RecordAction(Module, "ConsentRecord", record.Id.ToString(), "withdraw");
        }

        return records.Count;
    }

    private static string CheckAddress(string? address)
    {
        var key = CrmText.EmailKey(address);
        return key is null || key.Length > 320 || !CrmText.LooksLikeEmail(key) ? throw new EolentValidationException([ValidationItem.Invalid("address")]) : key;
    }

    /// <summary>Whether the text is a purpose name: lower case letters, digits and hyphens, at most 50.</summary>
    public static bool IsPurpose(string purpose) => PurposePattern().IsMatch(purpose);

    private static string CheckPurpose(string? purpose)
    {
        var clean = CrmText.Clean(purpose);
        return clean is null || !PurposePattern().IsMatch(clean) ? throw new EolentValidationException([ValidationItem.Invalid("purpose")]) : clean;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,49}$")]
    private static partial Regex PurposePattern();
}

/// <summary>The names of the settings of consent and erasure.</summary>
public static class CrmErasureSettings
{
    /// <summary>The key of the hash that keeps an erased address suppressed (PRD D1).</summary>
    public const string SuppressionHashKey = "Crm.Suppression.HashKey";
}

/// <summary>A keyed hash of a normalised address (PRD D1, D4). When a lead is erased its suppression keeps only this: the address is still refused, and nothing readable or linked to the lead remains. The key is the tenant's secret setting, never stored with the hash.</summary>
public sealed partial class SuppressionHasher(ISettings settings, ITenantContext tenants, Microsoft.Extensions.Logging.ILogger<SuppressionHasher> log)
{
    private const string Prefix = "h:";

    [Microsoft.Extensions.Logging.LoggerMessage(EventId = 1, Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "Crm.Suppression.HashKey is not set for tenant {TenantId}: an erased address is hashed with a key derived from the tenant, which does not protect it. Set the key before erasing.")]
    private static partial void NoKey(Microsoft.Extensions.Logging.ILogger log, Guid tenantId);

    /// <summary>Whether a suppression entry holds a hash and not an address.</summary>
    public static bool IsHash(string addressKey) => addressKey.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>The hash of a normalised address. The missing-key warning is for the caller that stores the hash (erasure); a lookup does not repeat it.</summary>
    public async Task<string> HashAsync(string addressKey, CancellationToken cancellationToken, bool warnWhenKeyMissing = false)
    {
        ArgumentNullException.ThrowIfNull(addressKey);
        var tenant = tenants.CurrentTenantId;
        var configured = await settings.GetAsync<string>(CrmErasureSettings.SuppressionHashKey, new SettingContext(tenant), cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(configured) && warnWhenKeyMissing)
        {
            // The derived key gives no protection against someone who has the table (PRD D4): a production host sets the key.
            NoKey(log, tenant ?? Guid.Empty);
        }

        var key = string.IsNullOrEmpty(configured)
            ? SHA256.HashData(Encoding.UTF8.GetBytes("eolent-crm-suppression:" + (tenant ?? Guid.Empty).ToString("N", System.Globalization.CultureInfo.InvariantCulture)))
            : Encoding.UTF8.GetBytes(configured);
        return Prefix + Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(addressKey))).ToLowerInvariant();
    }
}
