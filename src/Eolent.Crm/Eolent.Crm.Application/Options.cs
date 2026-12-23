using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Contracts;
using Eolent.Crm.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.Crm.Application;

/// <summary>The persistence the option lists need.</summary>
public interface IOptionStore
{
    /// <summary>The values of one list, in order.</summary>
    Task<IReadOnlyList<OptionValue>> GetAsync(string kind, CancellationToken cancellationToken);

    /// <summary>One tracked value by id, or null.</summary>
    Task<OptionValue?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new value.</summary>
    void Add(OptionValue value);
}

/// <summary>What a client sends to add a value to a list (PRD OL1).</summary>
public sealed record CreateOption(string? Code, IReadOnlyDictionary<string, string>? Names, int? Position = null);

/// <summary>The lists a tenant keeps (PRD OL1): values with a code, names by culture, an order and an active flag. A tenant starts with the defaults, installed the first time a list is read.</summary>
public sealed class OptionService(IOptionStore store, IUnitOfWork unit, IAuditTrail audit, IIdGenerator ids, TimeProvider time)
{
    private const string Module = "crm";
    private const string Entity = "Option";

    /// <summary>The values of a list (the defaults are installed first when the tenant has none).</summary>
    public async Task<IReadOnlyList<OptionValue>> ListAsync(string kind, bool includeInactive, CancellationToken cancellationToken)
    {
        CheckKind(kind);
        var values = await CrmTransactions.RunAsync(unit, token => EnsureAsync(kind, token), cancellationToken).ConfigureAwait(false);
        return [.. values.Where(v => includeInactive || v.Active)];
    }

    /// <summary>Installs the defaults of a list when the tenant has none yet; a request that loaded a record first calls this before loading it, because a repeat after a race clears the change tracker.</summary>
    public async Task EnsureInstalledAsync(string kind, CancellationToken cancellationToken)
    {
        CheckKind(kind);
        await CrmTransactions.RunAsync(unit, token => EnsureAsync(kind, token), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds a value to a list.</summary>
    public Task<OptionValue> CreateAsync(string kind, CreateOption request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        CheckKind(kind);
        return CrmTransactions.RunAsync(unit, token => CreateCoreAsync(kind, request, token), cancellationToken);
    }

    private async Task<OptionValue> CreateCoreAsync(string kind, CreateOption request, CancellationToken cancellationToken)
    {
        var code = request.Code?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(code) || code.Length > 50 || !code.All(static c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
        {
            throw new EolentValidationException([ValidationItem.Invalid("code")]);
        }

        var existing = await EnsureAsync(kind, cancellationToken).ConfigureAwait(false);
        if (existing.Any(v => v.Code == code))
        {
            throw EolentException.Of(CrmErrors.OptionCodeTaken, 409, ("code", code));
        }

        var now = time.GetUtcNow();
        var value = new OptionValue
        {
            Id = ids.NewId(),
            Kind = kind,
            Code = code,
            Names = NamesJson(request.Names, code),
            Position = request.Position ?? (existing.Count == 0 ? 0 : existing.Max(static v => v.Position) + 1),
            Active = true,
            CreatedAt = now,
            UpdatedAt = now,
        };
        store.Add(value);
        audit.RecordAction(Module, Entity, value.Id.ToString(), "create");
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return value;
    }

    /// <summary>One value by id, or a not found error.</summary>
    public async Task<OptionValue> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await store.FindAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>Changes the names, the position or the active flag of a value (the code never changes). A value in use is deactivated, never removed.</summary>
    public async Task UpdateAsync(OptionValue value, IReadOnlyDictionary<string, string>? names, int? position, bool? active, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (names is not null)
        {
            // An empty object would replace every name with the code's title without the client meaning it: refuse it (send the names to keep, or leave the property out).
            if (names.Count == 0 || names.Values.All(string.IsNullOrWhiteSpace))
            {
                throw new EolentValidationException([ValidationItem.Invalid("names")]);
            }

            value.Names = NamesJson(names, value.Code);
        }

        if (position is { } p)
        {
            value.Position = p;
        }

        if (active is { } a)
        {
            value.Active = a;
        }

        value.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, Entity, value.Id.ToString(), "update");
        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Checks that the code is an active value of the list and returns it normalised; null stays null.</summary>
    public async Task<string?> RequireActiveAsync(string kind, string? code, string path, CancellationToken cancellationToken)
    {
        if (code is null)
        {
            return null;
        }

        var values = await EnsureAsync(kind, cancellationToken).ConfigureAwait(false);
        var found = values.FirstOrDefault(v => v.Active && string.Equals(v.Code, code.Trim(), StringComparison.OrdinalIgnoreCase));
        return found?.Code ?? throw new EolentValidationException([new ValidationItem(CrmErrors.OptionUnknown, path, null, new Dictionary<string, object?> { ["kind"] = kind })]);
    }

    /// <summary>
    /// The code a record gets when the client names none (PRD OL1): <c>other</c> when the tenant still has it active, otherwise the first active value of the list; a list with no active value is refused with
    /// <see cref="CrmErrors.OptionUnknown"/>, because a record cannot get a value that is off.
    /// </summary>
    public async Task<string> DefaultCodeAsync(string kind, string path, CancellationToken cancellationToken)
    {
        var values = await EnsureAsync(kind, cancellationToken).ConfigureAwait(false);
        var active = values.Where(static v => v.Active).ToList();
        return (active.FirstOrDefault(static v => v.Code == "other") ?? active.FirstOrDefault())?.Code
            ?? throw new EolentValidationException([new ValidationItem(CrmErrors.OptionUnknown, path, null, new Dictionary<string, object?> { ["kind"] = kind })]);
    }

    /// <summary>A named source must be an active value of the lead-source list; none named is the default of the list.</summary>
    public async Task<string> ResolveSourceAsync(string? code, CancellationToken cancellationToken)
        => code is null
            ? await DefaultCodeAsync(OptionKinds.LeadSource, "source", cancellationToken).ConfigureAwait(false)
            : await RequireActiveAsync(OptionKinds.LeadSource, code, "source", cancellationToken).ConfigureAwait(false) ?? "other";

    /// <summary>The names of a value as the API shows them.</summary>
    public static IReadOnlyDictionary<string, string> NamesOf(OptionValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(value.Names) ?? [];
    }

    private static void CheckKind(string kind)
    {
        if (!OptionKinds.All.Contains(kind))
        {
            throw EolentException.NotFound();
        }
    }

    private static string NamesJson(IReadOnlyDictionary<string, string>? names, string code)
    {
        var clean = (names ?? new Dictionary<string, string>()).Where(static n => !string.IsNullOrWhiteSpace(n.Value)).ToDictionary(static n => n.Key, static n => n.Value.Trim().Length > 100 ? n.Value.Trim()[..100] : n.Value.Trim());
        if (clean.Count == 0)
        {
            clean["en"] = Titled(code);
        }

        return JsonSerializer.Serialize(clean);
    }

    private static string Titled(string code) => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(code.Replace('-', ' '));

    // The tenant's list, with the defaults installed the first time (committed with the use case that asked).
    private async Task<IReadOnlyList<OptionValue>> EnsureAsync(string kind, CancellationToken cancellationToken)
    {
        var values = await store.GetAsync(kind, cancellationToken).ConfigureAwait(false);
        if (values.Count > 0)
        {
            return values;
        }

        var now = time.GetUtcNow();
        var created = new List<OptionValue>();
        var position = 0;
        foreach (var code in OptionKinds.Defaults(kind))
        {
            var value = new OptionValue { Id = ids.NewId(), Kind = kind, Code = code, Names = NamesJson(null, code), Position = position++, CreatedAt = now, UpdatedAt = now };
            store.Add(value);
            created.Add(value);
        }

        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return created;
    }
}
