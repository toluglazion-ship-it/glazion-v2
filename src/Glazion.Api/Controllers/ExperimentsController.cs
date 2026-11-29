using Glazion.Api.Email;
using Glazion.Api.Data;
using Glazion.Api.Domain;
using Glazion.Api.Experiments;
using Glazion.Api.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Glazion.Api.Controllers;

/// <summary>Cup experiments, set up and watched by an admin (docs/cup-experiments.md). The admin can also do the participant's steps.</summary>
[ApiController]
[Route("api/v2/admin/experiments")]
[Authorize(Roles = "Admin")]
public sealed class AdminExperimentsController(ExperimentService experiments, GlazionDbContext db) : ControllerBase
{
    /// <summary>Newest first (at most 200). participantUserId: one participant's. baseCode: those of one base (its stages, in the base form). deleted=true: the deleted ones, to restore.</summary>
    [HttpGet]
    public Task<IReadOnlyList<ExperimentDto>> List([FromQuery] Guid? participantUserId, [FromQuery] bool? deleted, CancellationToken cancellationToken, [FromQuery] string? baseCode = null) =>
        experiments.ListAsync(participantUserId, deleted == true, cancellationToken, baseCode);

    [HttpGet("{id:guid}")]
    public Task<ExperimentDto> Get(Guid id, CancellationToken cancellationToken) => experiments.GetAsync(id, null, cancellationToken);

    [HttpPost]
    public async Task<ActionResult<ExperimentDto>> Create(CreateExperimentRequest request, CancellationToken cancellationToken)
    {
        var created = await experiments.CreateAsync(request, User.GetUserId(), cancellationToken);
        if (this.Notify() is { } notify) await notify.SafelyAsync(() => notify.ExperimentAssignedAsync(created, cancellationToken));
        return Created($"/api/v2/admin/experiments/{created.Id}", created);
    }

    /// <summary>Name, the stages not started yet (a started one can only gain levels), the tiles per step and their clay bodies, the reserve; before the first step also the cups, the glaze in them and who mixes them.</summary>
    [HttpPatch("{id:guid}")]
    public async Task<ExperimentDto> Update(Guid id, UpdateExperimentRequest request, CancellationToken cancellationToken)
    {
        var before = await experiments.GetAsync(id, null, cancellationToken);
        var updated = await experiments.UpdateAsync(id, request, cancellationToken, User.GetUserId());
        if (this.Notify() is { } notify)
            await notify.SafelyAsync(async () =>
            {
                if (before.ParticipantUserId != updated.ParticipantUserId)
                {
                    // Given to someone else: the new participant gets it, the old one hears it's gone.
                    await notify.ExperimentAssignedAsync(updated, cancellationToken);
                    if (await ParticipantAsync(before.ParticipantUserId, cancellationToken) is { } was) notify.ExperimentChanged(was, before, removed: true);
                }
                else if (!updated.Finished && WhatTheyMixChanged(before, updated) && await ParticipantAsync(updated.ParticipantUserId, cancellationToken) is { } user)
                    notify.ExperimentChanged(user, updated, removed: false);
            });
        return updated;
    }

    /// <summary>Takes it away from the participant; its recipes and tiles stay. Restorable.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<ExperimentDto> Delete(Guid id, CancellationToken cancellationToken)
    {
        var deleted = await experiments.DeleteAsync(id, false, cancellationToken);
        if (!deleted.Finished && this.Notify() is { } notify && await ParticipantAsync(deleted.ParticipantUserId, cancellationToken) is { } user)
            notify.ExperimentChanged(user, deleted, removed: true);
        return deleted;
    }

    private Task<AppUser?> ParticipantAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId && x.Status == AccountStatus.Active, cancellationToken);

    /// <summary>Stages, cups or the glaze in them changed: what the participant mixes is different. A new name or reserve isn't news.</summary>
    private static bool WhatTheyMixChanged(ExperimentDto before, ExperimentDto after) =>
        before.CupCount != after.CupCount || before.DryGrams != after.DryGrams || before.WaterGrams != after.WaterGrams || before.TilesPerStep != after.TilesPerStep
        || !before.ClayBodies.SequenceEqual(after.ClayBodies)
        || !before.Stages.Select(s => (s.Material, s.Mode, s.Start, s.Step, s.Levels, s.Constant)).SequenceEqual(after.Stages.Select(s => (s.Material, s.Mode, s.Start, s.Step, s.Levels, s.Constant)))
        || !(before.Blend?.Cups.Select(c => c.RecipeCode) ?? []).SequenceEqual(after.Blend?.Cups.Select(c => c.RecipeCode) ?? []);

    [HttpPost("{id:guid}/restore")]
    public Task<ExperimentDto> Restore(Guid id, CancellationToken cancellationToken) => experiments.DeleteAsync(id, true, cancellationToken);

    [HttpPost("{id:guid}/steps/start")]
    public Task<ExperimentDto> Start(Guid id, CancellationToken cancellationToken) => experiments.StartStepAsync(id, User.GetUserId(), true, cancellationToken);

    [HttpPost("{id:guid}/steps/cancel")]
    public Task<ExperimentDto> CancelStep(Guid id, CancellationToken cancellationToken) => experiments.CancelStepAsync(id, User.GetUserId(), true, cancellationToken);

    [HttpPost("{id:guid}/steps/dipped")]
    public Task<ExperimentDto> Dipped(Guid id, DippedRequest request, CancellationToken cancellationToken) => experiments.DippedAsync(id, request, User.GetUserId(), true, cancellationToken);

    [HttpPost("{id:guid}/cups/{cup:int}/refill")]
    public Task<ExperimentDto> Refill(Guid id, int cup, RefillRequest request, CancellationToken cancellationToken) =>
        experiments.RefillAsync(id, cup, request, User.GetUserId(), true, cancellationToken);

    /// <summary>A blend's cup mixed at a stage (?stage=, 1 by default) and its tiles dipped, for the participant or on their behalf.</summary>
    [HttpPost("{id:guid}/cups/{cup:int}/mixed")]
    public Task<ExperimentDto> CupMixed(Guid id, int cup, CancellationToken cancellationToken, [FromQuery] int stage = 1) =>
        experiments.MixCupAsync(id, cup, User.GetUserId(), true, cancellationToken, stage);

    /// <summary>Takes back a blend cup marked mixed by mistake, before its tiles are checked or photographed.</summary>
    [HttpPost("{id:guid}/cups/{cup:int}/unmixed")]
    public Task<ExperimentDto> CupUnmixed(Guid id, int cup, CancellationToken cancellationToken, [FromQuery] int stage = 1) =>
        experiments.UnmixCupAsync(id, cup, User.GetUserId(), true, cancellationToken, stage);
}

/// <summary>
/// The participant's own cup experiments (Capture app): start a step to see the grams for every cup and their codes,
/// dip, weigh one cup and say so; the next step opens straight away. Fresh glaze for a cup that ran low, with the admin.
/// </summary>
[ApiController]
[Route("api/v2/me/experiments")]
[Authorize]
public sealed class MyExperimentsController(ExperimentService experiments, GlazionDbContext db) : ControllerBase
{
    /// <summary>Newest first.</summary>
    [HttpGet]
    public async Task<IReadOnlyList<ExperimentDto>> List(CancellationToken cancellationToken)
    {
        var userId = User.GetUserId();
        var ids = await db.Experiments.AsNoTracking().Where(x => x.ParticipantUserId == userId && x.DeletedAt == null)
            .OrderByDescending(x => x.CreatedAt).Select(x => x.Id).ToListAsync(cancellationToken);
        var result = new List<ExperimentDto>();
        foreach (var id in ids) result.Add(await experiments.GetAsync(id, userId, cancellationToken));
        return result;
    }

    [HttpGet("{id:guid}")]
    public Task<ExperimentDto> Get(Guid id, CancellationToken cancellationToken) => experiments.GetAsync(id, User.GetUserId(), cancellationToken);

    [HttpPost("{id:guid}/steps/start")]
    public Task<ExperimentDto> Start(Guid id, CancellationToken cancellationToken) => experiments.StartStepAsync(id, User.GetUserId(), false, cancellationToken);

    [HttpPost("{id:guid}/steps/cancel")]
    public Task<ExperimentDto> CancelStep(Guid id, CancellationToken cancellationToken) => experiments.CancelStepAsync(id, User.GetUserId(), false, cancellationToken);

    [HttpPost("{id:guid}/steps/dipped")]
    public async Task<ExperimentDto> Dipped(Guid id, DippedRequest request, CancellationToken cancellationToken)
    {
        var result = await experiments.DippedAsync(id, request, User.GetUserId(), false, cancellationToken);
        // The step that finished a stage (or the whole base glaze) tells the admins.
        if (this.Notify() is { } notify && result.History.LastOrDefault() is { StageIndex: { } index }
            && result.Stages.FirstOrDefault(s => s.Index == index) is { } stage && stage.StepsDone >= stage.StepsTotal)
            await notify.SafelyAsync(() => notify.ExperimentProgressAsync(result, stage, cancellationToken));
        return result;
    }

    [HttpPost("{id:guid}/cups/{cup:int}/refill")]
    public Task<ExperimentDto> Refill(Guid id, int cup, RefillRequest request, CancellationToken cancellationToken) =>
        experiments.RefillAsync(id, cup, request, User.GetUserId(), false, cancellationToken);

    /// <summary>A blend's cup is mixed at a stage (?stage=, 1 by default) and its tiles dipped: they wait for the admin's check, then a photo. Saying it twice changes nothing.</summary>
    [HttpPost("{id:guid}/cups/{cup:int}/mixed")]
    public Task<ExperimentDto> CupMixed(Guid id, int cup, CancellationToken cancellationToken, [FromQuery] int stage = 1) =>
        experiments.MixCupAsync(id, cup, User.GetUserId(), false, cancellationToken, stage);

    /// <summary>Takes back "mixed" said by mistake, until the admin checks its tiles.</summary>
    [HttpPost("{id:guid}/cups/{cup:int}/unmixed")]
    public Task<ExperimentDto> CupUnmixed(Guid id, int cup, CancellationToken cancellationToken, [FromQuery] int stage = 1) =>
        experiments.UnmixCupAsync(id, cup, User.GetUserId(), false, cancellationToken, stage);
}
