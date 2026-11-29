using System.Text.Json;
using System.Text.Json.Nodes;
using Glazion.Api.Contracts;
using Glazion.Api.Controllers;
using Glazion.Api.Data;
using Glazion.Api.Domain;
using Glazion.Api.Email;
using Glazion.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Glazion.Api.Accounts;

public sealed record DeletedAccountDto(Guid ArchiveId, Guid UserId, string Username, string DisplayName, string? Email, string? ParticipantCode, UserRole Role,
    DateTimeOffset AccountCreatedAt, DateTimeOffset DeletedAt, DateTimeOffset PurgeAfter, bool LegalHold, string? LegalHoldReason, int Tasks, int Photos, int Conversations);

/// <summary>Username: restore under another one when someone else has taken the old one since.</summary>
public sealed record RestoreAccountRequest(string? Username);

/// <param name="PasswordLinkEmailed">A link to choose a new password went to the account's email; false when it has none (set one in Users).</param>
/// <param name="EmailRestored">False when someone else uses the old email now, so the account came back without one.</param>
public sealed record RestoreAccountResponse(UserDto User, bool PasswordLinkEmailed, bool EmailRestored);

public sealed record LegalHoldRequest(bool Hold, string? Reason);

public sealed record AccountAuditEventDto(string Kind, DateTimeOffset At, string? Actor, string? Note);

/// <summary>
/// Deleted accounts and what is kept about every account. A deleted account keeps everything it made (lab work,
/// photos, conversations, searches) for the retention period (Sessions:DeletedAccountRetentionYears, 10), with who it
/// was kept apart in DeletedAccountArchives, so an admin can restore it or hand its records to a court. After the
/// period its conversations and searches are erased and who it was is forgotten, unless it is on legal hold: then
/// nothing goes until the hold is lifted. Every restore, hold and export is recorded (AccountAuditEvents).
/// </summary>
public sealed class AccountArchiveService(GlazionDbContext db, IPasswordService passwords, PasswordResetService resets, Notifications notify, ILogger<AccountArchiveService> logger)
{
    /// <summary>A restore's link to choose a new password lasts a day: the person may not be waiting by their inbox.</summary>
    public const int RestoreLinkMinutes = 24 * 60;

    private void Audit(Guid userId, string kind, Guid actor, string? note, DateTimeOffset at) =>
        db.AccountAuditEvents.Add(new AccountAuditEvent { Id = Guid.NewGuid(), UserId = userId, Kind = kind, ActorUserId = actor, Note = note, At = at });

    // ---- Deleted accounts ----

    public async Task<IReadOnlyList<DeletedAccountDto>> ListDeletedAsync(string? search, CancellationToken cancellationToken)
    {
        var query = db.DeletedAccountArchives.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            query = query.Where(x => x.Username.ToLower().Contains(term) || x.DisplayName.ToLower().Contains(term) || (x.Email != null && x.Email.Contains(term))
                || (x.ParticipantCode != null && x.ParticipantCode.ToLower() == term));
        }
        return await query.OrderByDescending(x => x.DeletedAt).Take(500)
            .Join(db.Users.AsNoTracking(), a => a.UserId, u => u.Id, (a, u) => new DeletedAccountDto(a.Id, a.UserId, a.Username, a.DisplayName, a.Email, a.ParticipantCode, a.Role,
                a.AccountCreatedAt, a.DeletedAt, a.PurgeAfter, u.LegalHold, u.LegalHoldReason,
                db.TileTasks.Count(t => t.AssignedUserId == a.UserId),
                db.Uploads.Count(p => p.OwnerUserId == a.UserId),
                db.Conversations.Count(c => c.OwnerUserId == a.UserId)))
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Brings a deleted account back as it was: same records, same participant code, its username, name, email and
    /// role. It gets a new password: a link to choose one goes to its email (or an admin sets one).
    /// </summary>
    public async Task<RestoreAccountResponse> RestoreAsync(Guid archiveId, RestoreAccountRequest request, Guid adminId, CancellationToken cancellationToken)
    {
        var archive = await db.DeletedAccountArchives.SingleOrDefaultAsync(x => x.Id == archiveId, cancellationToken) ?? throw ApiProblems.NotFound("Deleted account");
        var user = await db.Users.SingleOrDefaultAsync(x => x.Id == archive.UserId, cancellationToken) ?? throw ApiProblems.NotFound("User");

        var username = string.IsNullOrWhiteSpace(request.Username) ? archive.Username : request.Username.Trim();
        if (username.Length > 80) throw ApiProblems.Validation("username", "A username of at most 80 characters is required.");
        if (await db.Users.AnyAsync(x => x.Id != user.Id && x.Username == username, cancellationToken))
            throw ApiProblems.Conflict("username_taken", $"Someone else has the username {username} now. Restore the account under another username.");
        var emailFree = archive.Email is null || !await db.Users.AnyAsync(x => x.Id != user.Id && x.Email == archive.Email, cancellationToken);

        var now = DateTimeOffset.UtcNow;
        user.Username = username;
        user.DisplayName = archive.DisplayName;
        user.Email = emailFree ? archive.Email : null;
        user.Role = archive.Role;
        user.Status = AccountStatus.Active;
        user.DeletedAt = null;
        // The old password isn't kept: the person chooses a new one.
        user.PasswordHash = passwords.Hash(Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"));
        user.UpdatedAt = now;
        db.DeletedAccountArchives.Remove(archive);
        Audit(user.Id, "restored", adminId, $"Restored as {username} (deleted {archive.DeletedAt:yyyy-MM-dd})" + (emailFree ? "" : "; its email is someone else's now, so it came back without one"), now);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Admin {AdminId} restored account {UserId}", adminId, user.Id);

        var emailed = false;
        if (user.Email is not null)
        {
            var token = await resets.IssueAsync(user, RestoreLinkMinutes, cancellationToken);
            notify.AccountRestored(user, token, RestoreLinkMinutes);
            emailed = true;
        }
        return new RestoreAccountResponse(Views.User(user), emailed, emailFree);
    }

    // ---- Legal hold ----

    public async Task<UserDto> SetLegalHoldAsync(Guid userId, LegalHoldRequest request, Guid adminId, CancellationToken cancellationToken)
    {
        var user = await db.Users.SingleOrDefaultAsync(x => x.Id == userId, cancellationToken) ?? throw ApiProblems.NotFound("User");
        var reason = request.Reason?.Trim();
        if (request.Hold && string.IsNullOrEmpty(reason)) throw ApiProblems.Validation("reason", "Say why the account is held (an investigation, a court order), so the next admin knows.");
        if (reason is { Length: > 1000 }) throw ApiProblems.Validation("reason", "At most 1,000 characters.");
        if (user.LegalHold == request.Hold && (!request.Hold || user.LegalHoldReason == reason)) return Views.User(user);

        var now = DateTimeOffset.UtcNow;
        user.LegalHold = request.Hold;
        user.LegalHoldReason = request.Hold ? reason : null;
        user.LegalHoldAt = request.Hold ? now : null;
        user.LegalHoldBy = request.Hold ? adminId : null;
        Audit(user.Id, request.Hold ? "legal_hold_on" : "legal_hold_off", adminId, request.Hold ? reason : reason is { Length: > 0 } ? reason : null, now);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Admin {AdminId} {Action} legal hold on account {UserId}", adminId, request.Hold ? "put" : "lifted", user.Id);
        return Views.User(user);
    }

    public async Task<IReadOnlyList<AccountAuditEventDto>> HistoryAsync(Guid userId, CancellationToken cancellationToken)
    {
        var rows = await db.AccountAuditEvents.AsNoTracking().Where(x => x.UserId == userId).OrderByDescending(x => x.At).ToListAsync(cancellationToken);
        var names = await Names(rows.Select(r => r.ActorUserId), cancellationToken);
        return rows.Select(r => new AccountAuditEventDto(r.Kind, r.At, names.GetValueOrDefault(r.ActorUserId), r.Note)).ToList();
    }

    // ---- Purge ----

    /// <summary>
    /// Deleted accounts past their retention period and not on legal hold: their conversations and searches are erased
    /// and who they were is forgotten. Their lab work (tiles, photos, recipes) stays, belonging to no one.
    /// </summary>
    public async Task<int> PurgeAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var due = await db.DeletedAccountArchives.Where(a => a.PurgeAfter <= now && !db.Users.Any(u => u.Id == a.UserId && u.LegalHold)).ToListAsync(cancellationToken);
        foreach (var archive in due)
        {
            var userId = archive.UserId;
            var conversations = await db.Conversations.Where(x => x.OwnerUserId == userId).ToListAsync(cancellationToken);
            var conversationIds = conversations.Select(x => x.Id).ToList();
            var messages = await db.ChatMessages.Where(x => conversationIds.Contains(x.ConversationId)).ToListAsync(cancellationToken);
            var messageIds = messages.Select(x => x.Id).ToList();
            db.ChatFeedback.RemoveRange(await db.ChatFeedback.Where(x => x.UserId == userId || messageIds.Contains(x.MessageId)).ToListAsync(cancellationToken));
            db.ChatMessages.RemoveRange(messages);
            db.Conversations.RemoveRange(conversations);
            var runs = await db.SearchRuns.Where(x => x.RequesterUserId == userId).ToListAsync(cancellationToken);
            var runIds = runs.Select(x => x.Id).ToList();
            db.SearchFeedback.RemoveRange(await db.SearchFeedback.Where(x => x.RequesterUserId == userId || runIds.Contains(x.SearchRunId)).ToListAsync(cancellationToken));
            db.SearchRuns.RemoveRange(runs);
            // Its names were kept on its work, marked "(deleted)": now they go too.
            if (await db.Users.SingleOrDefaultAsync(u => u.Id == userId, cancellationToken) is { } user)
            {
                user.Username = $"deleted-{Guid.NewGuid():N}"[..24];
                user.DisplayName = "Deleted user";
                user.UpdatedAt = now;
            }
            db.DeletedAccountArchives.Remove(archive);
            Audit(userId, "purged", Guid.Empty, "Retention period over: conversations, searches and identity removed", now);
        }
        if (due.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Purged {Count} deleted accounts past their retention period", due.Count);
        }
        return due.Count;
    }

    // ---- Export ----

    private static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static JsonNode? Raw(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonNode.Parse(json); } catch (JsonException) { return json; }
    }

    private async Task<Dictionary<Guid, string>> Names(IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.Where(x => x != Guid.Empty).Distinct().ToList();
        var names = await db.Users.AsNoTracking().Where(u => wanted.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Username, cancellationToken);
        // A deleted account is named by who it was.
        foreach (var a in await db.DeletedAccountArchives.AsNoTracking().Where(a => wanted.Contains(a.UserId)).ToListAsync(cancellationToken)) names[a.UserId] = a.Username;
        return names;
    }

    /// <summary>
    /// Everything held about an account, live or deleted, as one JSON document: who it is, its sign-ins, codes, tiles
    /// and their history, photos, base glazes and recipes, base glaze steps, conversations, searches, feedback and
    /// what admins did to it. The export itself is recorded.
    /// </summary>
    public async Task<(string FileName, byte[] Content)> ExportAsync(Guid userId, Guid adminId, CancellationToken cancellationToken)
    {
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId, cancellationToken) ?? throw ApiProblems.NotFound("User");
        var archive = await db.DeletedAccountArchives.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == userId, cancellationToken);
        var now = DateTimeOffset.UtcNow;

        var tasks = await db.TileTasks.AsNoTracking().Include(t => t.Recipe).Include(t => t.Events)
            .Where(t => t.AssignedUserId == userId || t.Events.Any(e => e.ActorUserId == userId || e.FromUserId == userId || e.ToUserId == userId))
            .OrderBy(t => t.CreatedAt).ToListAsync(cancellationToken);
        var uploads = await db.Uploads.AsNoTracking().Include(u => u.Recipe).Where(u => u.OwnerUserId == userId).OrderBy(u => u.CreatedAt).ToListAsync(cancellationToken);
        var bases = await db.BaseGlazes.AsNoTracking().Where(b => b.OwnerUserId == userId).OrderBy(b => b.CreatedAt).ToListAsync(cancellationToken);
        var recipes = await db.Recipes.AsNoTracking().Where(r => r.OwnerUserId == userId).OrderBy(r => r.CreatedAt).ToListAsync(cancellationToken);
        var experiments = await db.Experiments.AsNoTracking().Include(x => x.BaseGlaze).Include(x => x.Steps)
            .Where(x => x.ParticipantUserId == userId || x.Steps.Any(s => s.ActorUserId == userId)).OrderBy(x => x.CreatedAt).ToListAsync(cancellationToken);
        var conversations = await db.Conversations.AsNoTracking().Include(c => c.Messages).Where(c => c.OwnerUserId == userId).OrderBy(c => c.CreatedAt).ToListAsync(cancellationToken);
        var chatFeedback = await db.ChatFeedback.AsNoTracking().Where(f => f.UserId == userId).OrderBy(f => f.CreatedAt).ToListAsync(cancellationToken);
        var searches = await db.SearchRuns.AsNoTracking().Where(s => s.RequesterUserId == userId).OrderBy(s => s.CreatedAt).ToListAsync(cancellationToken);
        var searchFeedback = await db.SearchFeedback.AsNoTracking().Where(f => f.RequesterUserId == userId).OrderBy(f => f.CreatedAt).ToListAsync(cancellationToken);
        var sessions = await db.Sessions.AsNoTracking().Where(s => s.UserId == userId).OrderBy(s => s.CreatedAt).ToListAsync(cancellationToken);
        var codes = await db.CaptureCodes.AsNoTracking().Where(c => c.AssignedUserId == userId).OrderBy(c => c.CreatedAt).ToListAsync(cancellationToken);
        var audit = await db.AccountAuditEvents.AsNoTracking().Where(a => a.UserId == userId).OrderBy(a => a.At).ToListAsync(cancellationToken);

        var names = await Names(new[] { adminId, user.LegalHoldBy ?? Guid.Empty }
            .Concat(tasks.SelectMany(t => t.Events.SelectMany(e => new[] { e.ActorUserId, e.FromUserId ?? Guid.Empty, e.ToUserId ?? Guid.Empty })))
            .Concat(experiments.SelectMany(x => x.Steps.Select(s => s.ActorUserId))).Concat(audit.Select(a => a.ActorUserId))
            .Concat(uploads.Select(u => u.ReviewedBy ?? Guid.Empty)), cancellationToken);
        string? Name(Guid? id) => id is { } g && g != Guid.Empty ? names.GetValueOrDefault(g, g.ToString()) : null;

        var doc = new JsonObject
        {
            ["export"] = new JsonObject
            {
                ["about"] = "Everything Glazion holds about this account at the time of export.",
                ["exportedAt"] = now,
                ["exportedBy"] = Name(adminId),
            },
            ["account"] = new JsonObject
            {
                ["id"] = user.Id,
                ["state"] = user.DeletedAt is null ? "live" : "deleted",
                ["username"] = archive?.Username ?? user.Username,
                ["displayName"] = archive?.DisplayName ?? user.DisplayName,
                ["email"] = archive is null ? user.Email : archive.Email,
                ["participantCode"] = archive?.ParticipantCode ?? user.ParticipantCode,
                ["role"] = (archive?.Role ?? user.Role).ToString(),
                ["status"] = user.Status.ToString(),
                ["createdAt"] = archive?.AccountCreatedAt ?? user.CreatedAt,
                ["deletedAt"] = user.DeletedAt,
                ["keptUntil"] = archive?.PurgeAfter,
                ["legalHold"] = user.LegalHold ? new JsonObject { ["reason"] = user.LegalHoldReason, ["since"] = user.LegalHoldAt, ["by"] = Name(user.LegalHoldBy) } : null,
            },
            ["signIns"] = new JsonArray(sessions.Select(s => (JsonNode)new JsonObject { ["signedInAt"] = s.CreatedAt, ["expiresAt"] = s.RefreshExpiresAt ?? s.ExpiresAt, ["endedAt"] = s.RevokedAt }).ToArray()),
            ["captureCodes"] = new JsonArray(codes.Select(c => (JsonNode)new JsonObject { ["endsWith"] = c.MaskedSuffix, ["createdAt"] = c.CreatedAt, ["active"] = c.IsActive, ["revokedAt"] = c.RevokedAt }).ToArray()),
            ["tiles"] = new JsonArray(tasks.Select(t => (JsonNode)new JsonObject
            {
                ["id"] = t.Id, ["code"] = t.Recipe.Code, ["recipe"] = t.Recipe.Name, ["clayBody"] = t.ClayBody, ["withThisAccountNow"] = t.AssignedUserId == userId,
                ["assignedAt"] = t.AssignedAt, ["dueOn"] = t.DueOn?.ToString("yyyy-MM-dd"), ["note"] = t.Note, ["startedAt"] = t.StartedAt, ["madeAt"] = t.DoneAt,
                ["approvedAt"] = t.ApprovedAt, ["returnNote"] = t.ReturnNote, ["cancelledAt"] = t.CancelledAt,
                ["history"] = new JsonArray(t.Events.OrderBy(e => e.At).Select(e => (JsonNode)new JsonObject
                    { ["what"] = e.Kind.ToString(), ["at"] = e.At, ["by"] = Name(e.ActorUserId), ["from"] = Name(e.FromUserId), ["to"] = Name(e.ToUserId), ["note"] = e.Note }).ToArray()),
            }).ToArray()),
            ["photos"] = new JsonArray(uploads.Select(u => (JsonNode)new JsonObject
            {
                ["id"] = u.Id, ["tile"] = u.Recipe?.Code ?? u.Recipe?.Name, ["clayBody"] = u.ClayBody, ["status"] = u.Status.ToString(), ["fileName"] = u.OriginalFileName,
                ["contentType"] = u.ContentType, ["bytes"] = u.ActualSizeBytes ?? u.DeclaredSizeBytes, ["takenAt"] = u.CreatedAt, ["uploadedAt"] = u.UploadedAt,
                ["reviewedAt"] = u.ReviewedAt, ["reviewedBy"] = Name(u.ReviewedBy), ["reviewNote"] = u.ReviewNote, ["failureReason"] = u.FailureReason,
                ["storageKey"] = u.ObjectKey, ["backStorageKey"] = u.BackObjectKey,
            }).ToArray()),
            ["baseGlazes"] = new JsonArray(bases.Select(b => (JsonNode)new JsonObject
            {
                ["code"] = b.Code, ["name"] = b.Name, ["description"] = b.Description, ["formulation"] = Raw(b.FormulationJson), ["cone"] = b.Cone, ["atmosphere"] = b.Atmosphere,
                ["createdAt"] = b.CreatedAt, ["deletedAt"] = b.DeletedAt,
            }).ToArray()),
            ["recipes"] = new JsonArray(recipes.Select(r => (JsonNode)new JsonObject
            {
                ["code"] = r.Code, ["name"] = r.Name, ["recipe"] = Raw(r.RecipeJson), ["additions"] = Raw(r.AdditionsJson), ["outcomeNote"] = r.OutcomeNote,
                ["createdAt"] = r.CreatedAt, ["deletedAt"] = r.DeletedAt,
            }).ToArray()),
            ["baseGlazeMixing"] = new JsonArray(experiments.Select(x => (JsonNode)new JsonObject
            {
                ["base"] = x.BaseGlaze.Code, ["name"] = x.Name, ["mixedByThisAccount"] = x.ParticipantUserId == userId, ["createdAt"] = x.CreatedAt, ["deletedAt"] = x.DeletedAt,
                ["steps"] = new JsonArray(x.Steps.Where(s => s.ActorUserId == userId || x.ParticipantUserId == userId).OrderBy(s => s.Ordinal).Select(s => (JsonNode)new JsonObject
                    { ["step"] = s.Ordinal, ["kind"] = s.Kind, ["material"] = s.Material, ["startedAt"] = s.StartedAt, ["dippedAt"] = s.DippedAt, ["by"] = Name(s.ActorUserId) }).ToArray()),
            }).ToArray()),
            ["conversations"] = new JsonArray(conversations.Select(c => (JsonNode)new JsonObject
            {
                ["title"] = c.Title, ["startedAt"] = c.CreatedAt,
                ["messages"] = new JsonArray(c.Messages.OrderBy(m => m.CreatedAt).Select(m => (JsonNode)new JsonObject { ["from"] = m.Role, ["at"] = m.CreatedAt, ["text"] = m.Content }).ToArray()),
            }).ToArray()),
            ["chatFeedback"] = new JsonArray(chatFeedback.Select(f => (JsonNode)new JsonObject { ["message"] = f.MessageId, ["feedback"] = f.Feedback, ["note"] = f.Note, ["at"] = f.CreatedAt }).ToArray()),
            ["searches"] = new JsonArray(searches.Select(s => (JsonNode)new JsonObject
                { ["at"] = s.CreatedAt, ["type"] = s.QueryType, ["query"] = Raw(s.QuerySnapshotJson), ["filters"] = Raw(s.FiltersJson), ["results"] = s.ResultCount }).ToArray()),
            ["searchFeedback"] = new JsonArray(searchFeedback.Select(f => (JsonNode)new JsonObject { ["search"] = f.SearchRunId, ["image"] = f.ImageId, ["feedback"] = f.Feedback, ["note"] = f.Note, ["at"] = f.CreatedAt }).ToArray()),
            ["adminActions"] = new JsonArray(audit.Select(a => (JsonNode)new JsonObject { ["what"] = a.Kind, ["at"] = a.At, ["by"] = a.ActorUserId == Guid.Empty ? "system" : Name(a.ActorUserId), ["note"] = a.Note }).ToArray()),
        };

        Audit(userId, "exported", adminId, null, now);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Admin {AdminId} exported account {UserId}", adminId, userId);

        var who = (archive?.Username ?? user.Username).ToLowerInvariant();
        var safe = new string(who.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-').ToArray());
        return ($"glazion-account-{safe}-{now:yyyy-MM-dd}.json", JsonSerializer.SerializeToUtf8Bytes(doc, Indented));
    }
}
