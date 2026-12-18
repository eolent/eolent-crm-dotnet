using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Domain;
using Eolent.Kernel.Audit;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.Crm.Application;

/// <summary>The persistence the pipelines need.</summary>
public interface IPipelineStore
{
    /// <summary>The pipelines, by name.</summary>
    Task<IReadOnlyList<Pipeline>> GetPipelinesAsync(CancellationToken cancellationToken);

    /// <summary>One tracked pipeline, or null.</summary>
    Task<Pipeline?> FindPipelineAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The stages of a pipeline, in order, tracked.</summary>
    Task<IReadOnlyList<PipelineStage>> GetStagesAsync(Guid pipelineId, CancellationToken cancellationToken);

    /// <summary>The stages of every pipeline, in order, tracked.</summary>
    Task<IReadOnlyList<PipelineStage>> GetAllStagesAsync(CancellationToken cancellationToken);

    /// <summary>One tracked stage, or null.</summary>
    Task<PipelineStage?> FindStageAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>How many opportunities are in the stage.</summary>
    Task<int> CountInStageAsync(Guid stageId, CancellationToken cancellationToken);

    /// <summary>Starts tracking a pipeline.</summary>
    void Add(Pipeline pipeline);

    /// <summary>Starts tracking a stage.</summary>
    void Add(PipelineStage stage);
}

/// <summary>A stage a client describes when it creates a pipeline or adds a stage.</summary>
/// <param name="Name">The name.</param>
/// <param name="Kind"><c>open</c>, <c>won</c> or <c>lost</c>.</param>
/// <param name="Probability">The default probability, 0 to 100; 100 for won and 0 for lost whatever is sent.</param>
public sealed record NewStage(string? Name, string? Kind, int? Probability = null);

/// <summary>What a client sends to create a pipeline.</summary>
/// <param name="Name">The name.</param>
/// <param name="Stages">The stages in order: at least one open, one won and one lost.</param>
public sealed record NewPipeline(string? Name, IReadOnlyList<NewStage>? Stages);

/// <summary>A pipeline with its stages.</summary>
/// <param name="Pipeline">The pipeline.</param>
/// <param name="Stages">The stages in order.</param>
public sealed record PipelineView(Pipeline Pipeline, IReadOnlyList<PipelineStage> Stages);

/// <summary>Pipelines and their stages (PRD O1, O4): a tenant starts with <c>sales</c>, installed on first use.</summary>
public sealed class PipelineService(IPipelineStore store, IUnitOfWork unit, IAuditTrail audit, IIdGenerator ids, TimeProvider time)
{
    /// <summary>The name of the pipeline every tenant starts with.</summary>
    public const string DefaultName = "sales";

    private const string Module = "crm";
    private const string Entity = "Pipeline";

    private static readonly (string Name, string Kind, int Probability)[] DefaultStages =
    [
        ("new", StageKinds.Open, 10),
        ("qualified", StageKinds.Open, 25),
        ("proposal", StageKinds.Open, 50),
        ("negotiation", StageKinds.Open, 75),
        ("won", StageKinds.Won, 100),
        ("lost", StageKinds.Lost, 0),
    ];

    /// <summary>The pipelines with their stages (the default pipeline is installed first when the tenant has none).</summary>
    public Task<IReadOnlyList<PipelineView>> ListAsync(bool includeInactive, CancellationToken cancellationToken)
        => CrmTransactions.RunAsync(unit, async token =>
        {
            var pipelines = await EnsureAsync(token).ConfigureAwait(false);
            var stages = await store.GetAllStagesAsync(token).ConfigureAwait(false);
            return (IReadOnlyList<PipelineView>)[.. pipelines.Where(p => includeInactive || p.Active).Select(p => new PipelineView(p, [.. stages.Where(s => s.PipelineId == p.Id).OrderBy(static s => s.SortOrder)]))];
        }, cancellationToken);

    /// <summary>Installs the default pipeline when there is none; a request that loads a record first calls this before loading it.</summary>
    public async Task EnsureInstalledAsync(CancellationToken cancellationToken)
        => await CrmTransactions.RunAsync(unit, EnsureAsync, cancellationToken).ConfigureAwait(false);

    /// <summary>One pipeline with its stages, or a not found error.</summary>
    public async Task<PipelineView> GetRequiredAsync(Guid id, CancellationToken cancellationToken)
    {
        var pipeline = await store.FindPipelineAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        return new PipelineView(pipeline, await store.GetStagesAsync(id, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The pipeline and stage a new opportunity gets when the client names none: the first active pipeline (<c>sales</c> first) and its first open stage.</summary>
    public async Task<(Pipeline Pipeline, PipelineStage Stage)> DefaultsAsync(CancellationToken cancellationToken)
    {
        var pipelines = await EnsureAsync(cancellationToken).ConfigureAwait(false);
        var pipeline = pipelines.Where(static p => p.Active).OrderBy(static p => p.Name == DefaultName ? 0 : 1).ThenBy(static p => p.Name, StringComparer.Ordinal).FirstOrDefault()
            ?? throw new EolentValidationException([ValidationItem.Required("pipelineId")]);
        var stage = (await store.GetStagesAsync(pipeline.Id, cancellationToken).ConfigureAwait(false)).FirstOrDefault(static s => s.Kind == StageKinds.Open)
            ?? throw new EolentValidationException([ValidationItem.Required("stageId")]);
        return (pipeline, stage);
    }

    /// <summary>Creates a pipeline (PRD O1).</summary>
    public Task<PipelineView> CreateAsync(NewPipeline request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CrmTransactions.RunAsync(unit, async token =>
        {
            var name = CheckName(request.Name);
            var stages = CheckStages(request.Stages);

            // The first use of the module installs sales whatever the first call is (PRD O1), so a first POST does not leave a tenant without it. The name sales therefore belongs to the installed pipeline: creating another one with it is the documented 409.
            await EnsureAsync(token).ConfigureAwait(false);
            if ((await store.GetPipelinesAsync(token).ConfigureAwait(false)).Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw EolentException.Of(CrmErrors.PipelineNameTaken, 409, ("name", name));
            }

            var now = time.GetUtcNow();
            var pipeline = new Pipeline { Id = ids.NewId(), Name = name, Active = true, CreatedAt = now, UpdatedAt = now };
            store.Add(pipeline);
            var order = 0;
            var created = new List<PipelineStage>();
            foreach (var stage in stages)
            {
                var row = new PipelineStage { Id = ids.NewId(), PipelineId = pipeline.Id, Name = stage.Name!, Kind = stage.Kind!, Probability = ProbabilityFor(stage.Kind!, stage.Probability), SortOrder = ++order * 100, UpdatedAt = now };
                store.Add(row);
                created.Add(row);
            }

            audit.RecordAction(Module, Entity, pipeline.Id.ToString(), "create");
            await unit.CommitAsync(token).ConfigureAwait(false);
            return new PipelineView(pipeline, created);
        }, cancellationToken);
    }

    /// <summary>Renames a pipeline or turns it on or off; a pipeline is never deleted (PRD O4).</summary>
    public async Task UpdateAsync(Pipeline pipeline, string? name, bool? active, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        if (name is not null)
        {
            var clean = CheckName(name);
            if ((await store.GetPipelinesAsync(cancellationToken).ConfigureAwait(false)).Any(p => p.Id != pipeline.Id && string.Equals(p.Name, clean, StringComparison.OrdinalIgnoreCase)))
            {
                throw EolentException.Of(CrmErrors.PipelineNameTaken, 409, ("name", clean));
            }

            pipeline.Name = clean;
        }

        if (active is { } a)
        {
            pipeline.Active = a;
        }

        pipeline.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, Entity, pipeline.Id.ToString(), "update");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds a stage at the end of a pipeline.</summary>
    public Task<PipelineStage> AddStageAsync(Guid pipelineId, NewStage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CrmTransactions.RunAsync(unit, async token =>
        {
            var pipeline = await store.FindPipelineAsync(pipelineId, token).ConfigureAwait(false) ?? throw EolentException.NotFound();
            var stage = CheckStage(request);
            var stages = await store.GetStagesAsync(pipeline.Id, token).ConfigureAwait(false);
            if (stages.Any(s => string.Equals(s.Name, stage.Name, StringComparison.OrdinalIgnoreCase)))
            {
                throw EolentException.Of(CrmErrors.StageNameTaken, 409, ("name", stage.Name!));
            }

            var row = new PipelineStage { Id = ids.NewId(), PipelineId = pipeline.Id, Name = stage.Name!, Kind = stage.Kind!, Probability = ProbabilityFor(stage.Kind!, stage.Probability), SortOrder = (stages.Count == 0 ? 0 : stages.Max(static s => s.SortOrder)) + 100, UpdatedAt = time.GetUtcNow() };
            store.Add(row);
            audit.RecordAction(Module, "PipelineStage", row.Id.ToString(), "create");
            await unit.CommitAsync(token).ConfigureAwait(false);
            return row;
        }, cancellationToken);
    }

    /// <summary>One stage, or a not found error.</summary>
    public async Task<PipelineStage> GetStageRequiredAsync(Guid id, CancellationToken cancellationToken)
        => await store.FindStageAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();

    /// <summary>Renames a stage or changes its probability, kind or position. A kind cannot change while opportunities are in the stage, and the pipeline keeps a stage of each kind (PRD O1, O4).</summary>
    public async Task UpdateStageAsync(PipelineStage stage, string? name, int? probability, string? kind, int? sortOrder, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stage);

        // Everything a client sent is checked before anything is changed.
        if (probability is < 0 or > 100)
        {
            throw new EolentValidationException([ValidationItem.Invalid("probability")]);
        }

        if (kind is not null && !StageKinds.All.Contains(kind))
        {
            throw new EolentValidationException([ValidationItem.Invalid("kind")]);
        }

        var siblings = await store.GetStagesAsync(stage.PipelineId, cancellationToken).ConfigureAwait(false);
        if (name is not null)
        {
            var clean = CheckName(name);
            if (siblings.Any(s => s.Id != stage.Id && string.Equals(s.Name, clean, StringComparison.OrdinalIgnoreCase)))
            {
                throw EolentException.Of(CrmErrors.StageNameTaken, 409, ("name", clean));
            }

            stage.Name = clean;
        }

        if (kind is not null && kind != stage.Kind)
        {
            if (!StageKinds.All.Contains(kind))
            {
                throw new EolentValidationException([ValidationItem.Invalid("kind")]);
            }

            if (await store.CountInStageAsync(stage.Id, cancellationToken).ConfigureAwait(false) > 0)
            {
                throw EolentException.Of(CrmErrors.StageInUse, 409);
            }

            var remaining = siblings.Where(s => s.Id != stage.Id).Select(static s => s.Kind).Append(kind).ToHashSet();
            if (!StageKinds.All.All(remaining.Contains))
            {
                throw EolentException.Of(CrmErrors.PipelineKinds, 422);
            }

            // A stage that was won (100) or lost (0) and becomes open must not keep that probability: it gets the one sent in the same change, or a neutral 50.
            stage.Probability = ProbabilityFor(kind, StageKinds.IsClosed(stage.Kind) ? probability ?? 50 : stage.Probability);
            stage.Kind = kind;
        }

        if (probability is { } p)
        {
            if (p is < 0 or > 100)
            {
                throw new EolentValidationException([ValidationItem.Invalid("probability")]);
            }

            stage.Probability = ProbabilityFor(stage.Kind, p);
        }

        if (sortOrder is { } order)
        {
            if (order < 0 || siblings.Any(s => s.Id != stage.Id && s.SortOrder == order))
            {
                throw new EolentValidationException([ValidationItem.Invalid("sortOrder")]);
            }

            stage.SortOrder = order;
        }

        stage.UpdatedAt = time.GetUtcNow();
        audit.RecordAction(Module, "PipelineStage", stage.Id.ToString(), "update");
        await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static int ProbabilityFor(string kind, int? probability) => kind switch
    {
        StageKinds.Won => 100,
        StageKinds.Lost => 0,
        _ => probability ?? 50,
    };

    private static string CheckName(string? name)
    {
        var clean = CrmText.Clean(name);
        return clean is null || clean.Length > 100 ? throw new EolentValidationException([ValidationItem.Invalid("name")]) : clean;
    }

    private static NewStage CheckStage(NewStage stage)
    {
        var problems = new List<ValidationItem>();
        if (CrmText.Clean(stage.Name) is not { Length: <= 100 })
        {
            problems.Add(ValidationItem.Invalid("name"));
        }

        if (stage.Kind is null || !StageKinds.All.Contains(stage.Kind))
        {
            problems.Add(ValidationItem.Invalid("kind"));
        }

        if (stage.Probability is < 0 or > 100)
        {
            problems.Add(ValidationItem.Invalid("probability"));
        }

        return problems.Count > 0 ? throw new EolentValidationException(problems) : stage with { Name = stage.Name!.Trim() };
    }

    private static List<NewStage> CheckStages(IReadOnlyList<NewStage>? stages)
    {
        if (stages is null || stages.Count == 0 || stages.Count > 30)
        {
            throw new EolentValidationException([ValidationItem.Invalid("stages")]);
        }

        var checkedStages = stages.Select(CheckStage).ToList();
        if (checkedStages.Select(static s => s.Name!.ToLowerInvariant()).Distinct().Count() != checkedStages.Count)
        {
            throw new EolentValidationException([ValidationItem.Invalid("stages")]);
        }

        return !StageKinds.All.All(kind => checkedStages.Any(s => s.Kind == kind)) ? throw EolentException.Of(CrmErrors.PipelineKinds, 422) : checkedStages;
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

    // The default pipeline, installed the first time a tenant needs one (the caller runs this inside CrmTransactions so that a race repeats and finds it).
    private async Task<IReadOnlyList<Pipeline>> EnsureAsync(CancellationToken cancellationToken)
    {
        var pipelines = await store.GetPipelinesAsync(cancellationToken).ConfigureAwait(false);
        if (pipelines.Count > 0)
        {
            return pipelines;
        }

        var now = time.GetUtcNow();
        var pipeline = new Pipeline { Id = ids.NewId(), Name = DefaultName, Active = true, CreatedAt = now, UpdatedAt = now };
        store.Add(pipeline);
        var order = 0;
        foreach (var (name, kind, probability) in DefaultStages)
        {
            store.Add(new PipelineStage { Id = ids.NewId(), PipelineId = pipeline.Id, Name = name, Kind = kind, Probability = probability, SortOrder = ++order * 100, UpdatedAt = now });
        }

        await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return [pipeline];
    }
}
