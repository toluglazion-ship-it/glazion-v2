using Glazion.Api.Domain;
using Glazion.Api.Experiments;
using Microsoft.EntityFrameworkCore;
using static Glazion.Api.Email.EmailTemplates;

namespace Glazion.Api.Email;

/// <summary>Emails about the lab work as it moves: changes by an admin, tiles made, checked and photographed, and reminders.</summary>
public sealed partial class Notifications
{
    /// <summary>A tile as the emails show it: its code, then what it is.</summary>
    public sealed record Tile(string Code, string Detail);

    private const int MaxRows = 12;

    public static Tile TileOf(TileTask task) => new(task.Recipe.Code ?? task.Recipe.Name, $"{task.Recipe.Name} · {Clay(task.ClayBody)}");

    private static string Count(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";

    /// <summary>At most a dozen rows, and how many more there are.</summary>
    private static IEnumerable<Block> Listing(IReadOnlyList<(string Label, string Value)> rows)
    {
        yield return Rows(rows.Take(MaxRows));
        if (rows.Count > MaxRows) yield return P($"And {rows.Count - MaxRows} more in the app.");
    }

    private string Capture(string path = "") => O.CaptureAppUrl.TrimEnd('/') + path;
    private string Admin(string path = "") => O.AdminAppUrl.TrimEnd('/') + path;
    private const string AdminFooter = "You're receiving this because you're a Glazion admin.";

    private async Task<List<AppUser>> AdminsAsync(CancellationToken cancellationToken) =>
        await db.Users.AsNoTracking().Where(x => x.Role == UserRole.Admin && x.Status == AccountStatus.Active && x.Email != null).ToListAsync(cancellationToken);

    private static string Name(AppUser u) => string.IsNullOrWhiteSpace(u.DisplayName) ? u.Username : u.DisplayName;

    // ---- To a participant ----

    /// <summary>
    /// What admins did to a participant's tiles in the last little while, in one email: tiles changed (due date,
    /// note), taken off their list, checked and ready to fire and photograph, or given back to them.
    /// </summary>
    public void TileChanges(AppUser user, IReadOnlyList<(Tile Tile, string What)> changed, IReadOnlyList<(Tile Tile, string Why)> removed,
        IReadOnlyList<Tile> approved, IReadOnlyList<Tile> restored)
    {
        var kinds = (changed.Count > 0 ? 1 : 0) + (removed.Count > 0 ? 1 : 0) + (approved.Count > 0 ? 1 : 0) + (restored.Count > 0 ? 1 : 0);
        if (kinds == 0) return;
        var (subject, heading) = kinds > 1 ? ("Changes to your Glazion tiles", "Changes to your tiles")
            : approved.Count > 0 ? (approved.Count == 1 ? $"{approved[0].Code} is ready to fire and photograph" : $"{approved.Count} tiles are ready to fire and photograph", "Ready to fire and photograph")
            : removed.Count > 0 ? (removed.Count == 1 ? $"{removed[0].Tile.Code} was taken off your list" : $"{removed.Count} tiles were taken off your list", "Taken off your list")
            : changed.Count > 0 ? (changed.Count == 1 ? $"{changed[0].Tile.Code} was changed" : $"{changed.Count} of your tiles were changed", "Your admin changed your tiles")
            : (restored.Count == 1 ? $"{restored[0].Code} is back on your list" : $"{restored.Count} tiles are back on your list", "Back on your list");

        var blocks = new List<Block> { P($"Hi {FirstName(user)},") };
        if (approved.Count > 0)
        {
            if (kinds > 1) blocks.Add(Strong("Ready to fire and photograph"));
            blocks.Add(P($"Your admin checked {(approved.Count == 1 ? "this tile" : "these tiles")} and {(approved.Count == 1 ? "it's" : "they're")} good to go. Fire {(approved.Count == 1 ? "it" : "them")}, then photograph {(approved.Count == 1 ? "it" : "each one")} in Capture under To photograph."));
            blocks.AddRange(Listing(approved.Select(t => (t.Code, t.Detail)).ToList()));
        }
        if (changed.Count > 0)
        {
            if (kinds > 1) blocks.Add(Strong("Changed"));
            blocks.Add(P(changed.Count == 1 ? "Your admin changed this tile:" : "Your admin changed these tiles:"));
            blocks.AddRange(Listing(changed.Select(c => (c.Tile.Code, c.What)).ToList()));
        }
        if (removed.Count > 0)
        {
            if (kinds > 1) blocks.Add(Strong("Taken off your list"));
            blocks.Add(P(removed.Count == 1 ? "You don't need to make this tile any more:" : "You don't need to make these tiles any more:"));
            blocks.AddRange(Listing(removed.Select(r => (r.Tile.Code, r.Why)).ToList()));
        }
        if (restored.Count > 0)
        {
            if (kinds > 1) blocks.Add(Strong("Back on your list"));
            blocks.Add(P(restored.Count == 1 ? "This tile is back on your list:" : "These tiles are back on your list:"));
            blocks.AddRange(Listing(restored.Select(t => (t.Code, t.Detail)).ToList()));
        }
        Send(user.Email, subject, "tile_changes", heading, heading, blocks,
            approved.Count > 0 && kinds == 1 ? ("Open To photograph", Capture("/to-photograph")) : ("Open your tasks", Capture()));
    }

    /// <summary>The recipe of tiles a participant has still to make was changed: they should look again before mixing.</summary>
    public async Task RecipeChangedAsync(IReadOnlyCollection<Guid> recipeIds, CancellationToken cancellationToken)
    {
        if (recipeIds.Count == 0) return;
        // Still to make: not cancelled, not yet checked by an admin, no photo sent.
        var open = await db.TileTasks.AsNoTracking().Include(t => t.Recipe)
            .Where(t => recipeIds.Contains(t.RecipeId) && t.CancelledAt == null && t.ApprovedAt == null && !t.Uploads.Any(u => u.CreatedAt >= t.AssignedAt))
            .ToListAsync(cancellationToken);
        foreach (var group in open.GroupBy(t => t.AssignedUserId))
        {
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == group.Key, cancellationToken);
            if (user is null) continue;
            var tiles = group.Select(TileOf).DistinctBy(t => t.Code).ToList();
            var made = group.Any(t => t.DoneAt != null || t.StartedAt != null);
            Send(user.Email, tiles.Count == 1 ? $"The recipe for {tiles[0].Code} was changed" : $"The recipes for {tiles.Count} of your tiles were changed", "recipe_changed",
                "Check the recipe again before you mix.", "A recipe was changed",
                [
                    P($"Hi {FirstName(user)},"),
                    P($"Your admin changed the recipe for {(tiles.Count == 1 ? "a tile" : "tiles")} on your list. Open {(tiles.Count == 1 ? "it" : "each one")} in Capture and check the amounts before you mix."),
                    .. Listing(tiles.Select(t => (t.Code, t.Detail)).ToList()),
                    .. (made ? new[] { Note("If you've already mixed or made it with the old recipe, tell your admin.") } : []),
                ],
                ("Open your tasks", Capture()));
        }
    }

    /// <summary>Looks up the photo's owner and tile, then sends PhotoRejected.</summary>
    public async Task PhotoRejectedAsync(Guid uploadId, CancellationToken cancellationToken)
    {
        var upload = await db.Uploads.AsNoTracking().Include(u => u.OwnerUser).Include(u => u.Recipe).SingleOrDefaultAsync(u => u.Id == uploadId, cancellationToken);
        if (upload is null || upload.Status != UploadStatus.Rejected || upload.OwnerUser.Status != AccountStatus.Active) return;
        PhotoRejected(upload.OwnerUser, upload.Recipe?.Code ?? upload.Recipe?.Name ?? "your tile", upload.ReviewNote, upload.Id);
    }

    /// <summary>An admin rejected a photo: it has to be taken again.</summary>
    public void PhotoRejected(AppUser owner, string code, string? reason, Guid uploadId)
    {
        Send(owner.Email, $"Photo of {code} needs taking again", "photo_rejected", "Your admin asked for a new photo.", "A photo needs taking again",
            [
                P($"Hi {FirstName(owner)},"),
                P($"Your admin looked at your photo of {code} and asked for a new one."),
                Note(string.IsNullOrWhiteSpace(reason) ? "No reason was given; ask your admin if it isn't clear what to change." : $"Why: {reason}"),
                P("Take it again in Capture: it's waiting under To photograph."),
            ],
            ("Open To photograph", Capture("/to-photograph")));
    }

    /// <summary>A base glaze (cup experiment) a participant is working on was changed, taken off them, or deleted.</summary>
    public void ExperimentChanged(AppUser user, ExperimentDto experiment, bool removed)
    {
        if (removed)
            Send(user.Email, $"{experiment.BaseCode} was taken off your list", "experiment_removed", "You don't need to work on it any more.", "A base glaze was taken off your list",
                [
                    P($"Hi {FirstName(user)},"),
                    P($"Your admin has taken {experiment.BaseCode} · {experiment.Name} off your list, so you don't need to work on it any more. Anything you've already made and photographed is kept."),
                ],
                ("Open Capture", Capture()));
        else
            Send(user.Email, $"{experiment.BaseCode} was changed", "experiment_changed", "Check it again before your next step.", "A base glaze was changed",
                [
                    P($"Hi {FirstName(user)},"),
                    P(experiment.Blend is { } blend
                        ? $"Your admin changed {experiment.BaseCode} · {experiment.Name}. Open it in Capture and check what goes in each cup before you mix the next one: {blend.Cups.Count} cups of {string.Join(", ", blend.Materials)}."
                        : $"Your admin changed {experiment.BaseCode} · {experiment.Name}. Open it in Capture and check the stages and amounts before your next step."),
                    Rows(experiment.Stages.Select(s => ($"Stage {s.Number}", $"{s.Material} · {s.Summary}"))),
                ],
                ("Open in Capture", Capture($"/experiments/{experiment.Id}")));
    }

    // ---- To admins ----

    /// <summary>A participant marked tiles as made: they're waiting for an admin to check them.</summary>
    public async Task TilesMadeAsync(AppUser participant, IReadOnlyList<Tile> tiles, CancellationToken cancellationToken)
    {
        if (tiles.Count == 0) return;
        var who = Name(participant);
        foreach (var admin in await AdminsAsync(cancellationToken))
            Send(admin.Email, tiles.Count == 1 ? $"{who} made {tiles[0].Code}: ready to check" : $"{who} made {tiles.Count} tiles: ready to check", "tiles_made",
                $"{Count(tiles.Count, "tile is", "tiles are")} waiting for your check.", tiles.Count == 1 ? "A tile is ready to check" : $"{tiles.Count} tiles are ready to check",
                [
                    P($"Hi {FirstName(admin)},"),
                    P($"{who} has marked {(tiles.Count == 1 ? "this tile" : "these tiles")} as made. Check {(tiles.Count == 1 ? "it" : "them")}, then approve {(tiles.Count == 1 ? "it" : "them")} for firing and photographing, or send {(tiles.Count == 1 ? "it" : "them")} back."),
                    .. Listing(tiles.Select(t => (t.Code, t.Detail)).ToList()),
                ],
                ("Open Tile check", Admin("/tile-check")), AdminFooter);
    }

    /// <summary>A participant finished a stage of a base glaze, or the whole of it.</summary>
    public async Task ExperimentProgressAsync(ExperimentDto experiment, ExperimentStageDto? stage, CancellationToken cancellationToken)
    {
        var who = experiment.ParticipantDisplayName ?? experiment.ParticipantUsername;
        var (subject, heading, text) = experiment.Finished
            ? ($"{who} finished {experiment.BaseCode}", "A base glaze is finished", $"{who} has finished every stage of {experiment.BaseCode} · {experiment.Name}: {Count(experiment.Progress.Recipes, "recipe", "recipes")} and {Count(experiment.Progress.Tiles, "tile", "tiles")}.")
            : ($"{who} finished stage {stage!.Number} of {experiment.BaseCode}", $"Stage {stage.Number} is done", $"{who} has finished stage {stage.Number} ({stage.Material} · {stage.Summary}) of {experiment.BaseCode} · {experiment.Name}.");
        foreach (var admin in await AdminsAsync(cancellationToken))
            Send(admin.Email, subject, experiment.Finished ? "experiment_finished" : "experiment_stage_done", text, heading,
                [
                    P($"Hi {FirstName(admin)},"),
                    P(text),
                    Rows([("Progress", $"{experiment.Progress.StepsDone} of {experiment.Progress.StepsTotal} steps"), ("Tiles", experiment.Progress.Tiles.ToString())]),
                ],
                ("Open the base glaze", Admin($"/experiments/{experiment.Id}")), AdminFooter);
    }

    /// <summary>The admins' morning summary: what is waiting on them, and what is stuck.</summary>
    public void AdminSummary(AppUser admin, IReadOnlyList<(string Label, string Value)> waiting, IReadOnlyList<(string Label, string Value)> stuck)
    {
        var blocks = new List<Block> { P($"Hi {FirstName(admin)},") };
        if (waiting.Count > 0)
        {
            blocks.Add(Strong("Waiting for you"));
            blocks.Add(Rows(waiting));
        }
        if (stuck.Count > 0)
        {
            blocks.Add(Strong("Stuck"));
            blocks.Add(Rows(stuck));
        }
        Send(admin.Email, "Glazion today: what's waiting", "admin_summary", "What's waiting for you and what's stuck.", "Today in Glazion", blocks,
            ("Open Glazion admin", Admin()), "You're receiving this daily summary because you're a Glazion admin.");
    }

    // ---- Reminders to a participant ----

    public void OverdueReminder(AppUser user, IReadOnlyList<(Tile Tile, DateOnly Due)> tiles)
    {
        Send(user.Email, tiles.Count == 1 ? $"{tiles[0].Tile.Code} is overdue" : $"{tiles.Count} tiles are overdue", "reminder_overdue",
            "Some of your tiles are past their due date.", tiles.Count == 1 ? "A tile is overdue" : "Some tiles are overdue",
            [
                P($"Hi {FirstName(user)},"),
                P($"{(tiles.Count == 1 ? "This tile is" : "These tiles are")} past {(tiles.Count == 1 ? "its" : "their")} due date and not marked as made yet."),
                .. Listing(tiles.Select(t => (t.Tile.Code, $"{t.Tile.Detail} · due {Due(t.Due)}")).ToList()),
                P("If something's in the way, tell your admin so they can change the date."),
            ],
            ("Open your tasks", Capture()));
    }

    public void PhotoReminder(AppUser user, IReadOnlyList<Tile> tiles)
    {
        Send(user.Email, tiles.Count == 1 ? $"{tiles[0].Code} is waiting for its photo" : $"{tiles.Count} tiles are waiting for their photos", "reminder_photo",
            "Checked tiles are waiting to be photographed.", "Waiting for a photo",
            [
                P($"Hi {FirstName(user)},"),
                P($"Your admin approved {(tiles.Count == 1 ? "this tile" : "these tiles")} a few days ago and {(tiles.Count == 1 ? "it's" : "they're")} still waiting for a photo. Once fired, photograph {(tiles.Count == 1 ? "it" : "each one")} in Capture."),
                .. Listing(tiles.Select(t => (t.Code, t.Detail)).ToList()),
            ],
            ("Open To photograph", Capture("/to-photograph")));
    }

    /// <summary>A photo was started in Capture but never finished uploading.</summary>
    public void UploadStuck(AppUser user, string code)
    {
        Send(user.Email, $"Your photo of {code} didn't finish uploading", "reminder_upload_stuck", "Send it again from Capture.", "A photo didn't finish uploading",
            [
                P($"Hi {FirstName(user)},"),
                P($"You started sending a photo of {code}, but it never finished uploading, so your admin can't see it. This usually means the connection dropped."),
                P("Open Capture on a good connection and take or send the photo again."),
            ],
            ("Open To photograph", Capture("/to-photograph")));
    }

    /// <summary>A photo arrived but failed the automatic checks (unreadable, too dark, not an image).</summary>
    public void UploadFailed(AppUser user, string code, string? reason, Guid uploadId)
    {
        Send(user.Email, $"Your photo of {code} couldn't be used", "photo_failed", "It needs taking again.", "A photo couldn't be used",
            [
                P($"Hi {FirstName(user)},"),
                P($"Your photo of {code} arrived but failed the automatic checks, so it needs taking again."),
                .. (string.IsNullOrWhiteSpace(reason) ? Array.Empty<Block>() : [Note($"Why: {reason}")]),
                P("Take it again in good, even light, with the whole tile in the frame."),
            ],
            ("Open To photograph", Capture("/to-photograph")));
    }

    /// <summary>A step of a base glaze was started days ago and never marked dipped.</summary>
    public void StepReminder(AppUser user, string baseCode, string name, Guid experimentId)
    {
        Send(user.Email, $"{baseCode}: a step is still open", "reminder_step", "You started a step and haven't finished it.", "A step is still open",
            [
                P($"Hi {FirstName(user)},"),
                P($"You started a step of {baseCode} · {name} a few days ago and it isn't marked as dipped yet. When you've dipped the tiles, say so in Capture; if you didn't go ahead, cancel the step."),
            ],
            ("Open in Capture", Capture($"/experiments/{experimentId}")));
    }
}
