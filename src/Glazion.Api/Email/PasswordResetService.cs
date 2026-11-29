using System.Security.Cryptography;
using System.Text;
using Glazion.Api.Contracts;
using Glazion.Api.Data;
using Glazion.Api.Domain;
using Glazion.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Glazion.Api.Email;

/// <summary>
/// Forgotten passwords: a one-time link by email, then a new password. The request never says whether an account
/// exists, so it can't be used to find out who has one.
/// </summary>
public sealed class PasswordResetService(GlazionDbContext db, AuthService auth, Notifications notifications, IOptions<EmailOptions> options,
    ILogger<PasswordResetService> logger)
{
    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Emails a reset link when the username or email matches an account that has an email and can sign in.</summary>
    public async Task RequestAsync(string? usernameOrEmail, string? app, CancellationToken cancellationToken)
    {
        var key = usernameOrEmail?.Trim() ?? string.Empty;
        if (key.Length is 0 or > 320) throw ApiProblems.Validation("usernameOrEmail", "Enter your username or email.");
        var lowered = key.ToLowerInvariant();
        // A username wins over someone else's email that happens to be spelled the same.
        var user = await db.Users.FirstOrDefaultAsync(x => x.Username == key, cancellationToken)
            ?? await db.Users.FirstOrDefaultAsync(x => x.Email == lowered, cancellationToken);
        if (user is null || string.IsNullOrWhiteSpace(user.Email) || user.Status is AccountStatus.Suspended or AccountStatus.Disabled)
        {
            logger.LogInformation("Password reset asked for an account that can't receive one");
            return;
        }
        var token = await IssueAsync(user, options.Value.PasswordResetMinutes, cancellationToken);
        notifications.PasswordReset(user, token, app);
    }

    /// <summary>A new one-time link token for the account (replacing any live one), valid for the given minutes (5 to a day).</summary>
    public async Task<string> IssueAsync(AppUser user, int minutes, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        // One live link at a time: asking again replaces the last one.
        foreach (var old in await db.PasswordResetTokens.Where(x => x.UserId == user.Id && x.UsedAt == null && x.ExpiresAt > now).ToListAsync(cancellationToken)) old.UsedAt = now;
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        db.PasswordResetTokens.Add(new PasswordResetToken
        {
            Id = Guid.NewGuid(), UserId = user.Id, TokenHash = Hash(token), CreatedAt = now,
            ExpiresAt = now.AddMinutes(Math.Clamp(minutes, 5, 24 * 60)),
        });
        await db.SaveChangesAsync(cancellationToken);
        return token;
    }

    /// <summary>Sets the new password from a link. 400 invalid_token when the link is unknown, used or expired.</summary>
    public async Task ResetAsync(string? token, string? password, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token)) throw Invalid();
        var hash = Hash(token.Trim());
        var now = DateTimeOffset.UtcNow;
        var row = await db.PasswordResetTokens.SingleOrDefaultAsync(x => x.TokenHash == hash, cancellationToken);
        if (row is null || row.UsedAt is not null || row.ExpiresAt <= now) throw Invalid();
        var user = await db.Users.SingleOrDefaultAsync(x => x.Id == row.UserId, cancellationToken);
        if (user is null || user.Status is AccountStatus.Suspended or AccountStatus.Disabled) throw Invalid();
        await auth.SetPasswordAsync(user.Id, password, cancellationToken); // checks the length, signs out everywhere
        row.UsedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        notifications.PasswordChanged(user, byAdmin: false);
    }

    private static ApiProblemException Invalid() =>
        new(400, "invalid_token", "Link not valid", "This reset link has expired or has already been used. Ask for a new one.");
}
