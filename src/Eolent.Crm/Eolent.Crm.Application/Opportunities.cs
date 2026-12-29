using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Contracts;
using Eolent.Crm.Domain;
using Eolent.Identity.Contracts;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Parties.Contracts;

namespace Eolent.Crm.Application;

/// <summary>The position after which the next page of opportunities starts.</summary>
public sealed record OpportunityPosition(DateTimeOffset CreatedAt, Guid Id);

/// <summary>What a list of opportunities is narrowed by.</summary>
/// <param name="PipelineId">One pipeline, or null.</param>
/// <param name="StageId">One stage, or null.</param>
/// <param name="State"><c>open</c>, <c>won</c> or <c>lost</c> (the kind of the stage), or null.</param>
/// <param name="OwnerId">One owner, or null.</param>
/// <param name="CompanyId">One company, or null.</param>
/// <param name="PersonId">One person (the main contact), or null.</param>
/// <param name="Text">A text searched in the name.</param>
/// <param name="Flagged">Only open opportunities with no next step to come (PRD A4).</param>
/// <param name="Now">The time the flag is judged at; now when empty.</param>
public sealed record OpportunityFilter(Guid? PipelineId, Guid? StageId, string? State, Guid? OwnerId, Guid? CompanyId, Guid? PersonId, string? Text, bool Flagged = false, DateTimeOffset? Now = null);

/// <summary>A page of opportunities, newest first.</summary>
public sealed record OpportunityPage(IReadOnlyList<Opportunity> Items, bool HasMore);

/// <summary>A further contact of an opportunity.</summary>
/// <param name="PersonId">The Parties person.</param>
/// <param name="Role">The role, as text.</param>
public sealed record ContactInput(Guid PersonId, string? Role = null);

/// <summary>A document of another module that an opportunity names (PRD O5).</summary>
/// <param name="Module">The module.</param>
/// <param name="EntityType">The entity type.</param>
/// <param name="EntityId">The entity id.</param>
/// <param name="Title">A title to show.</param>
public sealed record DocumentInput(string? Module, string? EntityType, string? EntityId, string? Title);

/// <summary>What a client sends to create an opportunity (PRD O2): a name and a company and/or a person; the pipeline and the open stage default to the first active pipeline and its first open stage.</summary>
public sealed record NewOpportunity(
    string? Name,
    Guid? CompanyId = null,
    Guid? PersonId = null,
    Guid? PipelineId = null,
    Guid? StageId = null,
    decimal? Value = null,
    string? Currency = null,
    DateOnly? ExpectedClose = null,
    int? Probability = null,
    Guid? OwnerId = null,
    string? Source = null,
    IReadOnlyList<ContactInput>? Contacts = null,
    IReadOnlyList<DocumentInput>? Documents = null);

/// <summary>An opportunity with its contacts and documents.</summary>
/// <param name="Opportunity">The opportunity.</param>
/// <param name="Contacts">The further contacts.</param>
/// <param name="Documents">The related documents.</param>
public sealed record OpportunityView(Opportunity Opportunity, IReadOnlyList<OpportunityContact> Contacts, IReadOnlyList<OpportunityDocument> Documents);

/// <summary>The persistence the opportunity use cases need.</summary>
public interface IOpportunityStore
{
    /// <summary>One tracked opportunity, or null.</summary>
    Task<Opportunity?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>A page of opportunities.</summary>
    Task<OpportunityPage> ListAsync(OpportunityFilter filter, int limit, OpportunityPosition? after, CancellationToken cancellationToken, bool descending = true);

    /// <summary>How many opportunities match.</summary>
    Task<int> CountAsync(OpportunityFilter filter, CancellationToken cancellationToken);

    /// <summary>The further contacts, tracked.</summary>
    Task<IReadOnlyList<OpportunityContact>> GetContactsAsync(Guid opportunityId, CancellationToken cancellationToken);

    /// <summary>The related documents, tracked.</summary>
    Task<IReadOnlyList<OpportunityDocument>> GetDocumentsAsync(Guid opportunityId, CancellationToken cancellationToken);

    /// <summary>The stage changes, oldest first.</summary>
    Task<IReadOnlyList<OpportunityStageChange>> GetHistoryAsync(Guid opportunityId, CancellationToken cancellationToken);

    /// <summary>Starts tracking a new opportunity.</summary>
    void Add(Opportunity opportunity);

    /// <summary>Starts tracking a contact.</summary>
    void Add(OpportunityContact contact);

    /// <summary>Starts tracking a document.</summary>
    void Add(OpportunityDocument document);

    /// <summary>Starts tracking a stage change.</summary>
    void Add(OpportunityStageChange change);

    /// <summary>Removes a contact.</summary>
    void Remove(OpportunityContact contact);

    /// <summary>Removes a document.</summary>
    void Remove(OpportunityDocument document);
}

/// <summary>The data of the events of an opportunity: ids only (PRD AU2).</summary>
/// <param name="OpportunityId">The opportunity.</param>
public sealed record OpportunityEventData(Guid OpportunityId);

/// <summary>The data of <c>crm.opportunity.stage-changed</c>.</summary>
/// <param name="OpportunityId">The opportunity.</param>
/// <param name="FromStageId">The stage before, or null.</param>
/// <param name="ToStageId">The stage after.</param>
public sealed record OpportunityStageEventData(Guid OpportunityId, Guid? FromStageId, Guid ToStageId);

/// <summary>The opportunity use cases (PRD O2, O3, O5, O6, X1).</summary>
public sealed class OpportunityService(
    IOpportunityStore store,
    IPipelineStore pipelines,
    PipelineService pipelineService,
    OptionService options,
    ICompanyLookup companies,
    IPersonLookup people,
    IPrincipalDirectory directory,
    ICallerAccessor callers,
    IPermissionChecker permissions,
    IUnitOfWork unit,
    IOutbox outbox,
    IAuditTrail audit,
    IIdGenerator ids,
    TimeProvider time)
{
    /// <summary>The names an opportunity patch may carry.</summary>
    public static IReadOnlyList<string> PatchNames { get; } = ["name", "companyId", "personId", "value", "currency", "expectedClose", "probability", "ownerId", "source"];

    /// <summary>The names of a patch that may be a JSON number.</summary>
    public static IReadOnlyList<string> PatchNumbers { get; } = ["value", "probability"];

    private const string Module = "crm";
    private const string Entity = "Opportunity";
    private const int MaxLinks = 20;

    /// <summary>Creates an opportunity (PRD O2).</summary>
    public Task<OpportunityView> CreateAsync(NewOpportunity request, CancellationToken cancellationToken) => CreateCoreAsync(null, request, cancellationToken);

    /// <summary>Creates an opportunity with an id the caller derived (lead conversion, PRD X3): when the tenant already has an opportunity with that id it is returned unchanged and nothing is written.</summary>
    internal Task<OpportunityView> CreateWithIdAsync(Guid id, NewOpportunity request, CancellationToken cancellationToken) => CreateCoreAsync(id, request, cancellationToken);

    private Task<OpportunityView> CreateCoreAsync(Guid? fixedId, NewOpportunity request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CrmTransactions.RunAsync(unit, async token =>
        {
            if (fixedId is { } known && await store.GetAsync(known, token).ConfigureAwait(false) is { } existing)
            {
                return await ViewAsync(existing, token).ConfigureAwait(false);
            }

            var name = CrmText.Clean(request.Name);
            if (name is null || name.Length > 200)
            {
                throw new EolentValidationException([ValidationItem.Invalid("name")]);
            }

            if (request.CompanyId is null && request.PersonId is null)
            {
                throw new EolentValidationException([ValidationItem.Required("companyId"), ValidationItem.Required("personId")]);
            }

            await CheckPartiesAsync(request.CompanyId, request.PersonId, token).ConfigureAwait(false);
            var (pipeline, stage) = await ResolveStageAsync(request.PipelineId, request.StageId, token).ConfigureAwait(false);
            var money = CheckMoney(request.Value, request.Currency);
            if (request.Probability is < 0 or > 100)
            {
                throw new EolentValidationException([ValidationItem.Invalid("probability")]);
            }

            var source = await options.ResolveSourceAsync(CrmText.Clean(request.Source), token).ConfigureAwait(false);
            var caller = callers.Current?.Id;
            var owner = request.OwnerId is { } given ? await ActiveUserAsync(given, token).ConfigureAwait(false) : await DefaultOwnerAsync(caller, token).ConfigureAwait(false);
            var contacts = await CheckContactsAsync(request.Contacts, token).ConfigureAwait(false);
            var documents = CheckDocuments(request.Documents);
            var now = time.GetUtcNow();
            var opportunity = new Opportunity
            {
                Id = fixedId ?? ids.NewId(),
                Name = name,
                SearchKey = name.ToLowerInvariant(),
                CompanyId = request.CompanyId,
                PersonId = request.PersonId,
                PipelineId = pipeline.Id,
                StageId = stage.Id,
                Value = money.Value,
                Currency = money.Currency,
                ExpectedClose = request.ExpectedClose,
                Probability = request.Probability ?? stage.Probability,
                OwnerId = owner,
                Source = source,
                CreatedBy = caller,
                CreatedAt = now,
                UpdatedAt = now,
            };
            store.Add(opportunity);
            store.Add(Change(opportunity, null, stage.Id, null));
            AddContacts(opportunity.Id, contacts);
            AddDocuments(opportunity.Id, documents);
            audit.RecordAction(Module, Entity, opportunity.Id.ToString(), "create");
            outbox.Publish(CrmEvents.OpportunityCreated, new OpportunityEventData(opportunity.Id), opportunity.Id.ToString());
            await unit.CommitAsync(token).ConfigureAwait(false);
            return await ViewAsync(opportunity, token).ConfigureAwait(false);
        }, cancellationToken);
    }

    /// <summary>Checks, without writing anything, what <see cref="CreateAsync"/> can check before its parties exist (name, pipeline and stage, value and currency): lead conversion runs it before its first call to Parties, so a refusal leaves nothing behind.</summary>
    internal async Task CheckNewAsync(NewOpportunity request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = CrmText.Clean(request.Name);
        if (name is null || name.Length > 200)
        {
            throw new EolentValidationException([ValidationItem.Invalid("name")]);
        }

        await ResolveStageAsync(request.PipelineId, request.StageId, cancellationToken).ConfigureAwait(false);
        CheckMoney(request.Value, request.Currency);
        await options.ResolveSourceAsync(CrmText.Clean(request.Source), cancellationToken).ConfigureAwait(false);
        if (request.Probability is < 0 or > 100)
        {
            throw new EolentValidationException([ValidationItem.Invalid("probability")]);
        }
    }

    /// <summary>One opportunity, or a not found error.</summary>
    public async Task<Opportunity> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await store.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>The opportunity with its contacts and documents.</summary>
    public async Task<OpportunityView> ViewAsync(Opportunity opportunity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(opportunity);
        return new OpportunityView(opportunity, await store.GetContactsAsync(opportunity.Id, cancellationToken).ConfigureAwait(false), await store.GetDocumentsAsync(opportunity.Id, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The stage changes of an opportunity.</summary>
    public Task<IReadOnlyList<OpportunityStageChange>> HistoryAsync(Guid id, CancellationToken cancellationToken) => store.GetHistoryAsync(id, cancellationToken);

    /// <summary>A page of opportunities.</summary>
    public Task<OpportunityPage> ListAsync(OpportunityFilter filter, int limit, OpportunityPosition? after, CancellationToken cancellationToken, bool descending = true) => store.ListAsync(filter, limit, after, cancellationToken, descending);

    /// <summary>How many opportunities match.</summary>
    public Task<int> CountAsync(OpportunityFilter filter, CancellationToken cancellationToken) => store.CountAsync(filter, cancellationToken);

    /// <summary>Changes the facts of an opportunity by a merge patch (PRD O2); the probability changes only while it is open.</summary>
    public async Task UpdateAsync(Opportunity opportunity, MergePatch patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(opportunity);
        ArgumentNullException.ThrowIfNull(patch);
        var name = CrmText.Clean(patch.Apply("name", opportunity.Name));
        if (name is null || name.Length > 200)
        {
            throw new EolentValidationException([ValidationItem.Invalid("name")]);
        }

        var companyId = patch.Has("companyId") ? ReadId(patch.Apply("companyId", null), "companyId") : opportunity.CompanyId;
        var personId = patch.Has("personId") ? ReadId(patch.Apply("personId", null), "personId") : opportunity.PersonId;
        if (companyId is null && personId is null)
        {
            throw new EolentValidationException([ValidationItem.Required("companyId"), ValidationItem.Required("personId")]);
        }

        await CheckPartiesAsync(companyId != opportunity.CompanyId ? companyId : null, personId != opportunity.PersonId ? personId : null, cancellationToken).ConfigureAwait(false);
        var value = patch.Has("value") ? ReadDecimal(patch.Apply("value", null)) : opportunity.Value;
        var currency = patch.Has("currency") ? CrmText.Clean(patch.Apply("currency", null)) : opportunity.Currency;
        var money = CheckMoney(value, currency);
        if (patch.Has("probability"))
        {
            var closedKind = await KindOfAsync(opportunity.StageId, cancellationToken).ConfigureAwait(false);
            if (StageKinds.IsClosed(closedKind))
            {
                throw EolentException.Of(CrmErrors.OpportunityClosed, 409);
            }

            opportunity.Probability = int.TryParse(patch.Apply("probability", null), NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p <= 100 ? p : throw new EolentValidationException([ValidationItem.Invalid("probability")]);
        }

        if (patch.Has("expectedClose"))
        {
            opportunity.ExpectedClose = DateOnly.TryParseExact(patch.Apply("expectedClose", null), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : patch.Apply("expectedClose", null) is null ? null : throw new EolentValidationException([ValidationItem.Invalid("expectedClose")]);
        }

        if (patch.Has("source"))
        {
            opportunity.Source = await options.ResolveSourceAsync(CrmText.Clean(patch.Apply("source", null)), cancellationToken).ConfigureAwait(false);
        }

        if (patch.Has("ownerId"))
        {
            opportunity.OwnerId = ReadId(patch.Apply("ownerId", null), "ownerId") is { } owner ? await ActiveUserAsync(owner, cancellationToken).ConfigureAwait(false) : null;
        }

        opportunity.Name = name;
        opportunity.SearchKey = name.ToLowerInvariant();
        opportunity.CompanyId = companyId;
        opportunity.PersonId = personId;
        opportunity.Value = money.Value;
        opportunity.Currency = money.Currency;
        opportunity.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, Entity, opportunity.Id.ToString(), "update");
        outbox.Publish(CrmEvents.OpportunityUpdated, new OpportunityEventData(opportunity.Id), opportunity.Id.ToString());
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Moves an opportunity to a stage of its pipeline (PRD O3) and keeps the move. A lost stage needs a reason from the tenant's list; a won stage sets the close time; leaving a won or lost stage is a
    /// reopening, needs <c>Crm.Opportunities.Reopen</c>, and clears the close time and the reason.
    /// </summary>
    public async Task SetStageAsync(Opportunity opportunity, Guid stageId, string? lostReason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(opportunity);
        var target = await pipelines.FindStageAsync(stageId, cancellationToken).ConfigureAwait(false);
        if (target is null || target.PipelineId != opportunity.PipelineId || target.Id == opportunity.StageId)
        {
            throw EolentException.Of(CrmErrors.StageInvalid, 422);
        }

        var current = await pipelines.FindStageAsync(opportunity.StageId, cancellationToken).ConfigureAwait(false);
        var wasClosed = current is not null && StageKinds.IsClosed(current.Kind);
        if (wasClosed)
        {
            var caller = callers.Current ?? throw EolentException.Unauthenticated();
            if (!await permissions.HasAsync(caller, "Crm.Opportunities.Reopen", cancellationToken).ConfigureAwait(false))
            {
                throw EolentException.Of(CrmErrors.ReopenForbidden, 403);
            }
        }

        string? reason = null;
        if (target.Kind == StageKinds.Lost)
        {
            reason = await options.RequireActiveAsync(OptionKinds.LostReason, CrmText.Clean(lostReason) ?? throw new EolentValidationException([ValidationItem.Required("lostReason")]), "lostReason", cancellationToken).ConfigureAwait(false);
        }

        var from = opportunity.StageId;
        var now = time.GetUtcNow();
        opportunity.StageId = target.Id;
        opportunity.LostReason = reason;
        opportunity.ClosedAt = StageKinds.IsClosed(target.Kind) ? now : null;
        opportunity.Probability = target.Probability;
        opportunity.UpdatedAt = now;
        store.Add(Change(opportunity, from, target.Id, reason));
        audit.RecordAction(Module, Entity, opportunity.Id.ToString(), "set-stage");
        outbox.Publish(CrmEvents.OpportunityStageChanged, new OpportunityStageEventData(opportunity.Id, from, target.Id), opportunity.Id.ToString());
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Replaces the further contacts of an opportunity.</summary>
    public async Task ReplaceContactsAsync(Opportunity opportunity, IReadOnlyList<ContactInput>? contacts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(opportunity);
        var wanted = await CheckContactsAsync(contacts ?? throw new EolentValidationException([ValidationItem.Required("contacts")]), cancellationToken).ConfigureAwait(false);

        // The same person with another role is an edit of the row, not a delete and an insert: the unique index on (opportunity, person) would see both in one save.
        var existing = (await store.GetContactsAsync(opportunity.Id, cancellationToken).ConfigureAwait(false)).ToDictionary(static c => c.PersonId);
        foreach (var contact in wanted)
        {
            if (existing.Remove(contact.PersonId, out var row))
            {
                row.Role = CrmText.Clean(contact.Role);
            }
            else
            {
                AddContacts(opportunity.Id, [contact]);
            }
        }

        foreach (var gone in existing.Values)
        {
            store.Remove(gone);
        }

        Touch(opportunity, "set-contacts");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Replaces the related documents of an opportunity.</summary>
    public async Task ReplaceDocumentsAsync(Opportunity opportunity, IReadOnlyList<DocumentInput>? documents, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(opportunity);
        var wanted = CheckDocuments(documents ?? throw new EolentValidationException([ValidationItem.Required("documents")]));
        foreach (var existing in await store.GetDocumentsAsync(opportunity.Id, cancellationToken).ConfigureAwait(false))
        {
            store.Remove(existing);
        }

        AddDocuments(opportunity.Id, wanted);
        Touch(opportunity, "set-documents");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Touch(Opportunity opportunity, string action)
    {
        opportunity.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, Entity, opportunity.Id.ToString(), action);
        outbox.Publish(CrmEvents.OpportunityUpdated, new OpportunityEventData(opportunity.Id), opportunity.Id.ToString());
    }

    private OpportunityStageChange Change(Opportunity o, Guid? from, Guid to, string? reason)
        => new() { Id = ids.NewId(), OpportunityId = o.Id, FromStageId = from, ToStageId = to, ChangedAt = time.GetUtcNow(), ChangedBy = callers.Current?.Id, LostReason = reason, Value = o.Value, Currency = o.Currency };

    private void AddContacts(Guid opportunityId, IEnumerable<ContactInput> contacts)
    {
        foreach (var contact in contacts)
        {
            store.Add(new OpportunityContact { Id = ids.NewId(), OpportunityId = opportunityId, PersonId = contact.PersonId, Role = CrmText.Clean(contact.Role) });
        }
    }

    private void AddDocuments(Guid opportunityId, IEnumerable<DocumentInput> documents)
    {
        foreach (var document in documents)
        {
            store.Add(new OpportunityDocument { Id = ids.NewId(), OpportunityId = opportunityId, Module = document.Module!.Trim(), EntityType = document.EntityType!.Trim(), EntityId = document.EntityId!.Trim(), Title = document.Title!.Trim() });
        }
    }

    private async Task CommitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            throw EolentException.Of(CrmErrors.Conflict, 409);
        }
    }

    private async Task<string> KindOfAsync(Guid stageId, CancellationToken cancellationToken)
        => (await pipelines.FindStageAsync(stageId, cancellationToken).ConfigureAwait(false))?.Kind ?? StageKinds.Open;

    // The pipeline and the open stage of a new opportunity: those named, or the defaults (PRD O2).
    private async Task<(Pipeline Pipeline, PipelineStage Stage)> ResolveStageAsync(Guid? pipelineId, Guid? stageId, CancellationToken cancellationToken)
    {
        if (pipelineId is null && stageId is null)
        {
            return await pipelineService.DefaultsAsync(cancellationToken).ConfigureAwait(false);
        }

        PipelineStage? stage = stageId is { } sid ? await pipelines.FindStageAsync(sid, cancellationToken).ConfigureAwait(false) : null;
        var pid = pipelineId ?? stage?.PipelineId;
        var pipeline = pid is { } id ? await pipelines.FindPipelineAsync(id, cancellationToken).ConfigureAwait(false) : null;
        if (pipeline is null || !pipeline.Active)
        {
            throw new EolentValidationException([new ValidationItem(CrmErrors.StageInvalid, "pipelineId")]);
        }

        stage ??= (await pipelines.GetStagesAsync(pipeline.Id, cancellationToken).ConfigureAwait(false)).FirstOrDefault(static s => s.Kind == StageKinds.Open);
        return stage is null || stage.PipelineId != pipeline.Id || stage.Kind != StageKinds.Open
            ? throw new EolentValidationException([new ValidationItem(CrmErrors.StageInvalid, "stageId")])
            : (pipeline, stage);
    }

    // A value needs a currency (ISO 4217, three capital letters) and the other way round (PRD O2); it is never converted (O6).
    private static (decimal? Value, string? Currency) CheckMoney(decimal? value, string? currency)
    {
        var code = CrmText.Clean(currency)?.ToUpperInvariant();
        var problems = new List<ValidationItem>();
        if (value is not null && code is null)
        {
            problems.Add(ValidationItem.Required("currency"));
        }

        if (code is not null && (code.Length != 3 || !code.All(char.IsAsciiLetterUpper)))
        {
            problems.Add(ValidationItem.Invalid("currency"));
        }

        if (value is < 0 or > 999_999_999_999_999m)
        {
            problems.Add(ValidationItem.Invalid("value"));
        }

        return problems.Count > 0 ? throw new EolentValidationException(problems) : (value, value is null ? null : code);
    }

    private static decimal? ReadDecimal(string? text)
        => text is null ? null : decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : throw new EolentValidationException([ValidationItem.Invalid("value")]);

    private static Guid? ReadId(string? text, string path)
        => CrmText.Clean(text) is null ? null : Guid.TryParse(text, CultureInfo.InvariantCulture, out var id) ? id : throw new EolentValidationException([ValidationItem.Invalid(path)]);

    // A party must be an active, not erased record of Parties (PRD O2, Parties K4).
    private async Task CheckPartiesAsync(Guid? companyId, Guid? personId, CancellationToken cancellationToken)
    {
        var problems = new List<ValidationItem>();
        if (companyId is { } c && await companies.GetAsync(c, cancellationToken).ConfigureAwait(false) is not { Status: "active", IsErased: false })
        {
            problems.Add(new ValidationItem(CrmErrors.PartyInvalid, "companyId"));
        }

        if (personId is { } p && await people.GetAsync(p, cancellationToken).ConfigureAwait(false) is not { Status: "active", IsErased: false })
        {
            problems.Add(new ValidationItem(CrmErrors.PartyInvalid, "personId"));
        }

        if (problems.Count > 0)
        {
            throw new EolentValidationException(problems);
        }
    }

    private async Task<List<ContactInput>> CheckContactsAsync(IReadOnlyList<ContactInput>? contacts, CancellationToken cancellationToken)
    {
        if (contacts is null || contacts.Count == 0)
        {
            return [];
        }

        if (contacts.Count > MaxLinks || contacts.Select(static c => c.PersonId).Distinct().Count() != contacts.Count || contacts.Any(static c => c.Role is { Length: > 100 }))
        {
            throw new EolentValidationException([ValidationItem.Invalid("contacts")]);
        }

        var found = await people.GetManyAsync([.. contacts.Select(static c => c.PersonId)], cancellationToken).ConfigureAwait(false);
        return found.Count(static p => p is { Status: "active", IsErased: false }) == contacts.Count ? [.. contacts] : throw new EolentValidationException([new ValidationItem(CrmErrors.PartyInvalid, "contacts")]);
    }

    private static List<DocumentInput> CheckDocuments(IReadOnlyList<DocumentInput>? documents)
    {
        if (documents is null || documents.Count == 0)
        {
            return [];
        }

        static bool Bad(string? text, int max) => CrmText.Clean(text) is not { } t || t.Length > max;
        return documents.Count > MaxLinks || documents.Any(static d => Bad(d.Module, 100) || Bad(d.EntityType, 100) || Bad(d.EntityId, 128) || Bad(d.Title, 200))
            ? throw new EolentValidationException([ValidationItem.Invalid("documents")])
            : [.. documents];
    }

    private async Task<Guid?> ActiveUserAsync(Guid id, CancellationToken cancellationToken)
        => (await directory.GetContactsAsync([id], cancellationToken).ConfigureAwait(false)).Count == 0 ? throw new EolentValidationException([new ValidationItem(CrmErrors.OwnerInvalid, "ownerId")]) : id;

    private async Task<Guid?> DefaultOwnerAsync(Guid? caller, CancellationToken cancellationToken)
        => caller is { } id && (await directory.GetContactsAsync([id], cancellationToken).ConfigureAwait(false)).Count > 0 ? id : null;
}
