using Glazion.Api.Email;
using Glazion.Api.Contracts;
using Glazion.Api.Data;
using Glazion.Api.Domain;
using Glazion.Api.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;

namespace Glazion.Api.Controllers;

[ApiController]
[Route("api/v2/admin/uploads")]
[Authorize(Roles = "Admin")]
public sealed class AdminUploadsController(GlazionDbContext db, IR2ObjectStorage storage, ImageApprovalService approvals) : ControllerBase
{
    /// <summary>Photos sent or decided (in review or approved), without a defect note (2026-11-24: so the admin sees what still needs one).</summary>
    private static readonly UploadStatus[] Noteworthy =
        [UploadStatus.Uploaded, UploadStatus.Validating, UploadStatus.NeedsReview, UploadStatus.Approved, UploadStatus.Indexing, UploadStatus.Indexed];

    /// <param name="noNote">True: only photos in review or approved whose glaze defect has no note.</param>
    [HttpGet]
    public Task<PagedResult<AdminUploadDto>> List([FromQuery] string? cursor, [FromQuery] int? pageSize, [FromQuery] UploadStatus? status, [FromQuery] Guid? ownerUserId, CancellationToken cancellationToken,
        [FromQuery] bool noNote = false)
    {
        var query = db.Uploads.AsNoTracking().Include(x => x.ImageAsset).Include(x => x.Recipe).Include(x => x.OwnerUser).Include(x => x.TileTask).ThenInclude(x => x!.AssignedUser).AsSplitQuery().AsQueryable();
        if (status is not null) query = query.Where(x => x.Status == status);
        if (noNote) query = query.Where(x => Noteworthy.Contains(x.Status) && (x.DefectNote == null || x.DefectNote == ""));
        if (ownerUserId is not null) query = query.Where(x => x.OwnerUserId == ownerUserId);
        return Paging.PageAsync(query.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id), cursor, pageSize, async rows =>
        {
            var result = new List<AdminUploadDto>(rows.Count);
            foreach (var u in rows)
            {
                var visible = UploadContentTypes.HasObject(u.Status);
                var url = visible ? await storage.CreateGetUrlAsync(u.ObjectKey, cancellationToken) : null;
                var thumbnail = visible ? await UploadContentTypes.ThumbnailUrlAsync(u, storage, cancellationToken) : null;
                var back = visible ? await UploadContentTypes.BackUrlAsync(u, storage, cancellationToken) : null;
                result.Add(new AdminUploadDto(u.Id, u.OwnerUserId, u.OwnerUser?.Username, u.CaptureCodeId, u.Status, u.ObjectKey, u.OriginalFileName, u.ContentType,
                    u.DeclaredSizeBytes, u.ActualSizeBytes, u.FailureReason, u.ReviewNote, u.CreatedAt, u.UploadedAt, u.ReviewedAt, url,
                    u.RecipeId, u.Recipe?.Name, u.Recipe?.Code, u.ImageAsset?.Id, u.ImageAsset?.QualityStatus, thumbnail, u.ImageAsset?.ClayBody ?? u.ClayBody, back, u.TileTask?.AssignedUser?.Username,
                    u.ImageAsset?.ClayBodies() ?? UploadClayBodies(u), u.SetId, u.ImageAsset?.GlazeDefect ?? u.GlazeDefect, u.ImageAsset?.DefectNote ?? u.DefectNote));
            }
            return (IReadOnlyList<AdminUploadDto>)result;
        }, cancellationToken);
    }

    /// <summary>
    /// Approval requires the worker to have inspected the object; it may attach the recipe the curator confirms and queues indexing.
    /// A photo of a set (the tiles together, the single tile front and back) is approved with the set's other photos
    /// waiting for review or rejected ("approve instead" changes the set's decision); one still being checked holds the
    /// set back. A photo not sent yet is left for later.
    /// </summary>
    [HttpPost("{uploadId:guid}/approve")]
    public async Task<IActionResult> Approve(Guid uploadId, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ApproveUploadRequest? request, CancellationToken cancellationToken)
    {
        await ApproveOneAsync(uploadId, request, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Approves several photos at once (2026-11-24: mass approve), each as one approval would, its set with it. A photo
    /// that can't be approved (still being checked, failed its checks, gone) is skipped with the reason; the rest go ahead.
    /// </summary>
    [HttpPost("approve")]
    public async Task<ActionResult<ApproveUploadsResponse>> ApproveMany(ApproveUploadsRequest request, CancellationToken cancellationToken)
    {
        var ids = (request.UploadIds ?? []).Distinct().ToList();
        if (ids.Count == 0) throw ApiProblems.Validation("uploadIds", "Choose at least one photo.");
        if (ids.Count > 200) throw ApiProblems.Validation("uploadIds", "Approve at most 200 photos at a time.");
        var approved = new HashSet<Guid>();
        var skipped = new List<SkippedUpload>();
        foreach (var id in ids)
        {
            if (approved.Contains(id)) continue; // approved with its set already
            try { approved.UnionWith(await ApproveOneAsync(id, null, cancellationToken)); }
            catch (ApiProblemException ex) { skipped.Add(new SkippedUpload(id, ex.Message)); }
            db.ChangeTracker.Clear();
        }
        return Ok(new ApproveUploadsResponse(approved.ToList(), skipped));
    }

    /// <summary>Approves the upload and its set's others waiting; the ids approved.</summary>
    private async Task<IReadOnlyList<Guid>> ApproveOneAsync(Guid uploadId, ApproveUploadRequest? request, CancellationToken cancellationToken)
    {
        var upload = await db.Uploads.AsNoTracking().SingleOrDefaultAsync(x => x.Id == uploadId, cancellationToken) ?? throw ApiProblems.NotFound("Upload");
        var asset = await ImageApprovalService.ForApproval(db).SingleOrDefaultAsync(x => x.UploadId == uploadId, cancellationToken);
        if (asset is null)
            throw ApiProblems.Conflict("not_ready_for_review", upload.Status == UploadStatus.AwaitingUpload ? "This upload has not been completed yet." : "The photo is still being checked. Approve it once validation has finished.");
        var others = await OthersInSetAsync(upload, [UploadStatus.Uploaded, UploadStatus.Validating, UploadStatus.NeedsReview, UploadStatus.Rejected], cancellationToken);
        if (others.Any(x => x.Status is UploadStatus.Uploaded or UploadStatus.Validating))
            throw ApiProblems.Conflict("not_ready_for_review", "Another photo of this set is still being checked. Approve the set once it has finished.");
        var outcome = await approvals.ApproveAsync(asset, User.GetUserId(), request?.RecipeId, request?.Note, cancellationToken);
        if (!outcome.Succeeded) throw outcome.ToProblem();
        var done = new List<Guid> { uploadId };
        foreach (var other in others)
        {
            var otherAsset = await ImageApprovalService.ForApproval(db).SingleOrDefaultAsync(x => x.UploadId == other.Id, cancellationToken);
            if (otherAsset is null || otherAsset.QualityStatus == QualityStatus.Failed) continue;
            var next = await approvals.ApproveAsync(otherAsset, User.GetUserId(), request?.RecipeId, null, cancellationToken);
            if (!next.Succeeded) throw next.ToProblem();
            done.Add(other.Id);
        }
        return done;
    }

    /// <summary>
    /// Corrects the glaze defect of a photo and/or its note, for the other photos of its set too: the defect belongs to
    /// the tiles, so the set says one thing. Left out, each stays as it is; a blank note clears it. The image's record
    /// changes with it; search shows it from the next search on.
    /// </summary>
    [HttpPut("{uploadId:guid}/glaze-defect")]
    public async Task<IActionResult> SetGlazeDefect(Guid uploadId, SetGlazeDefectRequest request, CancellationToken cancellationToken)
    {
        if (request.GlazeDefect is null && request.Note is null)
            throw ApiProblems.Validation("glazeDefect", "Send the glaze defect, the note, or both.");
        string? defect = null;
        if (request.GlazeDefect is not null && (!GlazeDefects.TryNormalize(request.GlazeDefect, out defect) || defect is null))
            throw ApiProblems.Validation("glazeDefect", $"Glaze defect must be one of {GlazeDefects.Choices}.");
        string? note = null;
        if (request.Note is not null && !GlazeDefects.TryNormalizeNote(request.Note, out note))
            throw ApiProblems.Validation("note", $"Keep the note to {GlazeDefects.MaxNoteLength} characters.");
        var upload = await db.Uploads.AsNoTracking().SingleOrDefaultAsync(x => x.Id == uploadId, cancellationToken) ?? throw ApiProblems.NotFound("Upload");
        var ids = upload.SetId is { } setId
            ? await db.Uploads.Where(x => x.SetId == setId && x.Status != UploadStatus.Cancelled).Select(x => x.Id).ToListAsync(cancellationToken)
            : [upload.Id];
        var now = DateTimeOffset.UtcNow;
        foreach (var u in await db.Uploads.Where(x => ids.Contains(x.Id)).ToListAsync(cancellationToken))
        {
            if (defect is not null) u.GlazeDefect = defect;
            if (request.Note is not null) u.DefectNote = note;
            u.ConcurrencyStamp = Guid.NewGuid();
        }
        foreach (var a in await db.ImageAssets.Where(x => x.UploadId != null && ids.Contains(x.UploadId.Value)).ToListAsync(cancellationToken))
        {
            if (defect is not null) a.GlazeDefect = defect;
            if (request.Note is not null) a.DefectNote = note;
            a.UpdatedAt = now;
            a.ConcurrencyStamp = Guid.NewGuid();
        }
        await db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    /// <summary>The set's other uploads in these states (none for a photo taken on its own).</summary>
    private async Task<List<Upload>> OthersInSetAsync(Upload upload, UploadStatus[] states, CancellationToken cancellationToken) =>
        upload.SetId is { } setId
            ? await db.Uploads.AsNoTracking().Where(x => x.SetId == setId && x.Id != upload.Id && states.Contains(x.Status)).ToListAsync(cancellationToken)
            : [];

    /// <summary>
    /// Rejecting a photo of a set rejects the set's other photos, waiting or approved ("reject instead" changes the
    /// set's decision and takes it out of search), so the set is taken again as one.
    /// </summary>
    [HttpPost("{uploadId:guid}/reject")]
    public async Task<IActionResult> Reject(Guid uploadId, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RejectUploadRequest? request, CancellationToken cancellationToken)
    {
        var first = await db.Uploads.AsNoTracking().SingleOrDefaultAsync(x => x.Id == uploadId, cancellationToken) ?? throw ApiProblems.NotFound("Upload");
        var waiting = await OthersInSetAsync(first, [UploadStatus.AwaitingUpload, UploadStatus.Uploaded, UploadStatus.Validating, UploadStatus.NeedsReview,
            UploadStatus.Approved, UploadStatus.Indexing, UploadStatus.Indexed], cancellationToken);
        await RejectOneAsync(uploadId, request, notify: true, cancellationToken);
        foreach (var other in waiting) await RejectOneAsync(other.Id, request, notify: false, cancellationToken);
        return NoContent();
    }

    private async Task RejectOneAsync(Guid uploadId, RejectUploadRequest? request, bool notify, CancellationToken cancellationToken)
    {
        var asset = await ImageApprovalService.ForApproval(db).SingleOrDefaultAsync(x => x.UploadId == uploadId, cancellationToken);
        if (asset is not null)
        {
            var outcome = await approvals.RejectAsync(asset, User.GetUserId(), request?.Reason, cancellationToken);
            if (!outcome.Succeeded) throw outcome.ToProblem();
            if (notify && this.Notify() is { } notifier) await notifier.SafelyAsync(() => notifier.PhotoRejectedAsync(uploadId, cancellationToken));
            return;
        }
        // No asset yet (never completed): reject the bare upload row.
        var upload = await db.Uploads.SingleOrDefaultAsync(x => x.Id == uploadId, cancellationToken) ?? throw ApiProblems.NotFound("Upload");
        if (upload.Status is UploadStatus.Rejected) return;
        if (upload.Status is UploadStatus.Approved or UploadStatus.Indexing or UploadStatus.Indexed or UploadStatus.Cancelled)
            throw ApiProblems.Conflict("invalid_upload_state", $"This upload is {upload.Status} and cannot be rejected.");
        upload.Status = UploadStatus.Rejected;
        upload.ReviewNote = ImageApprovalService.RejectionNote(request?.Reason);
        upload.ReviewedAt = DateTimeOffset.UtcNow;
        upload.ReviewedBy = User.GetUserId();
        upload.ConcurrencyStamp = Guid.NewGuid();
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Every clay body in an upload's photo: its own, then the tiles taken with it.</summary>
    internal static IReadOnlyList<string> UploadClayBodies(Upload u) =>
        u.ClayBody is null ? u.ExtraClayBodies : [u.ClayBody, .. u.ExtraClayBodies.Where(c => c != u.ClayBody)];
}
