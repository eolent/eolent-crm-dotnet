using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Domain;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Microsoft.Extensions.Logging;

namespace Eolent.Crm.Application;

/// <summary>The persistence the rules need.</summary>
public interface IRuleStore
{
    /// <summary>The rules by order and name, tracked; only the enabled ones when asked.</summary>
    Task<IReadOnlyList<Rule>> GetRulesAsync(bool enabledOnly, CancellationToken cancellationToken);

    /// <summary>One tracked rule, or null.</summary>
    Task<Rule?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Whether another rule has this name.</summary>
    Task<bool> NameTakenAsync(string name, Guid? except, CancellationToken cancellationToken);

    /// <summary>How many rules the tenant has.</summary>
    Task<int> CountRulesAsync(CancellationToken cancellationToken);

    /// <summary>Whether the rule fired for the trigger and target.</summary>
    Task<bool> FiringExistsAsync(Guid ruleId, string triggerKey, string targetKey, CancellationToken cancellationToken);

    /// <summary>Whether the rule has already scored for the trigger and target.</summary>
    Task<bool> EntryExistsAsync(Guid ruleId, string triggerKey, string targetKey, CancellationToken cancellationToken);

    /// <summary>The score entries of a target, newest first.</summary>
    Task<IReadOnlyList<ScoreEntry>> GetEntriesAsync(string targetKey, CancellationToken cancellationToken);

    /// <summary>The sum of the entries of a target that have not expired at <paramref name="now"/>.</summary>
    Task<int> SumLiveAsync(string targetKey, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The tracked entries of a lead that expired and are not yet accounted for in its score.</summary>
    Task<IReadOnlyList<ScoreEntry>> GetUnappliedExpiredAsync(Guid leadId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The leads with an entry that expired and is not yet accounted for in the score, the longest waiting first, at most <paramref name="max"/>.</summary>
    Task<IReadOnlyList<Guid>> GetLeadsWithExpiredEntriesAsync(DateTimeOffset now, int max, CancellationToken cancellationToken);

    /// <summary>The turns of a round-robin pool, tracked.</summary>
    Task<IReadOnlyList<AssignmentTurn>> GetTurnsAsync(string poolKey, CancellationToken cancellationToken);

    /// <summary>Whether a nurture step exists for the rule and recipient.</summary>
    Task<bool> NurtureStepExistsAsync(Guid ruleId, string targetKey, CancellationToken cancellationToken);

    /// <summary>One nurture step, tracked, or null.</summary>
    Task<NurtureStep?> FindNurtureStepAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The pending nurture steps that are due at <paramref name="now"/>, oldest first, at most <paramref name="max"/>; not tracked.</summary>
    Task<IReadOnlyList<NurtureStep>> GetDueNurtureAsync(DateTimeOffset now, int max, CancellationToken cancellationToken);

    /// <summary>Starts tracking a nurture step.</summary>
    void Add(NurtureStep nurtureStep);

    /// <summary>Starts tracking a rule.</summary>
    void Add(Rule rule);

    /// <summary>Starts tracking a firing.</summary>
    void Add(RuleFiring firing);

    /// <summary>Starts tracking a score entry.</summary>
    void Add(ScoreEntry entry);

    /// <summary>Starts tracking a turn.</summary>
    void Add(AssignmentTurn turn);
}

/// <summary>
/// The one round-robin engine (PRD RL4, K1): the rules of the CRM and the modules that call <c>NextAssignee</c> use it. A pool names its people at every call; the one assigned longest ago is next
/// and a person never assigned comes first (ties by id). The turn is written to the caller's unit of work and committed with it, so a rolled-back change assigns nobody; two callers that take a turn
/// at once can pick the same person, and the one that saves second repeats (a person's first turn is a unique row).
/// </summary>
public sealed class RoundRobin(IRuleStore store, IIdGenerator ids, TimeProvider time)
{
    // Turns added in this unit of work and not saved yet: the store does not return them, and a second turn in the same unit must see them or it would add a second row for the same person.
    private readonly List<AssignmentTurn> _added = [];

    /// <summary>The next person of <paramref name="poolKey"/> among <paramref name="candidates"/>, or null when there is none; records the turn without saving.</summary>
    public async Task<Guid?> NextAsync(string poolKey, IReadOnlyCollection<Guid> candidates, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(poolKey);
        ArgumentNullException.ThrowIfNull(candidates);
        var people = candidates.Where(static c => c != Guid.Empty).Distinct().ToList();
        if (people.Count == 0)
        {
            return null;
        }

        var turns = (await store.GetTurnsAsync(poolKey, cancellationToken).ConfigureAwait(false)).ToList();
        turns.AddRange(_added.Where(a => a.PoolKey == poolKey && !turns.Any(t => t.UserId == a.UserId)));
        var byUser = turns.ToDictionary(static t => t.UserId);
        var next = people.OrderBy(p => byUser.TryGetValue(p, out var t) ? t.AssignedAt : DateTimeOffset.MinValue).ThenBy(static p => p).First();

        // Strictly later than every turn of the pool, so two turns in one clock tick still take different people.
        var now = time.GetUtcNow();
        var latest = turns.Count == 0 ? DateTimeOffset.MinValue : turns.Max(static t => t.AssignedAt);
        var stamp = now > latest ? now : latest.AddTicks(1);
        if (byUser.TryGetValue(next, out var turn))
        {
            turn.AssignedAt = stamp;
        }
        else
        {
            var added = new AssignmentTurn { Id = ids.NewId(), PoolKey = poolKey, UserId = next, AssignedAt = stamp };
            _added.Add(added);
            store.Add(added);
        }

        return next;
    }
}

/// <summary>The condition of a rule (PRD RL1): what it reacts to and what must hold.</summary>
/// <param name="Trigger">See <see cref="RuleTriggers"/>.</param>
/// <param name="SignalKind">For a signal trigger: only a signal of this kind.</param>
/// <param name="ToStatus">For a status trigger: only a move to this status.</param>
/// <param name="Field">A field of the lead that must hold a value (see <see cref="RuleSpecs.Fields"/>).</param>
/// <param name="EqualTo">The field equals this text (ignoring case).</param>
/// <param name="In">The field equals one of these (ignoring case).</param>
/// <param name="HasValue">The field is set (true) or empty (false).</param>
public sealed record RuleCondition(string Trigger, string? SignalKind = null, string? ToStatus = null, string? Field = null, string? EqualTo = null, IReadOnlyList<string>? In = null, bool? HasValue = null);

/// <summary>Reads, validates and applies the JSON of rules (PRD RL1 to RL5).</summary>
public static class RuleSpecs
{
    /// <summary>The lead fields a condition or an assignment may look at.</summary>
    public static readonly string[] Fields = ["name", "email", "phone", "companyName", "country", "language", "source", "status", "note"];

    private static readonly string[] ConditionNames = ["trigger", "signalKind", "toStatus", "field", "equals", "in", "hasValue"];
    private static readonly string[] AssignFields = ["country", "language", "source", "companyName"];
    private static readonly string[] StageTargets = [LeadStatuses.New, LeadStatuses.Working, LeadStatuses.Nurture, LeadStatuses.Qualified];

    /// <summary>The order of the statuses a stage rule moves along; a stage rule does not move backward in it unless it says so (PRD RL5).</summary>
    public static int StageIndex(string status) => Array.IndexOf(StageTargets, status);

    /// <summary>The value of a lead field by name; null when empty. Throws for a name that is not a field.</summary>
    public static string? FieldValue(Lead lead, string field) => field switch
    {
        "name" => lead.Name,
        "email" => lead.Email,
        "phone" => lead.Phone,
        "companyName" => lead.Company,
        "country" => lead.Country,
        "language" => lead.Language,
        "source" => lead.Source,
        "status" => lead.Status,
        "note" => lead.Note,
        _ => throw new FormatException("Unknown field " + field),
    };

    /// <summary>Parses a condition; throws <see cref="FormatException"/> when it is not one.</summary>
    public static RuleCondition ParseCondition(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("condition is not an object");
        }

        foreach (var property in root.EnumerateObject())
        {
            if (!ConditionNames.Contains(property.Name))
            {
                throw new FormatException("Unknown condition property " + property.Name);
            }
        }

        string? Text(string name) => root.TryGetProperty(name, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() : throw new FormatException(name + " is not text")) : null;
        var trigger = Text("trigger") ?? throw new FormatException("trigger is required");
        if (!RuleTriggers.All.Contains(trigger))
        {
            throw new FormatException("Unknown trigger " + trigger);
        }

        var field = Text("field");
        if (field is not null && !Fields.Contains(field))
        {
            throw new FormatException("Unknown field " + field);
        }

        IReadOnlyList<string>? list = null;
        if (root.TryGetProperty("in", out var inValue))
        {
            list = inValue.ValueKind == JsonValueKind.Array && inValue.GetArrayLength() is > 0 and <= 50 && inValue.EnumerateArray().All(static e => e.ValueKind == JsonValueKind.String)
                ? [.. inValue.EnumerateArray().Select(static e => e.GetString()!)] : throw new FormatException("in is not a list of text");
        }

        bool? hasValue = root.TryGetProperty("hasValue", out var hv) ? (hv.ValueKind is JsonValueKind.True or JsonValueKind.False ? hv.GetBoolean() : throw new FormatException("hasValue is not a boolean")) : null;
        var equals = Text("equals");
        if (field is null != (equals is null && list is null && hasValue is null))
        {
            throw new FormatException("field needs one of equals, in or hasValue, and they need a field");
        }

        if ((equals is null ? 0 : 1) + (list is null ? 0 : 1) + (hasValue is null ? 0 : 1) > 1)
        {
            throw new FormatException("only one of equals, in and hasValue");
        }

        var signalKind = Text("signalKind");
        var toStatus = Text("toStatus");
        if ((signalKind is not null && trigger != RuleTriggers.Signal) || (toStatus is not null && trigger != RuleTriggers.StatusChanged))
        {
            throw new FormatException("signalKind belongs to the signal trigger and toStatus to the statusChanged trigger");
        }

        return new RuleCondition(trigger, signalKind, toStatus, field, equals, list, hasValue);
    }

    /// <summary>Whether a condition holds for a trigger and, when the trigger is about a lead, that lead.</summary>
    public static bool Holds(RuleCondition condition, RuleTrigger trigger, Lead? lead)
    {
        if (condition.Trigger != trigger.Kind)
        {
            return false;
        }

        if (condition.SignalKind is not null && !string.Equals(condition.SignalKind, trigger.SignalKind, StringComparison.Ordinal))
        {
            return false;
        }

        if (condition.ToStatus is not null && !string.Equals(condition.ToStatus, trigger.ToStatus, StringComparison.Ordinal))
        {
            return false;
        }

        if (condition.Field is null)
        {
            return true;
        }

        if (lead is null)
        {
            return false;
        }

        var value = FieldValue(lead, condition.Field);
        return condition.HasValue is { } has
            ? has == (value is not null)
            : condition.EqualTo is { } equal
                ? string.Equals(value, equal, StringComparison.OrdinalIgnoreCase)
                : value is not null && condition.In!.Any(i => string.Equals(value, i, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Validates an action for a kind; throws <see cref="FormatException"/> when it is not valid.</summary>
    public static void CheckAction(string kind, string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("action is not an object");
        }

        void Only(params string[] names)
        {
            foreach (var property in root.EnumerateObject())
            {
                if (!names.Contains(property.Name))
                {
                    throw new FormatException("Unknown action property " + property.Name);
                }
            }
        }

        switch (kind)
        {
            case RuleKinds.Score:
                Only("points", "decayDays");
                var points = root.TryGetProperty("points", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) && n != 0 && Math.Abs(n) <= 1000 ? n : throw new FormatException("points is a whole number from -1000 to 1000, not 0");
                _ = points;
                if (root.TryGetProperty("decayDays", out var d) && !(d.ValueKind == JsonValueKind.Number && d.TryGetInt32(out var days) && days is >= 1 and <= 3650))
                {
                    throw new FormatException("decayDays is 1 to 3650");
                }

                break;
            case RuleKinds.Assign:
                Only("mode", "userId", "role", "field", "map");
                switch (Str(root, "mode"))
                {
                    case "fixed":
                        _ = Guid.TryParse(Str(root, "userId"), out var user) && user != Guid.Empty ? user : throw new FormatException("userId is an id");
                        break;
                    case "roundRobin":
                        _ = Str(root, "role") is { Length: > 0 and <= 100 } ? 0 : throw new FormatException("role is required");
                        break;
                    case "byField":
                        _ = Str(root, "field") is { } f && AssignFields.Contains(f) ? 0 : throw new FormatException("field is one of " + string.Join(", ", AssignFields));
                        var map = root.TryGetProperty("map", out var m) && m.ValueKind == JsonValueKind.Object && m.EnumerateObject().Any() && m.EnumerateObject().Count() <= 50
                            && m.EnumerateObject().All(static e => e.Value.ValueKind == JsonValueKind.String && Guid.TryParse(e.Value.GetString(), out var g) && g != Guid.Empty);
                        _ = map ? 0 : throw new FormatException("map is value to user id");
                        break;
                    default:
                        throw new FormatException("mode is fixed, roundRobin or byField");
                }

                break;
            case RuleKinds.Stage:
                Only("toStatus", "allowBackward");
                _ = Str(root, "toStatus") is { } to && StageTargets.Contains(to) ? 0 : throw new FormatException("toStatus is one of " + string.Join(", ", StageTargets));
                if (root.TryGetProperty("allowBackward", out var back) && back.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new FormatException("allowBackward is a boolean");
                }

                break;
            case RuleKinds.Nurture:
                Only("templateId", "purpose", "delayDays");
                _ = Guid.TryParse(Str(root, "templateId"), out var template) && template != Guid.Empty ? template : throw new FormatException("templateId is an id");
                _ = Str(root, "purpose") is { } purpose && ConsentService.IsPurpose(purpose) ? 0 : throw new FormatException("purpose is lower case letters, digits and hyphens");
                if (root.TryGetProperty("delayDays", out var delay) && !(delay.ValueKind == JsonValueKind.Number && delay.TryGetInt32(out var wait) && wait is >= 0 and <= 365))
                {
                    throw new FormatException("delayDays is 0 to 365");
                }

                break;
            default:
                throw new FormatException("This kind of rule is not available");
        }
    }

    /// <summary>A text property of an object, or null.</summary>
    public static string? Str(JsonElement root, string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>What fired the rules (PRD RL2).</summary>
/// <param name="Kind">See <see cref="RuleTriggers"/>.</param>
/// <param name="TriggerKey">The unique name of this trigger, such as <c>signal:&lt;id&gt;</c>.</param>
/// <param name="LeadId">The lead, or null for a signal about a party.</param>
/// <param name="PartyKind"><c>person</c> or <c>company</c> for a party.</param>
/// <param name="PartyId">The party.</param>
/// <param name="SignalKind">The kind of the signal.</param>
/// <param name="SignalId">The signal.</param>
/// <param name="ToStatus">The status a lead moved to.</param>
/// <param name="Depth">How many rules led here: 0 for the original event.</param>
public sealed record RuleTrigger(string Kind, string TriggerKey, Guid? LeadId, string? PartyKind = null, Guid? PartyId = null, string? SignalKind = null, Guid? SignalId = null, string? ToStatus = null, int Depth = 0)
{
    /// <summary>The target as on <see cref="ScoreEntry.TargetKey"/>.</summary>
    public string TargetKey => LeadId is { } lead ? RecordKinds.Key(RecordKinds.Lead, lead, null, null, null) : RecordKinds.Key(PartyKind!, PartyId, null, null, null);
}

/// <summary>What a scorer is given (PRD RL3).</summary>
/// <param name="Trigger">What fired.</param>
/// <param name="Lead">The lead, or null for a party.</param>
/// <param name="Rules">The enabled <c>score</c> rules in order.</param>
public sealed record ScoringContext(RuleTrigger Trigger, Lead? Lead, IReadOnlyList<Rule> Rules);

/// <summary>Points to add: the rule they belong to (an existing score rule, for the explanation), the points and an optional decay.</summary>
/// <param name="RuleId">The rule.</param>
/// <param name="Points">The points, positive or negative.</param>
/// <param name="DecayDays">After this many days the points stop counting, or null.</param>
public sealed record ScoreAward(Guid RuleId, int Points, int? DecayDays = null);

/// <summary>The extension point that decides the points for a trigger (PRD RL3, K2). The built-in one applies the tenant's <c>score</c> rules; a module replaces it by registering its own.</summary>
public interface ILeadScorer
{
    /// <summary>The awards for the trigger; each is stored once per rule, trigger and target.</summary>
    Task<IReadOnlyList<ScoreAward>> ScoreAsync(ScoringContext context, CancellationToken cancellationToken);
}

/// <summary>The built-in scorer: every enabled <c>score</c> rule whose condition holds adds its points.</summary>
public sealed class RuleScorer : ILeadScorer
{
    /// <inheritdoc />
    public Task<IReadOnlyList<ScoreAward>> ScoreAsync(ScoringContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var awards = new List<ScoreAward>();
        foreach (var rule in context.Rules)
        {
            if (!RuleSpecs.Holds(RuleSpecs.ParseCondition(rule.Condition), context.Trigger, context.Lead))
            {
                continue;
            }

            using var action = JsonDocument.Parse(rule.Action);
            var root = action.RootElement;
            awards.Add(new ScoreAward(rule.Id, root.GetProperty("points").GetInt32(), root.TryGetProperty("decayDays", out var days) ? days.GetInt32() : null));
        }

        return Task.FromResult<IReadOnlyList<ScoreAward>>(awards);
    }
}

/// <summary>The extension point that picks the owner of a lead that has none (PRD RL4, K2). A module registers one to decide instead of the tenant's <c>assign</c> rules: the first that answers an owner wins.</summary>
public interface IAssignmentRule
{
    /// <summary>The active user who should own the lead, or null to leave the decision to the next.</summary>
    Task<Guid?> ChooseOwnerAsync(Lead lead, CancellationToken cancellationToken);
}

/// <summary>What a client sends to create a rule (PRD RL1).</summary>
/// <param name="Kind"><c>score</c>, <c>assign</c> or <c>stage</c> (<c>nurture</c> follows with consent).</param>
/// <param name="Name">The name, unique in the tenant.</param>
/// <param name="SortOrder">The order of evaluation.</param>
/// <param name="Enabled">Whether it runs; on by default.</param>
/// <param name="Condition">The condition.</param>
/// <param name="Action">The action.</param>
public sealed record NewRule(string? Kind, string? Name, int? SortOrder = null, bool? Enabled = null, JsonElement? Condition = null, JsonElement? Action = null);

/// <summary>What a client sends to change a rule: every property is optional; the kind never changes.</summary>
/// <param name="Name">The name.</param>
/// <param name="SortOrder">The order.</param>
/// <param name="Enabled">The switch.</param>
/// <param name="Condition">The condition.</param>
/// <param name="Action">The action.</param>
public sealed record UpdateRule(string? Name = null, int? SortOrder = null, bool? Enabled = null, JsonElement? Condition = null, JsonElement? Action = null);

/// <summary>Keeps the rules (PRD RL1): created, changed and switched by an administrator, every change audited.</summary>
public sealed class RuleService(IRuleStore store, OptionService options, IUnitOfWork unit, IAuditTrail audit, IIdGenerator ids, TimeProvider time)
{
    private const int MaxRules = 200;
    private const string Module = "crm";
    private const string Entity = "Rule";

    /// <summary>The rules in order.</summary>
    public async Task<IReadOnlyList<Rule>> ListAsync(CancellationToken cancellationToken) => await store.GetRulesAsync(false, cancellationToken).ConfigureAwait(false);

    /// <summary>One rule, or a not found error.</summary>
    public async Task<Rule> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await store.FindAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>Creates a rule and commits.</summary>
    public async Task<Rule> CreateAsync(NewRule request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var kind = CrmText.Clean(request.Kind);
        if (kind is null || !RuleKinds.All.Contains(kind))
        {
            throw new EolentValidationException([ValidationItem.Invalid("kind")]);
        }

        var name = CheckName(request.Name);
        if (await store.NameTakenAsync(name, null, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Of(CrmErrors.RuleNameTaken, 409);
        }

        if (await store.CountRulesAsync(cancellationToken).ConfigureAwait(false) >= MaxRules)
        {
            throw new EolentValidationException([ValidationItem.Invalid("kind")]);
        }

        var condition = Raw(request.Condition, "condition");
        var action = Raw(request.Action, "action");
        await CheckAsync(kind, condition, action, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var rule = new Rule { Id = ids.NewId(), Kind = kind, Name = name, SortOrder = request.SortOrder ?? 0, Enabled = request.Enabled ?? true, Condition = condition, Action = action, CreatedAt = now, UpdatedAt = now };
        store.Add(rule);
        audit.RecordAction(Module, Entity, rule.Id.ToString(), "create");
        await CommitNameAwareAsync(cancellationToken).ConfigureAwait(false);
        return rule;
    }

    /// <summary>Changes a rule and commits; switching it on clears the reason a failing rule was switched off for.</summary>
    public async Task UpdateAsync(Rule rule, UpdateRule request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(request);
        var name = request.Name is null ? rule.Name : CheckName(request.Name);
        if (name != rule.Name && await store.NameTakenAsync(name, rule.Id, cancellationToken).ConfigureAwait(false))
        {
            throw EolentException.Of(CrmErrors.RuleNameTaken, 409);
        }

        var condition = request.Condition is null ? rule.Condition : Raw(request.Condition, "condition");
        var action = request.Action is null ? rule.Action : Raw(request.Action, "action");
        await CheckAsync(rule.Kind, condition, action, cancellationToken).ConfigureAwait(false);
        var switched = request.Enabled is { } enabled && enabled != rule.Enabled;
        rule.Name = name;
        rule.SortOrder = request.SortOrder ?? rule.SortOrder;
        rule.Condition = condition;
        rule.Action = action;
        if (request.Enabled is { } on)
        {
            rule.Enabled = on;
            if (on)
            {
                rule.DisabledReason = null;
            }
        }

        rule.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, Entity, rule.Id.ToString(), switched ? (rule.Enabled ? "enable" : "disable") : "update");
        await CommitNameAwareAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task CommitNameAwareAsync(CancellationToken cancellationToken)
    {
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            throw EolentException.Of(CrmErrors.RuleNameTaken, 409);
        }
    }

    private static string CheckName(string? name)
    {
        var clean = CrmText.Clean(name);
        return clean is null || clean.Length > 100 ? throw new EolentValidationException([ValidationItem.Invalid("name")]) : clean;
    }

    private static string Raw(JsonElement? value, string path)
    {
        if (value is not { ValueKind: JsonValueKind.Object } element)
        {
            throw new EolentValidationException([ValidationItem.Invalid(path)]);
        }

        var text = element.GetRawText();
        return text.Length > 2000 ? throw new EolentValidationException([ValidationItem.Invalid(path)]) : text;
    }

    private async Task CheckAsync(string kind, string condition, string action, CancellationToken cancellationToken)
    {
        RuleCondition parsed;
        try
        {
            parsed = RuleSpecs.ParseCondition(condition);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new EolentValidationException([ValidationItem.Invalid("condition")]);
        }

        try
        {
            RuleSpecs.CheckAction(kind, action);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new EolentValidationException([ValidationItem.Invalid("action")]);
        }

        if (parsed.SignalKind is { } signalKind)
        {
            await options.EnsureInstalledAsync(OptionKinds.SignalKind, cancellationToken).ConfigureAwait(false);
            _ = await options.RequireActiveAsync(OptionKinds.SignalKind, signalKind, "condition.signalKind", cancellationToken).ConfigureAwait(false);
        }

        if (parsed.ToStatus is { } status && !LeadStatuses.Settable.Contains(status) && status != LeadStatuses.Converted)
        {
            throw new EolentValidationException([ValidationItem.Invalid("condition.toStatus")]);
        }
    }
}

/// <summary>Runs the rules for a trigger (PRD RL2 to RL5, RL7). It never throws: a rule that cannot be evaluated is switched off and audited, and the event that fired it is never stopped.</summary>
public sealed class RuleEngine(
    IRuleStore store,
    ILeadStore leads,
    ILeadScorer scorer,
    IEnumerable<IAssignmentRule> assigners,
    IPrincipalDirectory directory,
    RoundRobin roundRobin,
    IUnitOfWork unit,
    IOutbox outbox,
    IAuditTrail audit,
    IIdGenerator ids,
    TimeProvider time,
    ILogger<RuleEngine> log)
{
    /// <summary>How many rules may lead to one another (PRD RL2).</summary>
    public const int MaxDepth = 3;

    private static readonly Action<ILogger, string, Exception?> Failed = LoggerMessage.Define<string>(LogLevel.Warning, new EventId(1, "RulesFailed"), "The rules for trigger {Trigger} failed and were skipped.");

    /// <summary>Runs the enabled rules for the trigger and anything they set off, and commits once.</summary>
    public async Task RunAsync(RuleTrigger root, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        try
        {
            // Serialisable, and repeated from a clean tracker when a unique index rejects the save: two leads that race for the first round-robin cursor both end up with an owner.
            await CrmTransactions.RunAsync(unit, token => RunCoreAsync(root, token), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Failed(log, root.Kind, ex);
        }
    }

    private async Task<int> RunCoreAsync(RuleTrigger root, CancellationToken cancellationToken)
    {
        {
            var rules = await store.GetRulesAsync(true, cancellationToken).ConfigureAwait(false);
            if (rules.Count == 0 && !assigners.Any())
            {
                return 0;
            }

            var queue = new Queue<RuleTrigger>();
            queue.Enqueue(root);

            // RL7: every enabled rule is read once before any is used, so a rule that cannot be read is switched off by the first event that reaches the engine, whatever else matched.
            var dirty = false;
            foreach (var rule in rules.ToList())
            {
                if (!Evaluable(rule))
                {
                    dirty = true;
                }
            }

            while (queue.TryDequeue(out var trigger))
            {
                if (trigger.Depth > MaxDepth)
                {
                    audit.RecordAction("crm", "Rule", trigger.TriggerKey, "chain-stopped");
                    dirty = true;
                    continue;
                }

                dirty |= await RunOneAsync(rules, trigger, queue, cancellationToken).ConfigureAwait(false);
            }

            if (dirty)
            {
                await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return 0;
        }
    }

    private async Task<bool> RunOneAsync(IReadOnlyList<Rule> rules, RuleTrigger trigger, Queue<RuleTrigger> queue, CancellationToken cancellationToken)
    {
        var lead = trigger.LeadId is { } leadId ? await leads.GetAsync(leadId, cancellationToken).ConfigureAwait(false) : null;
        var target = trigger.TargetKey;
        var dirty = false;
        var now = time.GetUtcNow();

        // Scoring (RL3): the scorer decides; each award is stored once per rule, trigger and target.
        var scoreRules = new List<Rule>();
        foreach (var rule in rules.Where(static r => r.Enabled && r.Kind == RuleKinds.Score))
        {
            if (!Evaluable(rule))
            {
                dirty = true;
                continue;
            }

            scoreRules.Add(rule);
        }

        var pending = 0;
        foreach (var award in await scorer.ScoreAsync(new ScoringContext(trigger, lead, scoreRules), cancellationToken).ConfigureAwait(false))
        {
            if (await store.EntryExistsAsync(award.RuleId, trigger.TriggerKey, target, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var expires = award.DecayDays is { } days ? now.AddDays(days) : (DateTimeOffset?)null;
            store.Add(new ScoreEntry { Id = ids.NewId(), TargetKey = target, LeadId = trigger.LeadId, RuleId = award.RuleId, Points = award.Points, TriggerKey = trigger.TriggerKey, CreatedAt = now, ExpiresAt = expires });
            pending += expires is null || expires > now ? award.Points : 0;
            dirty = true;
        }

        if (pending != 0 && lead is not null)
        {
            // The tracked lead already holds the total, including awards of earlier steps of this run that are not saved yet; the new live points are added to it.
            lead.Score += pending;
        }

        // Nurture (RL6): a step is set up once per rule and recipient; it is sent later, under the conditions of C3.
        foreach (var rule in rules.Where(static r => r.Enabled && r.Kind == RuleKinds.Nurture))
        {
            if (!Evaluable(rule))
            {
                dirty = true;
                continue;
            }

            var recipient = lead is not null ? (Kind: RecordKinds.Lead, Id: lead.Id) : trigger.PartyKind == RecordKinds.Person && trigger.PartyId is { } person ? (Kind: RecordKinds.Person, Id: person) : default;
            if (recipient.Id == Guid.Empty || !RuleSpecs.Holds(RuleSpecs.ParseCondition(rule.Condition), trigger, lead))
            {
                continue;
            }

            var recipientKey = RecordKinds.Key(recipient.Kind, recipient.Id, null, null, null);
            if (await store.NurtureStepExistsAsync(rule.Id, recipientKey, cancellationToken).ConfigureAwait(false) || await store.FiringExistsAsync(rule.Id, trigger.TriggerKey, recipientKey, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            using var action = JsonDocument.Parse(rule.Action);
            var delay = action.RootElement.TryGetProperty("delayDays", out var d) ? d.GetInt32() : 0;
            store.Add(new RuleFiring { Id = ids.NewId(), RuleId = rule.Id, TriggerKey = trigger.TriggerKey, TargetKey = recipientKey, FiredAt = now });
            store.Add(new NurtureStep { Id = ids.NewId(), RuleId = rule.Id, TargetKey = recipientKey, LeadId = recipient.Kind == RecordKinds.Lead ? recipient.Id : null, PersonId = recipient.Kind == RecordKinds.Person ? recipient.Id : null, TriggerKey = trigger.TriggerKey, DueAt = now.AddDays(delay), CreatedAt = now });
            dirty = true;
        }

        if (lead is null)
        {
            return dirty;
        }

        // Assignment (RL4): only a lead without an owner; extension points first, then the first rule that applies.
        if (lead.OwnerId is null && !LeadStatuses.IsFinal(lead.Status))
        {
            dirty |= await AssignAsync(rules, trigger, lead, now, cancellationToken).ConfigureAwait(false);
        }

        // Stage rules (RL5).
        foreach (var rule in rules.Where(static r => r.Enabled && r.Kind == RuleKinds.Stage))
        {
            if (!Evaluable(rule))
            {
                dirty = true;
                continue;
            }

            if (!RuleSpecs.Holds(RuleSpecs.ParseCondition(rule.Condition), trigger, lead) || await store.FiringExistsAsync(rule.Id, trigger.TriggerKey, target, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            store.Add(new RuleFiring { Id = ids.NewId(), RuleId = rule.Id, TriggerKey = trigger.TriggerKey, TargetKey = target, FiredAt = now });
            dirty = true;
            if (await MoveStageAsync(rule, trigger, lead, now, queue, cancellationToken).ConfigureAwait(false))
            {
                // One change per trigger: the lead has moved, later stage rules would answer a status it no longer has.
                break;
            }
        }

        return dirty;
    }

    // A rule whose JSON cannot be read is switched off with its reason and audited (RL7); the event goes on.
    private bool Evaluable(Rule rule)
    {
        try
        {
            _ = RuleSpecs.ParseCondition(rule.Condition);
            RuleSpecs.CheckAction(rule.Kind, rule.Action);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or KeyNotFoundException)
        {
            rule.Enabled = false;
            rule.DisabledReason = "The rule could not be evaluated: " + ex.Message;
            rule.DisabledReason = rule.DisabledReason.Length > 200 ? rule.DisabledReason[..200] : rule.DisabledReason;
            rule.UpdatedAt = time.GetUtcNow();
            audit.RecordAction("crm", "Rule", rule.Id.ToString(), "disable-invalid");
            return false;
        }
    }

    private async Task<bool> AssignAsync(IReadOnlyList<Rule> rules, RuleTrigger trigger, Lead lead, DateTimeOffset now, CancellationToken cancellationToken)
    {
        Guid? owner = null;
        Guid? byRule = null;
        var disabled = false;
        foreach (var custom in assigners)
        {
            if (await custom.ChooseOwnerAsync(lead, cancellationToken).ConfigureAwait(false) is { } chosen && await IsActiveAsync(chosen, cancellationToken).ConfigureAwait(false))
            {
                owner = chosen;
                break;
            }
        }

        if (owner is null)
        {
            foreach (var rule in rules.Where(static r => r.Enabled && r.Kind == RuleKinds.Assign))
            {
                if (!Evaluable(rule))
                {
                    disabled = true;
                    continue;
                }

                if (!RuleSpecs.Holds(RuleSpecs.ParseCondition(rule.Condition), trigger, lead) || await store.FiringExistsAsync(rule.Id, trigger.TriggerKey, trigger.TargetKey, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                if (await PickAsync(rule, lead, now, cancellationToken).ConfigureAwait(false) is { } picked)
                {
                    owner = picked;
                    byRule = rule.Id;
                    store.Add(new RuleFiring { Id = ids.NewId(), RuleId = rule.Id, TriggerKey = trigger.TriggerKey, TargetKey = trigger.TargetKey, FiredAt = now });
                    break;
                }
            }
        }

        if (owner is not { } user)
        {
            // A rule switched off above is a change that has to be saved.
            return disabled;
        }

        lead.OwnerId = user;
        lead.UpdatedAt = now;
        audit.RecordAction("crm", "Lead", lead.Id.ToString(), byRule is null ? "assign-by-module" : "assign-by-rule");
        outbox.Publish(CrmEvents.LeadAssigned, new LeadEventData(lead.Id), lead.Id.ToString());
        return true;
    }

    private async Task<Guid?> PickAsync(Rule rule, Lead lead, DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var action = JsonDocument.Parse(rule.Action);
        var root = action.RootElement;
        switch (RuleSpecs.Str(root, "mode"))
        {
            case "fixed":
                var fixedUser = Guid.Parse(RuleSpecs.Str(root, "userId")!);
                return await IsActiveAsync(fixedUser, cancellationToken).ConfigureAwait(false) ? fixedUser : null;
            case "byField":
                var value = RuleSpecs.FieldValue(lead, RuleSpecs.Str(root, "field")!);
                if (value is null)
                {
                    return null;
                }

                foreach (var entry in root.GetProperty("map").EnumerateObject())
                {
                    if (string.Equals(entry.Name, value, StringComparison.OrdinalIgnoreCase) && Guid.Parse(entry.Value.GetString()!) is var mapped && await IsActiveAsync(mapped, cancellationToken).ConfigureAwait(false))
                    {
                        return mapped;
                    }
                }

                return null;
            default:
                var holders = await directory.GetRoleHolderIdsAsync(RuleSpecs.Str(root, "role")!, cancellationToken).ConfigureAwait(false);
                var active = (await directory.GetContactsAsync([.. holders], cancellationToken).ConfigureAwait(false)).Select(static c => c.Id).OrderBy(static id => id).ToList();
                if (active.Count == 0)
                {
                    return null;
                }

                return await roundRobin.NextAsync("crm:rule:" + rule.Id.ToString("D"), active, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> IsActiveAsync(Guid user, CancellationToken cancellationToken) => (await directory.GetContactsAsync([user], cancellationToken).ConfigureAwait(false)).Count > 0;

    private async Task<bool> MoveStageAsync(Rule rule, RuleTrigger trigger, Lead lead, DateTimeOffset now, Queue<RuleTrigger> queue, CancellationToken cancellationToken)
    {
        using var action = JsonDocument.Parse(rule.Action);
        var to = RuleSpecs.Str(action.RootElement, "toStatus")!;
        var allowBackward = action.RootElement.TryGetProperty("allowBackward", out var back) && back.GetBoolean();
        var from = lead.Status;
        if (to == from || !LeadStatuses.CanMove(from, to) || (!allowBackward && RuleSpecs.StageIndex(from) is var f && f >= 0 && RuleSpecs.StageIndex(to) < f))
        {
            return false;
        }

        if (LeadStatuses.IsOpen(to) && !LeadStatuses.IsOpen(from) && lead.EmailKey is not null && await leads.FindOpenByEmailAsync(lead.EmailKey, lead.Id, cancellationToken).ConfigureAwait(false) is not null)
        {
            return false;
        }

        lead.Status = to;
        lead.DisqualifyReason = null;
        lead.OpenMarker = Lead.MarkerFor(lead.Id, to, lead.EmailKey);
        lead.UpdatedAt = now;
        var change = new LeadStatusChange { Id = ids.NewId(), LeadId = lead.Id, FromStatus = from, ToStatus = to, At = now, RuleId = rule.Id, SignalId = trigger.SignalId };
        leads.Add(change);
        audit.RecordAction("crm", "Lead", lead.Id.ToString(), "set-status-by-rule");
        outbox.Publish(CrmEvents.LeadStatusChanged, new LeadStatusEventData(lead.Id, from, to), lead.Id.ToString());
        queue.Enqueue(new RuleTrigger(RuleTriggers.StatusChanged, "status:" + change.Id.ToString("D", CultureInfo.InvariantCulture), lead.Id, ToStatus: to, Depth: trigger.Depth + 1));
        return true;
    }
}

/// <summary>A lead's score and the entries that make it up (PRD P5).</summary>
/// <param name="Score">The sum of the live entries.</param>
/// <param name="Entries">Every entry, newest first.</param>
public sealed record LeadScore(int Score, IReadOnlyList<ScoreEntry> Entries);

/// <summary>Reads scores and keeps them in step when points expire (PRD P5, RL3).</summary>
public sealed class ScoreService(IRuleStore store, ILeadStore leads, IUnitOfWork unit, TimeProvider time)
{
    /// <summary>The score of a lead with its entries.</summary>
    public async Task<LeadScore> GetAsync(Guid leadId, CancellationToken cancellationToken)
    {
        var lead = await leads.GetAsync(leadId, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        var entries = await store.GetEntriesAsync(RecordKinds.Key(RecordKinds.Lead, lead.Id, null, null, null), cancellationToken).ConfigureAwait(false);
        return new LeadScore(lead.Score, entries);
    }

    /// <summary>Recomputes the score of leads that have an entry that expired; returns how many leads changed.</summary>
    public async Task<int> ExpireAsync(int max, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var changed = 0;
        foreach (var id in await store.GetLeadsWithExpiredEntriesAsync(now, max, cancellationToken).ConfigureAwait(false))
        {
            if (await leads.GetAsync(id, cancellationToken).ConfigureAwait(false) is not { } lead)
            {
                continue;
            }

            foreach (var entry in await store.GetUnappliedExpiredAsync(id, now, cancellationToken).ConfigureAwait(false))
            {
                entry.ExpiryAppliedAt = now;
            }

            var live = await store.SumLiveAsync(RecordKinds.Key(RecordKinds.Lead, id, null, null, null), now, cancellationToken).ConfigureAwait(false);
            if (live != lead.Score)
            {
                lead.Score = live;
                lead.UpdatedAt = now;
                changed++;
            }
        }

        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changed;
    }
}

/// <summary>The job <c>Crm.Scores.Expire.Run</c> (per tenant, daily): points that decayed stop counting in the score (PRD RL3).</summary>
public sealed class ScoreExpiryJob(ScoreService service) : Eolent.Kernel.Jobs.IJob
{
    /// <summary>The job's manifest name.</summary>
    public const string Name = "Crm.Scores.Expire.Run";

    private const int MaxPerRun = 500;

    /// <inheritdoc />
    public async Task RunAsync(Eolent.Kernel.Jobs.JobContext context, CancellationToken cancellationToken) => await service.ExpireAsync(MaxPerRun, cancellationToken).ConfigureAwait(false);
}
