namespace Glazion.Api.Experiments;

// Shapes match @glazion/types (Experiment*). docs/cup-experiments.md.

/// <summary>
/// One stage as set up: material, mode ("variable" = Series or "constant" = Fixed), and its amounts in % of the dry
/// base. Every stage is one round across the cups: a Series gives cup n start + step × (n − 1) %, a Fixed one the
/// constant % in every cup. levels is ignored (older data).
/// </summary>
public sealed record ExperimentStageInput(string? Material, string? Mode, double? Start, double? Step, int? Levels, double? Constant);

/// <summary>
/// A new experiment for one participant on one base. cups: 1–20 (10 by default). dryGrams/waterGrams per cup (100 g and
/// 60 g). tilesPerStep: dipped after every change (3). clayBodies: the clay bodies of those tiles, one tile task per
/// distinct one (all three by default; one clay body means every tile is that clay). minReserveGrams: a cup asks for
/// fresh glaze when the next dip would leave less (10 g). stages: 1–10 (raised from 5, 2026-11-22).
/// </summary>
public sealed record CreateExperimentRequest(string? Name, string? BaseCode, Guid ParticipantUserId, int? Cups, double? DryGrams, double? WaterGrams,
    int? TilesPerStep, IReadOnlyList<string>? ClayBodies, double? MinReserveGrams, IReadOnlyList<ExperimentStageInput>? Stages, BlendInput? Blend = null);

/// <summary>
/// A triaxial or quadriaxial blend instead of colorant stages (2026-11-27). kind: "triaxial" (three materials: top,
/// bottom left, bottom right) or "quadriaxial" (four: top left, top right, bottom left, bottom right). totalPercent: the
/// materials together in every cup, in % of the dry base. size: rows of the triangle (3–15) or the side of the square
/// (3–10). stages: stage 2 onwards, each a colorant added at a fixed % to every cup after the stage before is dipped
/// (2026-11-27: later stages are fixed, never a series). Every cup gets its recipe code for every stage when the experiment
/// is created; a mix the base already has takes that recipe instead of a new one.
/// </summary>
/// <remarks>
/// applies (2026-11-27): "colorants" (the default) puts colorants in the corners, on top of the base; "materials" puts
/// base materials there. For materials, totalPercent is the share of the glaze the corner materials make up: at 100 they
/// are the whole glaze (none of the base); below, the rest of the base keeps its own proportions in the other part, so a
/// cup is the base plus each material's grams per 100 g of base. A materials blend has no later stages.
/// </remarks>
public sealed record BlendInput(string? Kind, IReadOnlyList<string>? Materials, double? TotalPercent, int? Size, IReadOnlyList<BlendStageInput>? Stages = null, string? Applies = null);

/// <summary>A later stage of a blend: the colorant and the % of the dry base added to every cup.</summary>
public sealed record BlendStageInput(string? Material, double? Percent);

/// <summary>
/// Only what is sent changes. stages replaces the list; a stage whose first step was started can't change (only gain
/// levels). cups, dryGrams, waterGrams and participantUserId: only before the first step (the cups are mixed then).
/// </summary>
/// <remarks>For a blend: blend replaces it (new recipe codes) until its first cup is mixed.</remarks>
public sealed record UpdateExperimentRequest(string? Name, IReadOnlyList<ExperimentStageInput>? Stages, int? TilesPerStep, IReadOnlyList<string>? ClayBodies, double? MinReserveGrams,
    int? Cups = null, double? DryGrams = null, double? WaterGrams = null, Guid? ParticipantUserId = null, BlendInput? Blend = null);

/// <summary>
/// The cup experiment registered with a base (the Register base form): each colorant row is a stage. Stage 1 sets the
/// cups (cups: one per amount, 1–20). The rest as in CreateExperimentRequest; name defaults to the base's name.
/// </summary>
public sealed record BaseExperimentRequest(Guid ParticipantUserId, int? Cups, double? DryGrams, double? WaterGrams, int? TilesPerStep, IReadOnlyList<string>? ClayBodies,
    double? MinReserveGrams, IReadOnlyList<ExperimentStageInput>? Stages, string? Name = null, BlendInput? Blend = null);

/// <summary>
/// The stage is done and its tiles dipped. Optionally which cup was weighed and how much wet glaze is left in it, in grams
/// (the cup's own weight taken off); without it, a placeholder amount per tile is taken out of every cup.
/// </summary>
public sealed record DippedRequest(int? CupNumber = null, double? WetGrams = null);

/// <summary>Fresh glaze poured into a cup that ran low: its dry base and water, in grams.</summary>
public sealed record RefillRequest(double DryGrams, double WaterGrams);

public sealed record ExperimentStageDto(int Index, int Number, string Material, string Mode, double Start, double Step, int Levels, double Constant,
    string Summary, int StepsTotal, int StepsDone, bool Editable);

/// <summary>A material in a cup: grams now, and its % of the dry base (the recipe in the cup).</summary>
public sealed record CupMaterialDto(string Material, double Grams, double Percent);

public sealed record ExperimentCupDto(int Number, double DryGrams, double WaterGrams, double WetGrams, IReadOnlyList<CupMaterialDto> Materials, bool NeedsGlaze);

/// <summary>
/// One cup in a step. Mix: the % it should hold (targetPercent), the grams to add, the wet glaze before dipping, and the
/// recipe its tiles are (code written on the back). skipped: the cup was too low and left out. Refill: the fresh glaze
/// and the grams of each earlier material added to it.
/// </summary>
public sealed record StepCupDto(int Number, double? TargetPercent, double? AddGrams, double? WetBeforeGrams, double? WetAfterGrams, Guid? RecipeId, string? RecipeCode,
    string? RecipeName, bool Skipped, double? FreshDryGrams = null, double? FreshWaterGrams = null, IReadOnlyList<CupMaterialDto>? RefillAdds = null);

/// <summary>
/// A step. stageNumber/level/levels: "Stage 3, level 2 of 4". started: materials are being added (codes given);
/// dippedAt: tiles dipped and a cup weighed. Without an id it is the next step, not started yet (a preview).
/// </summary>
public sealed record ExperimentStepDto(Guid? Id, string Kind, int? StageIndex, int? StageNumber, int? Level, int? Levels, string? Material, string? Mode,
    IReadOnlyList<StepCupDto> Cups, DateTimeOffset? StartedAt, DateTimeOffset? DippedAt, int? WeighedCup, double? WeighedGrams, double? Retention, string? ActorUsername);

public sealed record ExperimentProgressDto(int StepsDone, int StepsTotal, int Recipes, int Tiles);

/// <summary>
/// An experiment with where it has got to. current: the open step (started, not yet dipped) or, when none is open, the
/// next one as a preview; null when every step is done. history: every step done, newest last.
/// </summary>
/// <remarks>
/// kind: "line" (colorant stages, the cups topped up stage by stage), "triaxial" or "quadriaxial" (blend: every cup mixed
/// fresh). A blend has no stages, cups or steps; its cups are in blend. Progress for a blend: stepsDone/stepsTotal are the
/// cups mixed and all the cups, tiles the tile tasks made.
/// </remarks>
public sealed record ExperimentDto(Guid Id, string Name, string BaseCode, string? BaseName, Guid ParticipantUserId, string ParticipantUsername, string? ParticipantDisplayName,
    string? ParticipantCode, int CupCount, double DryGrams, double WaterGrams, int TilesPerStep, IReadOnlyList<string> ClayBodies, double MinReserveGrams,
    IReadOnlyList<ExperimentStageDto> Stages, IReadOnlyList<ExperimentCupDto> Cups, ExperimentStepDto? Current, IReadOnlyList<ExperimentStepDto> History,
    ExperimentProgressDto Progress, bool Finished, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? DeletedAt, string Kind = BlendMath.Line, BlendDto? Blend = null);

/// <summary>A material in a blend cup: its % of the dry base and the grams to weigh for the cup's dry glaze.</summary>
public sealed record BlendShareDto(string Material, double Percent, double Grams);

/// <summary>
/// A cup of a blend, row by row from the top (row and column from 1). materials: only those in it (a corner holds one).
/// reused: the base already had this mix, so the cup takes that recipe. mixedAt: mixed and its tiles dipped.
/// </summary>
/// <remarks>The recipe, mixedAt and the rest are stage 1's; stages: the cup at stage 2 onwards.</remarks>
public sealed record BlendCupDto(int Number, int Row, int Column, IReadOnlyList<BlendShareDto> Materials, Guid? RecipeId, string? RecipeCode, string? RecipeName, bool Reused,
    DateTimeOffset? MixedAt, string? MixedByUsername, IReadOnlyList<BlendCupStageDto>? Stages = null);

/// <summary>
/// A cup at a later stage: the colorant and % added, the grams to add (worked out from the glaze left in the cup; the
/// grams added once mixed), and the recipe it makes.
/// </summary>
public sealed record BlendCupStageDto(int Stage, string Material, double Percent, double AddGrams, Guid? RecipeId, string? RecipeCode, string? RecipeName, bool Reused,
    DateTimeOffset? MixedAt, string? MixedByUsername);

/// <summary>A later stage of a blend and how many cups have it mixed.</summary>
public sealed record BlendStageDto(int Number, string Material, double Percent, int Mixed);

/// <summary>
/// A triaxial or quadriaxial blend: materials in corner order (see BlendInput), the total %, the size, its cups, how many
/// have stage 1 mixed, and its later stages.
/// </summary>
/// <remarks>applies: "colorants" or "materials"; wholeGlaze: a materials blend at 100%, no base in the cups. For materials, a cup's percent is its share of the glaze.</remarks>
public sealed record BlendDto(string Kind, IReadOnlyList<string> Materials, double TotalPercent, int Size, IReadOnlyList<BlendCupDto> Cups, int Mixed,
    IReadOnlyList<BlendStageDto>? Stages = null, string Applies = "colorants", bool WholeGlaze = false);
