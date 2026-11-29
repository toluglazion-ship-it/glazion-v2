using Glazion.Api.Contracts;
using Glazion.Api.Data;
using Glazion.Api.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Glazion.Api.Infrastructure;

/// <summary>
/// Sessions with an access token and a rotating refresh token (PRD §13 "rotating refresh tokens"). Tokens are random,
/// returned once, and stored only as SHA-256 hashes. A refresh revokes the session it came from and issues a new one;
/// presenting an already-rotated refresh token again revokes every session of that user (token theft signal).
/// </summary>
public sealed class AuthService(GlazionDbContext db, IPasswordService passwords, IOptions<SessionOptions> options, ILogger<AuthService> logger)
{
    private readonly SessionOptions _options = options.Value;

    public async Task<LoginResult> LoginAsync(string username, string password, CancellationToken cancellationToken)
    {
        ContractValidation.ValidateCredentials(username, password);
        var user = await db.Users.SingleOrDefaultAsync(x => x.Username == username.Trim(), cancellationToken);
        if (user is null || !passwords.Verify(password, user.PasswordHash))
            throw new ApiProblemException(401, "invalid_credentials", "Sign-in failed", "Invalid username or password.");
        EnsureCanSignIn(user);
        var tokens = await IssueAsync(user, cancellationToken);
        return new LoginResult(tokens, user.Id, user.Username, user.DisplayName, user.Role, user.Status);
    }

    public async Task<AuthTokensResult> RefreshAsync(string refreshToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(refreshToken)) throw InvalidRefresh();
        var hash = TokenService.HashToken(refreshToken.Trim());
        var session = await db.Sessions.Include(x => x.User).SingleOrDefaultAsync(x => x.RefreshTokenHash == hash, cancellationToken);
        if (session is null) throw InvalidRefresh();

        if (session.RevokedAt is not null)
        {
            if (session.ReplacedBySessionId is not null)
            {
                // A refresh token that was already exchanged is being used again: assume it leaked.
                var revoked = await RevokeAllAsync(session.UserId, cancellationToken);
                logger.LogWarning("Refresh token reuse for user {UserId}; revoked {Count} sessions", session.UserId, revoked);
            }
            throw InvalidRefresh();
        }
        if (session.RefreshExpiresAt is null || session.RefreshExpiresAt <= DateTimeOffset.UtcNow) throw InvalidRefresh();
        EnsureCanSignIn(session.User);

        var now = DateTimeOffset.UtcNow;
        var (next, tokens) = NewSession(session.User, now);
        session.RevokedAt = now;
        session.ReplacedBySessionId = next.Id;
        db.Sessions.Add(next);
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException) { throw InvalidRefresh(); } // lost a race with a concurrent refresh of the same token
        return tokens;
    }

    public async Task LogoutAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var session = await db.Sessions.SingleOrDefaultAsync(x => x.Id == sessionId && x.RevokedAt == null, cancellationToken);
        if (session is null) return;
        session.RevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// An administrator sets a user's password (there is no self-service reset until email is set up). The user is
    /// signed out everywhere, so the old password and any session opened with it stop working. Returns the number of
    /// sessions ended.
    /// </summary>
    public async Task<int> SetPasswordAsync(Guid userId, string? password, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 8 || password.Length > 256)
            throw ApiProblems.Validation("password", "Password must be between 8 and 256 characters.");
        var user = await db.Users.SingleOrDefaultAsync(x => x.Id == userId, cancellationToken) ?? throw ApiProblems.NotFound("User");
        user.PasswordHash = passwords.Hash(password);
        user.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return await RevokeAllAsync(userId, cancellationToken);
    }

    /// <summary>
    /// A person deletes their own account (the app stores require it, in the app and from a web page). Their name,
    /// username, email and password go, with their conversations, searches and feedback, and they are signed out
    /// everywhere; the account can never be signed in to again. Lab records they made (recipes, tiles, photos) stay,
    /// under the participant code only. Who the account belonged to is kept in the archive, apart from the live data,
    /// for the retention period (10 years unless configured), then removed: the privacy policy says so. The password is asked again so a phone left unlocked can't do it. The last
    /// active admin can't delete themselves, or nobody could run the lab.
    /// </summary>
    public async Task DeleteAccountAsync(Guid userId, string? password, CancellationToken cancellationToken)
    {
        var user = await db.Users.SingleOrDefaultAsync(x => x.Id == userId, cancellationToken) ?? throw ApiProblems.NotFound("User");
        if (string.IsNullOrEmpty(password) || !passwords.Verify(password, user.PasswordHash))
            throw ApiProblems.Validation("password", "That password isn’t right.");
        if (user.Role == UserRole.Admin
            && !await db.Users.AnyAsync(x => x.Id != userId && x.Role == UserRole.Admin && x.Status == AccountStatus.Active, cancellationToken))
            throw ApiProblems.Conflict("last_admin", "You are the only active admin. Make someone else an admin first.");
        await ArchiveAsync(user, userId, "Deleted by its owner", cancellationToken);
        logger.LogInformation("Account {UserId} was deleted by its owner", userId);
    }

    /// <summary>
    /// An admin deletes someone else's account, exactly as its owner could: <paramref name="confirmUsername"/> must be
    /// the account's username, as typed in the last step of the admin's confirmation. Not your own account (delete it
    /// from the app), and never the last active admin.
    /// </summary>
    public async Task<AppUser> DeleteByAdminAsync(Guid userId, Guid adminId, string? confirmUsername, CancellationToken cancellationToken)
    {
        var user = await db.Users.SingleOrDefaultAsync(x => x.Id == userId, cancellationToken) ?? throw ApiProblems.NotFound("User");
        if (user.DeletedAt is not null) throw ApiProblems.Conflict("account_deleted", "This account is already deleted.");
        if (user.Id == adminId) throw ApiProblems.Conflict("cannot_delete_self", "You can’t delete your own account here. Delete it from the app instead.");
        if (!string.Equals(confirmUsername?.Trim(), user.Username, StringComparison.Ordinal))
            throw ApiProblems.Validation("confirmUsername", $"Type the username {user.Username} exactly to delete this account.");
        if (user.Role == UserRole.Admin
            && !await db.Users.AnyAsync(x => x.Id != userId && x.Role == UserRole.Admin && x.Status == AccountStatus.Active, cancellationToken))
            throw ApiProblems.Conflict("last_admin", "This is the only active admin. Make someone else an admin first.");
        var admin = await db.Users.AsNoTracking().Where(x => x.Id == adminId).Select(x => x.Username).SingleOrDefaultAsync(cancellationToken);
        await ArchiveAsync(user, adminId, admin is null ? "Deleted by an admin" : $"Deleted by @{admin}", cancellationToken);
        logger.LogInformation("Account {UserId} was deleted by admin {AdminId}", userId, adminId);
        return user;
    }

    /// <summary>The marker a deleted account's names carry, so its work reads "Ada (deleted)" in the admin.</summary>
    public const string DeletedNameSuffix = " (deleted)";

    /// <summary>
    /// Deletes an account. Who it was moves to the archive (for a restore, or a court), it can't sign in again and every
    /// session ends; nothing it made is erased. Its names stay on that work, marked: "Ada (deleted)", username
    /// "ada-deleted" (or "ada-deleted-2" when that is taken), which only admins see. The email goes, so the address is
    /// free to sign up again.
    /// </summary>
    private async Task ArchiveAsync(AppUser user, Guid actorId, string note, CancellationToken cancellationToken)
    {
        var userId = user.Id;
        db.PasswordResetTokens.RemoveRange(await db.PasswordResetTokens.Where(x => x.UserId == userId).ToListAsync(cancellationToken));

        var now = DateTimeOffset.UtcNow;
        db.DeletedAccountArchives.Add(new DeletedAccountArchive
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Username = user.Username,
            DisplayName = user.DisplayName,
            Email = user.Email,
            ParticipantCode = user.ParticipantCode,
            Role = user.Role,
            AccountCreatedAt = user.CreatedAt,
            DeletedAt = now,
            PurgeAfter = now.AddYears(Math.Max(0, options.Value.DeletedAccountRetentionYears)),
        });
        foreach (var code in await db.CaptureCodes.Where(x => x.AssignedUserId == userId && x.RevokedAt == null).ToListAsync(cancellationToken))
        {
            code.IsActive = false;
            code.RevokedAt = now;
        }
        user.Username = await DeletedUsernameAsync(user.Username, userId, cancellationToken);
        user.DisplayName = DeletedDisplayName(user.DisplayName);
        user.Email = null;
        user.PasswordHash = passwords.Hash(Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"));
        user.Status = AccountStatus.Disabled;
        user.DeletedAt = now;
        user.UpdatedAt = now;
        db.AccountAuditEvents.Add(new AccountAuditEvent { Id = Guid.NewGuid(), UserId = userId, Kind = "deleted", ActorUserId = actorId, Note = note, At = now });
        await db.SaveChangesAsync(cancellationToken);
        await RevokeAllAsync(userId, cancellationToken);
    }

    /// <summary>"Ada" becomes "Ada (deleted)", within the 160 characters a display name may have.</summary>
    public static string DeletedDisplayName(string displayName)
    {
        var name = displayName.Trim();
        if (name.EndsWith(DeletedNameSuffix, StringComparison.Ordinal)) return name;
        return name[..Math.Min(name.Length, 160 - DeletedNameSuffix.Length)] + DeletedNameSuffix;
    }

    /// <summary>"ada" becomes "ada-deleted", or "ada-deleted-2", -3… when an earlier deleted "ada" has it.</summary>
    private async Task<string> DeletedUsernameAsync(string username, Guid userId, CancellationToken cancellationToken)
    {
        const int max = 80;
        var stem = username.Trim();
        for (var n = 1; ; n++)
        {
            var suffix = n == 1 ? "-deleted" : $"-deleted-{n}";
            var candidate = stem[..Math.Min(stem.Length, max - suffix.Length)] + suffix;
            if (!await db.Users.AnyAsync(x => x.Id != userId && x.Username == candidate, cancellationToken)) return candidate;
        }
    }

    public async Task<int> RevokeAllAsync(Guid userId, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var active = await db.Sessions.Where(x => x.UserId == userId && x.RevokedAt == null).ToListAsync(cancellationToken);
            var now = DateTimeOffset.UtcNow;
            foreach (var s in active) s.RevokedAt = now;
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return active.Count;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 5)
            {
                // A concurrent refresh rotated one of these sessions; reload and revoke what is live now, including its successor.
                foreach (var s in active) db.Entry(s).State = EntityState.Detached;
            }
        }
    }

    public async Task<RegisterResult> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken)
    {
        ContractValidation.ValidateCredentials(request.Username, request.Password);
        var username = request.Username.Trim();
        var email = request.Email?.Trim();
        if (string.IsNullOrWhiteSpace(email) || email.Length > 320 || !System.Net.Mail.MailAddress.TryCreate(email, out _))
            throw ApiProblems.Validation("email", "A valid email address is required.");
        var displayName = string.IsNullOrWhiteSpace(request.DisplayName) ? username : request.DisplayName.Trim();
        if (displayName.Length > 160) throw ApiProblems.Validation("displayName", "Display name must be at most 160 characters.");
        if (await db.Users.AnyAsync(x => x.Username == username, cancellationToken))
            throw new ApiProblemException(409, "username_taken", "Username taken", "That username is already taken.");
        var lowered = email.ToLowerInvariant();
        if (await db.Users.AnyAsync(x => x.Email == lowered, cancellationToken))
            throw new ApiProblemException(409, "email_taken", "Email in use", "An account with that email address already exists.");

        // Self-registered accounts wait for an administrator (AUTH-02, PRD §6.4).
        var user = new AppUser { Id = Guid.NewGuid(), Username = username, DisplayName = displayName, Email = lowered, PasswordHash = passwords.Hash(request.Password), Role = UserRole.User, Status = AccountStatus.Pending };
        db.Users.Add(user);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("User {UserId} registered and is pending approval", user.Id);
        return new RegisterResult(user.Id, user.Status);
    }

    private async Task<AuthTokensResult> IssueAsync(AppUser user, CancellationToken cancellationToken)
    {
        var (session, tokens) = NewSession(user, DateTimeOffset.UtcNow);
        db.Sessions.Add(session);
        await db.SaveChangesAsync(cancellationToken);
        return tokens;
    }

    private (UserSession Session, AuthTokensResult Tokens) NewSession(AppUser user, DateTimeOffset now)
    {
        var access = TokenService.CreateToken();
        var refresh = TokenService.CreateToken();
        var session = new UserSession
        {
            Id = Guid.CreateVersion7(),
            UserId = user.Id,
            TokenHash = TokenService.HashToken(access),
            ExpiresAt = now.AddMinutes(_options.AccessTokenMinutes),
            RefreshTokenHash = TokenService.HashToken(refresh),
            RefreshExpiresAt = now.AddDays(_options.RefreshTokenDays),
            CreatedAt = now
        };
        return (session, new AuthTokensResult(access, refresh, _options.AccessTokenMinutes * 60));
    }

    private static void EnsureCanSignIn(AppUser user)
    {
        if (user.Status == AccountStatus.Suspended)
            throw new ApiProblemException(403, "account_suspended", "Account suspended", "This account is suspended. Contact an administrator.");
        if (user.Status == AccountStatus.Disabled)
            throw new ApiProblemException(403, "account_disabled", "Account disabled", "This account has been disabled.");
    }

    private static ApiProblemException InvalidRefresh() =>
        new(401, "invalid_refresh_token", "Session expired", "Your session has expired. Please sign in again.");
}

/// <summary>Once a day, removes archived account records whose retention period has passed.</summary>
public sealed class DeletedAccountPurge(IServiceScopeFactory scopeFactory, ILogger<DeletedAccountPurge> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A short wait first, so start-up (and its migrations) are done before the first look.
        try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<Glazion.Api.Accounts.AccountArchiveService>().PurgeAsync(DateTimeOffset.UtcNow, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not remove archived account records; trying again tomorrow");
            }
            try { await Task.Delay(TimeSpan.FromDays(1), stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }
}
