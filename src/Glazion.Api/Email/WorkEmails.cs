using Glazion.Api.Data;
using Glazion.Api.Domain;
using Glazion.Api.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Glazion.Api.Email;

/// <summary>
/// The emails that come from the tasks' history and from time passing, rather than straight from a request:
/// <list type="bullet">
/// <item>what admins changed on a participant's tiles (changed, taken off, checked, given back), gathered into one
/// email once the admin has finished (a minute and a half without another change);</item>
/// <item>tiles a participant marked as made, to the admins, once the participant has stopped for a while;</item>
/// <item>reminders: tiles overdue, checked tiles waiting days for a photo, photos that never finished uploading or
/// failed their checks, base glaze steps left open; and the admins' morning summary.</item>
/// </list>
/// Each event is looked at once (TileTaskEvent.NotifiedAt) and each reminder sent once (EmailLog).
/// </summary>
public sealed class WorkEmails(GlazionDbContext db, Notifications notify, IOptions<EmailOptions> options, ILogger<WorkEmails> logger)
{
    /// <summary>How long after an admin's last change their changes are sent, so one action makes one email.</summary>
    public static readonly TimeSpan AdminQuiet = TimeSpan.FromSeconds(90);

    private static readonly TileTaskEventKind[] ForParticipant =
        [TileTaskEventKind.Updated, TileTaskEventKind.Cancelled, TileTaskEventKind.Reassigned, TileTaskEventKind.CompositionApproved, TileTaskEventKind.Restored];

    private EmailOptions O => options.Value;

    // ---- From the tasks' history ----

    public async Task ProcessTaskEventsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var pending = await db.TileTaskEvents.Where(e => e.NotifiedAt == null).OrderBy(e => e.At).Take(2000).ToListAsync(cancellationToken);
        if (pending.Count == 0) return;

        // Events nobody is emailed about (or that are emailed as they happen) are simply marked.
        foreach (var e in pending.Where(e => !ForParticipant.Contains(e.Kind) && e.Kind != TileTaskEventKind.MarkedDone)) e.NotifiedAt = now;

        var taskIds = pending.Select(e => e.TileTaskId).Distinct().ToList();
        var tasks = await db.TileTasks.AsNoTracking().Include(t => t.Recipe).Where(t => taskIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, cancellationToken);

        // To participants: grouped by who it's about. A reassignment is news to the one who lost the tile (the new one
        // was emailed when it happened).
        var forParticipants = pending.Where(e => ForParticipant.Contains(e.Kind))
            .GroupBy(e => e.Kind == TileTaskEventKind.Reassigned ? e.FromUserId ?? Guid.Empty : tasks.GetValueOrDefault(e.TileTaskId)?.AssignedUserId ?? Guid.Empty);
        foreach (var group in forParticipants)
        {
            if (group.Max(e => e.At) > now - AdminQuiet) continue; // the admin may still be going
            await SendChangesAsync(group.Key, group.ToList(), tasks, cancellationToken);
            foreach (var e in group) e.NotifiedAt = now;
        }

        // To admins: tiles made, per participant, once they've stopped marking for a while.
        var quiet = TimeSpan.FromMinutes(Math.Clamp(O.DoneQuietMinutes, 1, 120));
        foreach (var group in pending.Where(e => e.Kind == TileTaskEventKind.MarkedDone).GroupBy(e => e.ActorUserId))
        {
            if (group.Max(e => e.At) > now - quiet) continue;
            // Only those still waiting for a check: not undone, checked or cancelled since.
            var made = group.Select(e => tasks.GetValueOrDefault(e.TileTaskId)).OfType<TileTask>().DistinctBy(t => t.Id)
                .Where(t => t.DoneAt != null && t.ApprovedAt == null && t.CancelledAt == null).ToList();
            var participant = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == group.Key, cancellationToken);
            if (participant is not null && made.Count > 0) await notify.TilesMadeAsync(participant, made.Select(Notifications.TileOf).ToList(), cancellationToken);
            foreach (var e in group) e.NotifiedAt = now;
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task SendChangesAsync(Guid userId, List<TileTaskEvent> events, IReadOnlyDictionary<Guid, TileTask> tasks, CancellationToken cancellationToken)
    {
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId, cancellationToken);
        if (user is null || user.Status != AccountStatus.Active) return;

        // Per tile, what it ended up as: taken off beats changed; given back cancels a removal.
        var changed = new List<(Notifications.Tile, string)>();
        var removed = new List<(Notifications.Tile, string)>();
        var approved = new List<Notifications.Tile>();
        var restored = new List<Notifications.Tile>();
        foreach (var byTask in events.GroupBy(e => e.TileTaskId))
        {
            if (tasks.GetValueOrDefault(byTask.Key) is not { } task) continue;
            var tile = Notifications.TileOf(task);
            var ordered = byTask.OrderBy(e => e.At).ToList();
            var last = ordered.LastOrDefault(e => e.Kind != TileTaskEventKind.Updated) ?? ordered[^1];
            switch (last.Kind)
            {
                case TileTaskEventKind.Reassigned when task.AssignedUserId != userId && task.CancelledAt == null:
                    removed.Add((tile, string.IsNullOrWhiteSpace(last.Note) ? "Given to another participant" : $"Given to another participant: {last.Note}"));
                    break;
                case TileTaskEventKind.Cancelled when task.CancelledAt != null && task.AssignedUserId == userId:
                    removed.Add((tile, string.IsNullOrWhiteSpace(last.Note) ? "Withdrawn by your admin" : last.Note!));
                    break;
                case TileTaskEventKind.Restored when task.CancelledAt == null && task.AssignedUserId == userId:
                    restored.Add(tile);
                    break;
                case TileTaskEventKind.CompositionApproved when task.CancelledAt == null && task.AssignedUserId == userId && task.ApprovedAt != null:
                    approved.Add(tile);
                    break;
                case TileTaskEventKind.Updated when task.CancelledAt == null && task.AssignedUserId == userId:
                    var what = new List<string> { task.DueOn is { } due ? $"Due {due:d MMM yyyy}" : "No due date" };
                    if (!string.IsNullOrWhiteSpace(task.Note)) what.Add($"Note: {task.Note}");
                    changed.Add((tile, string.Join(" · ", what)));
                    break;
            }
        }
        notify.TileChanges(user, changed, removed, approved, restored);
    }

    // ---- Reminders ----

    /// <summary>Claims a reminder: true when it hasn't been sent before (and now counts as sent).</summary>
    private async Task<HashSet<string>> ClaimAsync(string kind, IEnumerable<string> keys, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var wanted = keys.Distinct().ToList();
        if (wanted.Count == 0) return [];
        var sent = await db.EmailLogs.AsNoTracking().Where(x => x.Kind == kind && wanted.Contains(x.Key)).Select(x => x.Key).ToListAsync(cancellationToken);
        var fresh = wanted.Except(sent).ToHashSet();
        foreach (var key in fresh) db.EmailLogs.Add(new EmailLog { Id = Guid.NewGuid(), Kind = kind, Key = key, SentAt = now });
        return fresh;
    }

    public async Task RemindAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!O.Reminders) return;
        var today = DateOnly.FromDateTime(now.UtcDateTime);

        // Overdue: still to make, past the due date (only recent ones: an old backlog isn't news).
        var overdue = await WithRecipesAsync(TileTaskService.WhereOverdue(TileTaskService.Rows(db.TileTasks), today)
            .Where(r => r.Task.DueOn >= today.AddDays(-14)), cancellationToken);
        var overdueFresh = await ClaimAsync("overdue", overdue.Select(t => $"{t.Id}:{t.DueOn:yyyy-MM-dd}"), now, cancellationToken);
        foreach (var group in overdue.Where(t => overdueFresh.Contains($"{t.Id}:{t.DueOn:yyyy-MM-dd}")).GroupBy(t => t.AssignedUserId))
            if (await ActiveAsync(group.Key, cancellationToken) is { } user)
                notify.OverdueReminder(user, group.Select(t => (Notifications.TileOf(t), t.DueOn!.Value)).ToList());

        // Checked and approved days ago, still no photo.
        var waitDays = Math.Clamp(O.PhotoReminderDays, 1, 30);
        var cutoff = now.AddDays(-waitDays);
        var waiting = await WithRecipesAsync(TileTaskService.Rows(db.TileTasks)
            .Where(r => r.Task.CancelledAt == null && r.Photo == null && r.Task.ApprovedAt != null && r.Task.ApprovedAt <= cutoff && r.Task.ApprovedAt > now.AddDays(-30)), cancellationToken);
        var waitingFresh = await ClaimAsync("photo_wait", waiting.Select(t => $"{t.Id}:{t.ApprovedAt!.Value.UtcTicks}"), now, cancellationToken);
        foreach (var group in waiting.Where(t => waitingFresh.Contains($"{t.Id}:{t.ApprovedAt!.Value.UtcTicks}")).GroupBy(t => t.AssignedUserId))
            if (await ActiveAsync(group.Key, cancellationToken) is { } user)
                notify.PhotoReminder(user, group.Select(Notifications.TileOf).ToList());

        // Photos started in Capture that never finished uploading (an hour to two days ago), unless sent again since.
        var stuck = await db.Uploads.AsNoTracking().Include(u => u.Recipe)
            .Where(u => (u.Status == UploadStatus.Created || u.Status == UploadStatus.AwaitingUpload) && u.CreatedAt <= now.AddHours(-1) && u.CreatedAt > now.AddDays(-2))
            .Where(u => !db.Uploads.Any(v => v.OwnerUserId == u.OwnerUserId && v.RecipeId == u.RecipeId && v.CreatedAt > u.CreatedAt && TileTaskService.Sent.Contains(v.Status)))
            .ToListAsync(cancellationToken);
        var stuckFresh = await ClaimAsync("upload_stuck", stuck.Select(u => u.Id.ToString()), now, cancellationToken);
        foreach (var upload in stuck.Where(u => stuckFresh.Contains(u.Id.ToString())).DistinctBy(u => (u.OwnerUserId, u.RecipeId)))
            if (await ActiveAsync(upload.OwnerUserId, cancellationToken) is { } user)
                notify.UploadStuck(user, upload.Recipe?.Code ?? upload.Recipe?.Name ?? "a tile");

        // Photos that arrived but failed the automatic checks.
        var failed = await db.Uploads.AsNoTracking().Include(u => u.Recipe)
            .Where(u => u.Status == UploadStatus.Failed && (u.UploadedAt ?? u.CreatedAt) > now.AddDays(-2)).ToListAsync(cancellationToken);
        var failedFresh = await ClaimAsync("upload_failed", failed.Select(u => u.Id.ToString()), now, cancellationToken);
        foreach (var upload in failed.Where(u => failedFresh.Contains(u.Id.ToString())))
            if (await ActiveAsync(upload.OwnerUserId, cancellationToken) is { } user)
                notify.UploadFailed(user, upload.Recipe?.Code ?? upload.Recipe?.Name ?? "a tile", upload.FailureReason, upload.Id);

        // Base glaze steps started two days or more ago and never dipped.
        var open = await db.ExperimentSteps.AsNoTracking().Include(s => s.Experiment).ThenInclude(x => x.BaseGlaze)
            .Where(s => s.DippedAt == null && s.StartedAt <= now.AddDays(-2) && s.StartedAt > now.AddDays(-14) && s.Experiment.DeletedAt == null)
            .ToListAsync(cancellationToken);
        var openFresh = await ClaimAsync("step_open", open.Select(s => s.Id.ToString()), now, cancellationToken);
        foreach (var step in open.Where(s => openFresh.Contains(s.Id.ToString())))
            if (await ActiveAsync(step.Experiment.ParticipantUserId, cancellationToken) is { } user)
                notify.StepReminder(user, step.Experiment.BaseGlaze.Code, step.Experiment.Name, step.ExperimentId);

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>The admins' morning summary, once a day at DigestHourUtc; nothing when nothing is waiting or stuck.</summary>
    public async Task SummaryAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!O.Reminders || now.UtcDateTime.Hour != Math.Clamp(O.DigestHourUtc, 0, 23)) return;
        var day = DateOnly.FromDateTime(now.UtcDateTime).ToString("yyyy-MM-dd");
        if (await db.EmailLogs.AnyAsync(x => x.Kind == "admin_summary" && x.Key == day, cancellationToken)) return;

        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var rows = TileTaskService.Rows(db.TileTasks.AsNoTracking());
        var toCheck = await TileTaskService.WhereStage(rows, TileTaskStage.Done).CountAsync(cancellationToken);
        var toReview = await db.Uploads.CountAsync(u => u.Status == UploadStatus.NeedsReview, cancellationToken);
        var overdue = await TileTaskService.WhereOverdue(rows, today).CountAsync(cancellationToken);
        var noPhoto = await rows.CountAsync(r => r.Task.CancelledAt == null && r.Photo == null && r.Task.ApprovedAt != null && r.Task.ApprovedAt <= now.AddDays(-Math.Clamp(O.PhotoReminderDays, 1, 30)), cancellationToken);
        var stuckUploads = await db.Uploads.CountAsync(u => (u.Status == UploadStatus.Created || u.Status == UploadStatus.AwaitingUpload) && u.CreatedAt <= now.AddHours(-1) && u.CreatedAt > now.AddDays(-7), cancellationToken);
        var failed = await db.Uploads.CountAsync(u => u.Status == UploadStatus.Failed && (u.UploadedAt ?? u.CreatedAt) > now.AddDays(-7), cancellationToken);
        var openSteps = await db.ExperimentSteps.CountAsync(s => s.DippedAt == null && s.StartedAt <= now.AddDays(-2) && s.Experiment.DeletedAt == null, cancellationToken);

        var waiting = new List<(string, string)>();
        if (toCheck > 0) waiting.Add(("Tile check", $"{toCheck} made {(toCheck == 1 ? "tile" : "tiles")} to check"));
        if (toReview > 0) waiting.Add(("Uploads", $"{toReview} {(toReview == 1 ? "photo" : "photos")} to review"));
        var stuck = new List<(string, string)>();
        if (overdue > 0) stuck.Add(("Overdue", $"{overdue} {(overdue == 1 ? "tile" : "tiles")} past the due date, not made"));
        if (noPhoto > 0) stuck.Add(("No photo", $"{noPhoto} checked {(noPhoto == 1 ? "tile" : "tiles")} waiting {O.PhotoReminderDays}+ days for a photo"));
        if (stuckUploads > 0) stuck.Add(("Uploads", $"{stuckUploads} {(stuckUploads == 1 ? "photo" : "photos")} that never finished uploading"));
        if (failed > 0) stuck.Add(("Failed checks", $"{failed} {(failed == 1 ? "photo" : "photos")} that failed the automatic checks"));
        if (openSteps > 0) stuck.Add(("Base glazes", $"{openSteps} {(openSteps == 1 ? "step" : "steps")} started 2+ days ago, not dipped"));

        db.EmailLogs.Add(new EmailLog { Id = Guid.NewGuid(), Kind = "admin_summary", Key = day, SentAt = now });
        if (waiting.Count + stuck.Count > 0)
            foreach (var admin in await db.Users.AsNoTracking().Where(x => x.Role == UserRole.Admin && x.Status == AccountStatus.Active && x.Email != null).ToListAsync(cancellationToken))
                notify.AdminSummary(admin, waiting, stuck);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Admin summary for {Day}: {Waiting} waiting, {Stuck} stuck", day, waiting.Count, stuck.Count);
    }

    /// <summary>The tasks of a filtered list, with their recipes.</summary>
    private async Task<List<TileTask>> WithRecipesAsync(IQueryable<TileTaskService.Row> rows, CancellationToken cancellationToken)
    {
        var ids = await rows.Select(r => r.Task.Id).Take(5000).ToListAsync(cancellationToken);
        return await db.TileTasks.AsNoTracking().Include(t => t.Recipe).Where(t => ids.Contains(t.Id)).ToListAsync(cancellationToken);
    }

    private async Task<AppUser?> ActiveAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId && x.Status == AccountStatus.Active, cancellationToken);
}

/// <summary>Runs WorkEmails: the history every minute, reminders every quarter of an hour, the summary each morning.</summary>
public sealed class WorkEmailWorker(IServiceScopeFactory scopes, ILogger<WorkEmailWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the app (and its migrations) start first.
        try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); } catch (OperationCanceledException) { return; }
        var lastReminders = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var work = scope.ServiceProvider.GetRequiredService<WorkEmails>();
                var now = DateTimeOffset.UtcNow;
                await work.ProcessTaskEventsAsync(now, stoppingToken);
                if (now - lastReminders >= TimeSpan.FromMinutes(15))
                {
                    await work.RemindAsync(now, stoppingToken);
                    await work.SummaryAsync(now, stoppingToken);
                    lastReminders = now;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogError(ex, "Work emails failed; trying again in a minute"); }
            try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }
}
