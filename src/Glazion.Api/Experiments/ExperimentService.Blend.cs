using System.Globalization;
using System.Text.Json;
using Glazion.Api.Contracts;
using Glazion.Api.Domain;
using Glazion.Api.Infrastructure;
using Glazion.Api.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Glazion.Api.Experiments;

/// <summary>
/// Triaxial and quadriaxial blends (the client's prototype and meetings, 2026-11-26/27): a separate experiment type next
/// to the line blend. The admin picks three or four colorants, the total % and the size: that is stage 1, every cup mixed
/// fresh (dry base, water, the colorants' grams). Later stages (2026-11-27) each add one colorant at a fixed amount to
/// every cup, on top of what is left after dipping, as the line blend's stages do. Every cup gets a recipe code for every
/// stage at once; a cup whose mix the base already has (the same materials at the same %) takes that recipe: one mix, one
/// code, whoever tests it. The participant goes cup by cup and stage by stage, dipping one tile per clay body each time.
/// </summary>
public sealed partial class ExperimentService
{
    /// <summary>A blend's settings and cups, stored as the experiment's BlendJson.</summary>
    private sealed class BlendState
    {
        public string Kind { get; set; } = BlendMath.Triaxial;
        /// <summary>"colorants" (on top of the base) or "materials" (base materials sharing TotalPercent of the glaze).</summary>
        public string Applies { get; set; } = Colorants;
        public List<string> Materials { get; set; } = [];
        public double TotalPercent { get; set; }
        public int Size { get; set; }
        /// <summary>Stage 2 onwards: a colorant and the fixed % of it added to every cup.</summary>
        public List<BlendStage> Stages { get; set; } = [];
        public List<BlendCup> Cups { get; set; } = [];
    }

    private sealed class BlendStage
    {
        public string Material { get; set; } = string.Empty;
        public double Percent { get; set; }
    }

    private sealed class BlendCup
    {
        public int Number { get; set; }
        public int Row { get; set; }
        public int Column { get; set; }
        /// <summary>Each corner material's % at stage 1, in corner order (0 where it isn't in the cup).</summary>
        public List<double> Percents { get; set; } = [];
        /// <summary>One per stage: [0] is stage 1 (the blend), [1] stage 2 and so on.</summary>
        public List<BlendStep> Steps { get; set; } = [];
        /// <summary>Glaze left in the cup after its last dip, in grams; null until stage 1 is mixed.</summary>
        public double? Dry { get; set; }
        public double? Wet { get; set; }
    }

    private sealed class BlendStep
    {
        public Guid? RecipeId { get; set; }
        public string? RecipeCode { get; set; }
        public string? RecipeName { get; set; }
        /// <summary>The base already had this mix: the recipe isn't this experiment's own, so replacing the blend leaves it.</summary>
        public bool Reused { get; set; }
        public DateTimeOffset? MixedAt { get; set; }
        public Guid? MixedBy { get; set; }
        public List<Guid> TaskIds { get; set; } = [];
        /// <summary>Grams of this stage's colorant added (stage 2 onwards), and the cup before it, to take it back.</summary>
        public double? Added { get; set; }
        public double? DryBefore { get; set; }
        public double? WetBefore { get; set; }
    }

    private const string Colorants = "colorants";
    private const string BaseMaterials = "materials";

    private static bool IsBlend(Experiment e) => e.Kind is BlendMath.Triaxial or BlendMath.Quadriaxial;

    private static bool IsMaterials(BlendState b) => b.Applies == BaseMaterials;

    /// <summary>A base-materials blend at 100%: the corner materials are the whole glaze.</summary>
    private static bool IsWhole(BlendState b) => IsMaterials(b) && b.TotalPercent >= 100;

    /// <summary>
    /// A corner material in a cup as the recipe holds it. Colorants: its % of the dry base. Base materials below 100%: its
    /// grams per 100 g of base (its share of the glaze over the base's share), so the cup is the base plus these. At 100%:
    /// its % of the glaze, with no base.
    /// </summary>
    private static double RecipeAmount(BlendState b, double percent) =>
        IsMaterials(b) && !IsWhole(b) ? ExperimentMath.Round(percent * 100 / (100 - b.TotalPercent)) : percent;

    private static BlendState BlendOf(Experiment e) => JsonSerializer.Deserialize<BlendState>(e.BlendJson ?? "{}", Json) ?? new BlendState();

    private static void RequireLine(Experiment e)
    {
        if (IsBlend(e)) throw ApiProblems.Conflict("blend_experiment", $"This is a {e.Kind} blend: each cup is mixed and dipped on its own, not in steps.");
    }

    private static void RequireBlend(Experiment e)
    {
        if (!IsBlend(e)) throw ApiProblems.Conflict("line_experiment", "This experiment adds its colorants stage by stage: start, dip and refill its steps instead.");
    }

    /// <summary>Checks the blend settings and returns them with their cups (no recipes yet).</summary>
    private static BlendState NewBlend(BlendInput input)
    {
        var kind = input.Kind?.Trim().ToLowerInvariant();
        if (kind is not (BlendMath.Triaxial or BlendMath.Quadriaxial)) throw ApiProblems.Validation("blend.kind", "Choose triaxial or quadriaxial.");
        var applies = string.IsNullOrWhiteSpace(input.Applies) ? Colorants : input.Applies.Trim().ToLowerInvariant();
        if (applies is not (Colorants or BaseMaterials)) throw ApiProblems.Validation("blend.applies", "Blend colorants or base materials.");
        var count = BlendMath.MaterialCount(kind);
        var materials = (input.Materials ?? []).Select(m => m?.Trim() ?? string.Empty).ToList();
        if (materials.Count != count || materials.Any(string.IsNullOrEmpty))
            throw ApiProblems.Validation("blend.materials", kind == BlendMath.Triaxial ? "Choose three materials: top, bottom left and bottom right." : "Choose four materials, one for each corner.");
        if (materials.Any(m => m.Length > 255)) throw ApiProblems.Validation("blend.materials", "Keep each material name to 255 characters.");
        if (materials.Distinct(StringComparer.OrdinalIgnoreCase).Count() != count) throw ApiProblems.Validation("blend.materials", "Choose a different material for each corner.");
        if (input.TotalPercent is not { } total || !(total > 0) || total > 100)
            throw ApiProblems.Validation("blend.totalPercent", applies == BaseMaterials
                ? "Give the share of the glaze the materials make up, above 0 and at most 100%."
                : "Give the total of the materials in each cup, above 0 and at most 100% of the dry base.");
        var (min, max) = kind == BlendMath.Triaxial ? (BlendMath.MinRows, BlendMath.MaxRows) : (BlendMath.MinSide, BlendMath.MaxSide);
        if (input.Size is not { } size || size < min || size > max)
            throw ApiProblems.Validation("blend.size", kind == BlendMath.Triaxial ? $"Use {min} to {max} rows." : $"Use a square of {min} by {min} up to {max} by {max}.");
        var stages = new List<BlendStage>();
        var inputs = input.Stages ?? [];
        // Agreed 2026-11-27: with base materials in the corners there are no colorants, so no later stages.
        if (applies == BaseMaterials && inputs.Count > 0) throw ApiProblems.Validation("blend.stages", "A blend of base materials has no colorant stages.");
        if (inputs.Count > MaxStages - 1) throw ApiProblems.Validation("blend.stages", $"Use at most {MaxStages - 1} stages after the {kind} (stage 1).");
        for (var i = 0; i < inputs.Count; i++)
        {
            var material = inputs[i]?.Material?.Trim();
            if (string.IsNullOrEmpty(material) || material.Length > 255) throw ApiProblems.Validation($"blend.stages[{i}]", $"Stage {i + 2}: choose the colorant.");
            if (inputs[i]?.Percent is not { } percent || !(percent > 0) || percent > 100)
                throw ApiProblems.Validation($"blend.stages[{i}]", $"Stage {i + 2}: give the amount added to every cup, above 0 and at most 100%.");
            stages.Add(new BlendStage { Material = material, Percent = ExperimentMath.Round(percent) });
        }
        total = ExperimentMath.Round(total);
        return new BlendState
        {
            Kind = kind, Applies = applies, Materials = materials, TotalPercent = total, Size = size, Stages = stages,
            Cups = BlendMath.Points(kind, size).Select(p => new BlendCup
            {
                Number = p.Number, Row = p.Row, Column = p.Column, Percents = [.. BlendMath.Percents(p, total)],
                Steps = Enumerable.Range(0, stages.Count + 1).Select(_ => new BlendStep()).ToList()
            }).ToList()
        };
    }

    /// <summary>
    /// The cup's recipe after a stage (0 = stage 1): the corner materials it holds, in corner order, plus every fixed
    /// stage up to this one. A material added again is listed once with the amounts summed.
    /// </summary>
    private static List<MaterialRow> Rows(BlendState blend, BlendCup cup, int stage)
    {
        var rows = blend.Materials.Select((m, i) => (Material: m, Percent: RecipeAmount(blend, cup.Percents[i]))).Where(x => x.Percent > 0).ToList();
        foreach (var s in blend.Stages.Take(stage))
        {
            var i = rows.FindIndex(r => string.Equals(r.Material, s.Material, StringComparison.OrdinalIgnoreCase));
            if (i >= 0) rows[i] = (rows[i].Material, ExperimentMath.Round(rows[i].Percent + s.Percent));
            else rows.Add((s.Material, s.Percent));
        }
        return rows.Select(x => new MaterialRow(x.Material, (decimal)x.Percent, "%")).ToList();
    }

    /// <summary>What a mix is, whatever order its rows are in: each material (case aside) with its % to 4 decimals.</summary>
    private static string Signature(IEnumerable<MaterialRow> rows, bool whole = false) =>
        (whole ? "whole|" : "") + string.Join("|", rows.Where(r => r.Amount > 0 && r.Unit.Trim() == "%")
            .Select(r => $"{r.RawName.Trim().ToLowerInvariant()}:{Math.Round(r.Amount, 4, MidpointRounding.AwayFromZero).ToString("0.####", CultureInfo.InvariantCulture)}")
            .OrderBy(x => x, StringComparer.Ordinal));

    /// <summary>Whether a cup's step means the same mix in two designs: the same blend and the same stages up to it.</summary>
    private static bool SameStep(BlendState a, BlendState b, int stage) =>
        a.Kind == b.Kind && a.Applies == b.Applies && a.Size == b.Size && a.TotalPercent == b.TotalPercent && a.Materials.Count == b.Materials.Count
        && a.Materials.Zip(b.Materials).All(x => string.Equals(x.First, x.Second, StringComparison.OrdinalIgnoreCase))
        && a.Stages.Count >= stage && b.Stages.Count >= stage
        && a.Stages.Take(stage).Zip(b.Stages.Take(stage)).All(x => string.Equals(x.First.Material, x.Second.Material, StringComparison.OrdinalIgnoreCase) && x.First.Percent == x.Second.Percent);

    /// <summary>
    /// Gives every step without one its recipe: the base's own recipe with the same mix if there is one, otherwise a new
    /// one, numbered stage by stage and, within a stage, in cup order (row by row from the top).
    /// </summary>
    private async Task AssignRecipesAsync(Experiment experiment, BaseGlaze baseGlaze, BlendState blend, CancellationToken cancellationToken)
    {
        var existing = await db.Recipes.AsNoTracking().Where(r => r.BaseGlazeId == baseGlaze.Id && r.DeletedAt == null)
            .OrderBy(r => r.RecipeNumber).Select(r => new { r.Id, r.Code, r.Name, r.AdditionsJson, r.RecipeJson }).ToListAsync(cancellationToken);
        var bySignature = new Dictionary<string, (Guid Id, string? Code, string Name)>();
        foreach (var r in existing)
            bySignature.TryAdd(Signature(JsonSerializer.Deserialize<List<MaterialRow>>(r.AdditionsJson, Json) ?? [], LabCodeService.IsWholeGlaze(r.RecipeJson)), (r.Id, r.Code, r.Name));
        var whole = IsWhole(blend);

        var fresh = new List<(BlendStep Step, string Signature, VariationInput Input)>();
        var made = new Dictionary<string, BlendStep>();
        for (var stage = 0; stage <= blend.Stages.Count; stage++)
            foreach (var cup in blend.Cups)
            {
                var step = cup.Steps[stage];
                if (step.RecipeId is not null) continue;
                var rows = Rows(blend, cup, stage);
                var signature = Signature(rows, whole);
                if (bySignature.TryGetValue(signature, out var found))
                {
                    (step.RecipeId, step.RecipeCode, step.RecipeName, step.Reused) = (found.Id, found.Code, found.Name, true);
                    continue;
                }
                // The same mix twice in this design (a later stage adding what another cup already holds): one recipe.
                if (made.TryGetValue(signature, out var twin))
                {
                    (step.RecipeId, step.RecipeCode, step.RecipeName, step.Reused) = (twin.RecipeId, twin.RecipeCode, twin.RecipeName, true);
                    continue;
                }
                made[signature] = step;
                // Base materials read as shares of the glaze: "B1 80% + 20% Silica", or the corners alone at 100%.
                var shares = blend.Materials.Select((m, i) => (m, p: cup.Percents[i])).Where(x => x.p > 0).Select(x => $"{Percent(x.p)}% {x.m}");
                var name = !IsMaterials(blend)
                    ? $"B{baseGlaze.BaseNumber} + {string.Join(" + ", rows.Select(r => $"{Percent((double)r.Amount)}% {r.RawName}"))}"
                    : whole ? string.Join(" + ", shares) : $"B{baseGlaze.BaseNumber} {Percent(100 - blend.TotalPercent)}% + {string.Join(" + ", shares)}";
                fresh.Add((step, signature, new VariationInput(name, $"{experiment.Name}: {blend.Kind} cup {cup.Number} (row {cup.Row}, cup {cup.Column}), stage {stage + 1}.", rows,
                    WholeGlaze: whole)));
            }
        // At most 100 per call; the calls run in order, so the codes still follow the cups.
        foreach (var chunk in fresh.Chunk(LabCodeService.MaxVariationsPerRequest))
        {
            var recipes = await labCodes.RegisterVariationsAsync(baseGlaze, chunk.Select(c => c.Input).ToList(), experiment.ParticipantUserId, cancellationToken);
            foreach (var ((step, _, _), recipe) in chunk.Zip(recipes)) (step.RecipeId, step.RecipeCode, step.RecipeName, step.Reused) = (recipe.Id, recipe.Code, recipe.Name, false);
        }
        // A twin took its recipe before the recipe existed: fill it in now.
        foreach (var cup in blend.Cups)
            foreach (var step in cup.Steps.Where(s => s.RecipeId is null))
            {
                var stage = cup.Steps.IndexOf(step);
                var twin = made[Signature(Rows(blend, cup, stage), whole)];
                (step.RecipeId, step.RecipeCode, step.RecipeName, step.Reused) = (twin.RecipeId, twin.RecipeCode, twin.RecipeName, true);
            }
    }

    private async Task<ExperimentDto> CreateBlendAsync(CreateExperimentRequest request, BlendInput input, Guid adminId, CancellationToken cancellationToken)
    {
        if (request.Stages is { Count: > 0 }) throw ApiProblems.Validation("stages", "A blend's later stages go in blend.stages: send either stages or a blend.");
        var baseGlaze = await BaseAsync(request.BaseCode, cancellationToken);
        var participant = await ParticipantAsync(request.ParticipantUserId, cancellationToken);
        var (dry, water) = (request.DryGrams ?? 100, request.WaterGrams ?? 60);
        if (dry <= 0 || dry > 100_000) throw ApiProblems.Validation("dryGrams", "Give the dry glaze per cup in grams, above 0.");
        if (water < 0 || water > 100_000) throw ApiProblems.Validation("waterGrams", "Give the water per cup in grams, 0 or more.");
        var blend = NewBlend(input);
        var name = string.IsNullOrWhiteSpace(request.Name) ? $"{baseGlaze.Code}: {blend.Kind} of {string.Join(", ", blend.Materials)}" : request.Name.Trim();
        if (name.Length > 180) throw ApiProblems.Validation("name", "Keep the name to 180 characters.");

        var now = DateTimeOffset.UtcNow;
        var experiment = new Experiment
        {
            Id = Guid.CreateVersion7(), Name = name, BaseGlazeId = baseGlaze.Id, ParticipantUserId = participant.Id, CupCount = blend.Cups.Count, DryGrams = dry, WaterGrams = water,
            TilesPerStep = TilesPerStep(request.TilesPerStep), ClayBodiesJson = JsonSerializer.Serialize(ClayBodies(request.ClayBodies), Json),
            MinReserveGrams = 0, Kind = blend.Kind, CreatedBy = adminId, CreatedAt = now, UpdatedAt = now
        };
        await AssignRecipesAsync(experiment, baseGlaze, blend, cancellationToken);
        experiment.BlendJson = JsonSerializer.Serialize(blend, Json);
        db.Experiments.Add(experiment);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Admin {AdminId} set up a {Kind} blend {ExperimentId} on {Base} for {UserId}: {Cups} cups, {Stages} stages", adminId, blend.Kind, experiment.Id,
            baseGlaze.Code, participant.Id, blend.Cups.Count, blend.Stages.Count + 1);
        return await GetAsync(experiment.Id, null, cancellationToken);
    }

    /// <summary>
    /// A new design for a blend. Every step whose mix stays the same keeps its recipe (and whether it's mixed); the others
    /// lose their own recipes (deleted, their codes stay taken) and get new ones. A step already mixed can't change, so
    /// once cups are mixed only the stages nobody has started can be changed, added or removed.
    /// </summary>
    private async Task ReplaceBlendAsync(Experiment experiment, BlendInput input, Guid adminId, CancellationToken cancellationToken)
    {
        RequireBlend(experiment);
        var old = BlendOf(experiment);
        var blend = NewBlend(input);
        var now = DateTimeOffset.UtcNow;
        var gone = new List<Guid>();
        for (var stage = 0; stage <= old.Stages.Count; stage++)
        {
            var kept = SameStep(old, blend, stage);
            for (var c = 0; c < old.Cups.Count; c++)
            {
                var step = old.Cups[c].Steps[stage];
                if (kept)
                {
                    blend.Cups[c].Steps[stage] = step;
                    continue;
                }
                if (step.MixedAt is not null)
                    throw ApiProblems.Conflict("blend_started", $"Stage {stage + 1} of cup {old.Cups[c].Number} is already mixed, so it stays as it is. Change only the stages nobody has started.");
                if (!step.Reused && step.RecipeId is { } id) gone.Add(id);
            }
        }
        // The cups keep what is in them while their mixed steps stay.
        for (var c = 0; c < blend.Cups.Count && c < old.Cups.Count; c++)
            if (blend.Cups[c].Steps[0].MixedAt is not null) (blend.Cups[c].Dry, blend.Cups[c].Wet) = (old.Cups[c].Dry, old.Cups[c].Wet);
        foreach (var recipe in await db.Recipes.Where(r => gone.Contains(r.Id)).ToListAsync(cancellationToken))
            await labCodes.DeleteRecipeAsync(recipe, adminId, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken); // so the deleted recipes aren't offered for reuse
        await AssignRecipesAsync(experiment, experiment.BaseGlaze, blend, cancellationToken);
        experiment.Kind = blend.Kind;
        experiment.CupCount = blend.Cups.Count;
        experiment.BlendJson = JsonSerializer.Serialize(blend, Json);
    }

    /// <summary>
    /// The grams of the corner materials weighed into a cup on top of its dry base (none at 100% base materials, where
    /// the dry glaze is the materials themselves).
    /// </summary>
    private static double CornerGrams(Experiment e, BlendState blend, BlendCup cup) =>
        IsWhole(blend) ? 0 : cup.Percents.Sum(p => RecipeAmount(blend, p)) * e.DryGrams / 100;

    /// <summary>Glaze one dipped tile takes out of a cup (the line blend's placeholder), times one tile per clay body.</summary>
    private static double GramsPerDip(Experiment e) => PlaceholderGramsPerTile * Math.Max(1, (JsonSerializer.Deserialize<List<string>>(e.ClayBodiesJson, Json) ?? []).Distinct().Count());

    /// <summary>
    /// A cup as it will be before each stage, from what is in it now: the dry base left and the grams of each later
    /// stage's colorant to add (a fixed % of that dry base). Dipping takes the same grams of glaze each time.
    /// </summary>
    private static List<(double Dry, double Add)> Plan(Experiment e, BlendState blend, BlendCup cup)
    {
        var used = GramsPerDip(e);
        var plan = new List<(double, double)>();
        double dry, wet;
        if (cup.Dry is { } d && cup.Wet is { } w) (dry, wet) = (d, w);
        else
        {
            // Not mixed yet: stage 1 as it will be mixed, then dipped.
            (dry, wet) = (e.DryGrams, e.DryGrams + e.WaterGrams + CornerGrams(e, blend, cup));
            var r = wet > 0 ? Math.Max(0, wet - used) / wet : 0;
            (dry, wet) = (dry * r, wet * r);
        }
        var done = cup.Steps.Skip(1).TakeWhile(s => s.MixedAt is not null).Count();
        for (var i = 0; i < blend.Stages.Count; i++)
        {
            if (i < done) { plan.Add((cup.Steps[i + 1].DryBefore ?? dry, cup.Steps[i + 1].Added ?? 0)); continue; }
            var add = dry * blend.Stages[i].Percent / 100;
            plan.Add((dry, add));
            wet += add;
            var r = wet > 0 ? Math.Max(0, wet - used) / wet : 0;
            (dry, wet) = (dry * r, wet * r);
        }
        return plan;
    }

    /// <summary>
    /// The participant has mixed the cup's stage (stage 1: the cup mixed fresh; later stages: the colorant added to what
    /// is left) and dipped its tiles: one tile task per clay body, already made, waiting for the admin's check and then a
    /// photo, as with the line blend. A stage needs the one before it in that cup. Saying it twice changes nothing.
    /// </summary>
    public async Task<ExperimentDto> MixCupAsync(Guid id, int cupNumber, Guid userId, bool isAdmin, CancellationToken cancellationToken, int stage = 1)
    {
        var experiment = await FindAsync(id, isAdmin ? null : userId, cancellationToken);
        RequireBlend(experiment);
        var blend = BlendOf(experiment);
        var cup = blend.Cups.FirstOrDefault(c => c.Number == cupNumber) ?? throw ApiProblems.Validation("cup", $"There is no cup {cupNumber} in this blend.");
        if (stage < 1 || stage > cup.Steps.Count) throw ApiProblems.Validation("stage", $"This blend has stages 1 to {cup.Steps.Count}.");
        var step = cup.Steps[stage - 1];
        if (step.MixedAt is not null) return await GetAsync(id, null, cancellationToken);
        if (stage > 1 && cup.Steps[stage - 2].MixedAt is null)
            throw ApiProblems.Conflict("stage_before_open", $"Cup {cupNumber} needs stage {stage - 1} first.");
        if (step.RecipeId is not { } recipeId) throw ApiProblems.Conflict("cup_without_recipe", $"Cup {cupNumber} has no recipe code for stage {stage} yet.");

        var now = DateTimeOffset.UtcNow;
        var used = GramsPerDip(experiment);
        if (stage == 1)
        {
            var wet = experiment.DryGrams + experiment.WaterGrams + CornerGrams(experiment, blend, cup);
            var r = wet > 0 ? Math.Max(0, wet - used) / wet : 0;
            (cup.Dry, cup.Wet) = (experiment.DryGrams * r, wet * r);
        }
        else
        {
            var add = (cup.Dry ?? 0) * blend.Stages[stage - 2].Percent / 100;
            (step.DryBefore, step.WetBefore, step.Added) = (cup.Dry, cup.Wet, add);
            var wet = (cup.Wet ?? 0) + add;
            var r = wet > 0 ? Math.Max(0, wet - used) / wet : 0;
            (cup.Dry, cup.Wet) = ((cup.Dry ?? 0) * r, wet * r);
        }
        var what = stage == 1 ? $"cup {cup.Number}" : $"cup {cup.Number}, stage {stage}";
        foreach (var clayBody in (JsonSerializer.Deserialize<List<string>>(experiment.ClayBodiesJson, Json) ?? []).Distinct())
        {
            var task = new TileTask
            {
                Id = Guid.CreateVersion7(), RecipeId = recipeId, ClayBody = clayBody, AssignedUserId = experiment.ParticipantUserId, AssignedAt = experiment.CreatedAt,
                StartedAt = now, DoneAt = now, CreatedBy = userId, CreatedAt = now, UpdatedAt = now
            };
            task.Events.Add(TileTaskService.Event(task, TileTaskEventKind.Assigned, userId, now, toUserId: experiment.ParticipantUserId, note: $"{experiment.Name}, {what}"));
            task.Events.Add(TileTaskService.Event(task, TileTaskEventKind.MarkedDone, userId, now, note: $"Mixed and dipped from {what}"));
            db.TileTasks.Add(task);
            step.TaskIds.Add(task.Id);
        }
        step.MixedAt = now;
        step.MixedBy = userId;
        experiment.BlendJson = JsonSerializer.Serialize(blend, Json);
        experiment.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Blend {ExperimentId}: {What} ({Code}) mixed and dipped by {UserId}", experiment.Id, what, step.RecipeCode, userId);
        return await GetAsync(id, null, cancellationToken);
    }

    /// <summary>
    /// Takes back "mixed and dipped" said by mistake: its tiles are removed and the cup is as it was, as long as the
    /// admin hasn't checked one, none has a photo and the cup's next stage isn't mixed.
    /// </summary>
    public async Task<ExperimentDto> UnmixCupAsync(Guid id, int cupNumber, Guid userId, bool isAdmin, CancellationToken cancellationToken, int stage = 1)
    {
        var experiment = await FindAsync(id, isAdmin ? null : userId, cancellationToken);
        RequireBlend(experiment);
        var blend = BlendOf(experiment);
        var cup = blend.Cups.FirstOrDefault(c => c.Number == cupNumber) ?? throw ApiProblems.Validation("cup", $"There is no cup {cupNumber} in this blend.");
        if (stage < 1 || stage > cup.Steps.Count) throw ApiProblems.Validation("stage", $"This blend has stages 1 to {cup.Steps.Count}.");
        var step = cup.Steps[stage - 1];
        if (step.MixedAt is null) return await GetAsync(id, null, cancellationToken);
        if (stage < cup.Steps.Count && cup.Steps[stage].MixedAt is not null)
            throw ApiProblems.Conflict("stage_after_mixed", $"Cup {cupNumber}'s stage {stage + 1} is mixed, so stage {stage} stays. Take back stage {stage + 1} first.");
        var tasks = await db.TileTasks.Include(t => t.Events).Where(t => step.TaskIds.Contains(t.Id)).ToListAsync(cancellationToken);
        if (tasks.Any(t => t.ApprovedAt is not null) || await db.Uploads.AnyAsync(u => u.TileTaskId != null && step.TaskIds.Contains(u.TileTaskId.Value), cancellationToken))
            throw ApiProblems.Conflict("cup_checked", $"Cup {cupNumber}'s tiles are already checked or photographed, so it stays mixed.");
        db.TileTasks.RemoveRange(tasks);
        if (stage == 1) (cup.Dry, cup.Wet) = (null, null);
        else (cup.Dry, cup.Wet) = (step.DryBefore, step.WetBefore);
        (step.MixedAt, step.MixedBy, step.TaskIds, step.Added, step.DryBefore, step.WetBefore) = (null, null, [], null, null, null);
        experiment.BlendJson = JsonSerializer.Serialize(blend, Json);
        experiment.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return await GetAsync(id, null, cancellationToken);
    }

    private async Task<BlendDto> BlendDtoAsync(Experiment e, CancellationToken cancellationToken)
    {
        var blend = BlendOf(e);
        var mixers = blend.Cups.SelectMany(c => c.Steps).Where(s => s.MixedBy is not null).Select(s => s.MixedBy!.Value).Distinct().ToList();
        var names = mixers.Count == 0 ? [] : await db.Users.AsNoTracking().Where(u => mixers.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Username, cancellationToken);
        string? Who(BlendStep s) => s.MixedBy is { } by ? names.GetValueOrDefault(by) : null;
        var cups = blend.Cups.Select(c =>
        {
            var first = c.Steps[0];
            var plan = Plan(e, blend, c);
            var later = blend.Stages.Select((s, i) => new BlendCupStageDto(i + 2, s.Material, s.Percent, Grams(plan[i].Add), c.Steps[i + 1].RecipeId, c.Steps[i + 1].RecipeCode,
                c.Steps[i + 1].RecipeName, c.Steps[i + 1].Reused, c.Steps[i + 1].MixedAt, Who(c.Steps[i + 1]))).ToList();
            return new BlendCupDto(c.Number, c.Row, c.Column,
                blend.Materials.Select((m, i) => (m, p: c.Percents[i])).Where(x => x.p > 0).Select(x => new BlendShareDto(x.m, x.p, Grams(e.DryGrams * RecipeAmount(blend, x.p) / 100))).ToList(),
                first.RecipeId, first.RecipeCode, first.RecipeName, first.Reused, first.MixedAt, Who(first), later);
        }).ToList();
        var stages = blend.Stages.Select((s, i) => new BlendStageDto(i + 2, s.Material, s.Percent, blend.Cups.Count(c => c.Steps[i + 1].MixedAt is not null))).ToList();
        return new BlendDto(blend.Kind, blend.Materials, blend.TotalPercent, blend.Size, cups, blend.Cups.Count(c => c.Steps[0].MixedAt is not null), stages, blend.Applies, IsWhole(blend));
    }
}
