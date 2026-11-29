using System.Globalization;
using Glazion.Api.Data;
using Glazion.Api.Domain;
using Glazion.Api.Experiments;
using Glazion.Api.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using static Glazion.Api.Email.EmailTemplates;

namespace Glazion.Api.Email;

/// <summary>
/// The emails Glazion sends, each in the brand's layout. Only to accounts with an email address; nothing is sent
/// to anyone without one. Queued, so a failing email service never fails the action that caused the email.
/// </summary>
public sealed partial class Notifications(GlazionDbContext db, EmailOutbox outbox, IOptions<EmailOptions> options, ILogger<Notifications> logger)
{
    private EmailOptions O => options.Value;
    private string Logo => $"{O.MainAppUrl.TrimEnd('/')}/mark.png";
    private const string AccountFooter = "You're receiving this because you have a Glazion account.";

    private static string FirstName(AppUser u) => (string.IsNullOrWhiteSpace(u.DisplayName) ? u.Username : u.DisplayName).Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? u.Username;

    /// <summary>The app a person works in: participants in Capture, admins in the admin site.</summary>
    private string AppFor(AppUser u) => (u.Role == UserRole.Admin ? O.AdminAppUrl : O.CaptureAppUrl).TrimEnd('/');

    private void Send(string? to, string subject, string tag, string preheader, string heading, IReadOnlyList<Block> blocks, (string, string)? button, string footer = AccountFooter)
    {
        if (string.IsNullOrWhiteSpace(to)) return;
        var (html, text) = Render(Logo, preheader, heading, blocks, button, footer);
        outbox.Enqueue(new EmailMessage(to, subject, html, text, tag));
    }

    private static string Clay(string clayBody) => clayBody switch { "porcelain" => "Porcelain", "stoneware" => "Stoneware", "red_body" => "Red clay", _ => clayBody };

    private static string Due(DateOnly? due) => due is { } d ? d.ToString("d MMM yyyy", CultureInfo.InvariantCulture) : "";

    // ---- Accounts ----

    /// <summary>The apps a reset can send someone back to; anything else is left off the link.</summary>
    private static readonly string[] ResetApps = ["capture", "admin", "mobile"];

    public void PasswordReset(AppUser user, string token, string? app = null)
    {
        var back = app?.Trim().ToLowerInvariant() is { } a && ResetApps.Contains(a) ? $"&app={a}" : "";
        var link = $"{O.MainAppUrl.TrimEnd('/')}/reset-password?token={Uri.EscapeDataString(token)}{back}";
        Send(user.Email, "Reset your Glazion password", "password_reset", "Use this link to set a new password.", "Reset your password",
            [
                P($"Hi {FirstName(user)},"),
                P($"Someone asked to reset the password for the Glazion account {user.Username}. Choose a new password with the button below."),
                Note($"The link works once and expires in {O.PasswordResetMinutes} minutes."),
                P("If you didn't ask for this, you can ignore this email: your password stays as it is."),
            ],
            ("Choose a new password", link), "You're receiving this because a password reset was requested for your Glazion account.");
    }

    public void PasswordChanged(AppUser user, bool byAdmin)
    {
        Send(user.Email, "Your Glazion password was changed", "password_changed", "Your password has been changed.", "Your password was changed",
            [
                P($"Hi {FirstName(user)},"),
                P(byAdmin
                    ? $"A Glazion admin set a new password for your account {user.Username}. You've been signed out everywhere; sign in again with the new password."
                    : $"The password for your account {user.Username} has just been changed, and you've been signed out on your other devices."),
                P("If this wasn't you, contact your Glazion admin straight away."),
            ],
            ("Sign in", AppFor(user)));
    }

    public void RegistrationReceived(AppUser user)
    {
        Send(user.Email, "Welcome to Glazion", "registration_received", "Your account is waiting for approval.", "Thanks for signing up",
            [
                P($"Hi {FirstName(user)},"),
                P($"Your Glazion account {user.Username} has been created. An admin needs to approve it before you can use Glazion."),
                P("We'll email you as soon as it's approved."),
            ],
            null);
    }

    public async Task NewSignupToAdminsAsync(AppUser user, CancellationToken cancellationToken)
    {
        var admins = await db.Users.AsNoTracking().Where(x => x.Role == UserRole.Admin && x.Status == AccountStatus.Active && x.Email != null).ToListAsync(cancellationToken);
        foreach (var admin in admins)
            Send(admin.Email, $"New sign-up waiting: {user.DisplayName}", "admin_new_signup", "A new account is waiting for approval.", "A new account is waiting for approval",
                [
                    P($"Hi {FirstName(admin)},"),
                    P("Someone has signed up to Glazion and is waiting for you to approve the account."),
                    Rows([("Name", user.DisplayName), ("Username", user.Username), ("Email", user.Email ?? "—")]),
                ],
                ("Review in Users", $"{O.AdminAppUrl.TrimEnd('/')}/users"), "You're receiving this because you're a Glazion admin.");
    }

    public void AccountApproved(AppUser user)
    {
        Send(user.Email, "Your Glazion account is approved", "account_approved", "You can sign in now.", "You're in",
            [
                P($"Hi {FirstName(user)},"),
                P($"Your Glazion account {user.Username} has been approved. You can sign in now."),
            ],
            ("Sign in to Glazion", AppFor(user)));
    }

    public void AccountCreatedByAdmin(AppUser user)
    {
        Send(user.Email, "Your Glazion account is ready", "account_created", "An admin has created your account.", "Your account is ready",
            [
                P($"Hi {FirstName(user)},"),
                P($"A Glazion admin has created an account for you. Your username is {user.Username}" + (user.ParticipantCode is null ? "." : $", and your participant code is {user.ParticipantCode}.")),
                P("Your admin will give you your password. You can change it any time with \"Forgot password?\" on the sign-in screen."),
            ],
            ("Open Glazion", AppFor(user)));
    }

    public void AccountDeleted(string? email, string name)
    {
        Send(email, "Your Glazion account has been deleted", "account_deleted", "Your account has been deleted.", "Your account has been deleted",
            [
                P($"Hi {name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? name},"),
                P("Your Glazion account has been deleted, as you asked, and you've been signed out everywhere."),
                P("Its records are kept in a restricted archive for 10 years, as the privacy policy explains, and then removed. If you change your mind, contact your Glazion admin: they can restore the account during that time."),
            ],
            ("Read the privacy policy", $"{O.MainAppUrl.TrimEnd('/')}/privacy"), "This is the last email you'll receive about this account.");
    }

    /// <summary>An admin brought a deleted account back: a link to choose a new password.</summary>
    public void AccountRestored(AppUser user, string token, int minutes)
    {
        var link = $"{O.MainAppUrl.TrimEnd('/')}/reset-password?token={Uri.EscapeDataString(token)}" + (user.Role == UserRole.Admin ? "&app=admin" : "&app=capture");
        Send(user.Email, "Your Glazion account has been restored", "account_restored", "Choose a new password to sign in again.", "Your account is back",
            [
                P($"Hi {FirstName(user)},"),
                P($"A Glazion admin has restored your account {user.Username}, with everything it had before it was deleted."),
                P("Choose a new password to sign in again."),
                Note(minutes >= 120 ? $"The link works once and expires in {minutes / 60} hours." : $"The link works once and expires in {minutes} minutes."),
            ],
            ("Choose a password", link), "You're receiving this because your Glazion account was restored.");
    }

    // ---- Lab work ----

    public async Task TasksAssignedAsync(IReadOnlyList<TileTaskDto> tasks, CancellationToken cancellationToken)
    {
        foreach (var group in tasks.GroupBy(t => t.AssignedUserId))
        {
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == group.Key, cancellationToken);
            if (user is null) continue;
            var list = group.ToList();
            var due = list.Select(t => t.DueOn).Where(d => d is not null).Min();
            var shown = list.Take(12).Select(t => (t.RecipeCode ?? t.RecipeName, $"{t.RecipeName} · {Clay(t.ClayBody)}")).ToList();
            var more = list.Count - shown.Count;
            Send(user.Email, list.Count == 1 ? "You have a new tile to make" : $"You have {list.Count} new tiles to make", "tasks_assigned",
                $"{list.Count} new {(list.Count == 1 ? "tile" : "tiles")} in Glazion.", list.Count == 1 ? "A new tile to make" : $"{list.Count} new tiles to make",
                [
                    P($"Hi {FirstName(user)},"),
                    P($"Your admin has given you {(list.Count == 1 ? "a tile" : $"{list.Count} tiles")} to make" + (due is null ? "." : $", due {Due(due)}.")),
                    Rows(shown),
                    .. (more > 0 ? new[] { P($"And {more} more in the app.") } : []),
                    .. (list.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Note))?.Note is { } note ? new[] { Note(note) } : []),
                    P("Open Capture and press Start on each tile to see its recipe."),
                ],
                ("Open your tasks", O.CaptureAppUrl.TrimEnd('/')));
        }
    }

    public async Task TilesReturnedAsync(IReadOnlyList<TileTaskDto> tasks, string reason, CancellationToken cancellationToken)
    {
        foreach (var group in tasks.GroupBy(t => t.AssignedUserId))
        {
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == group.Key, cancellationToken);
            if (user is null) continue;
            var list = group.ToList();
            Send(user.Email, list.Count == 1 ? "A tile needs making again" : $"{list.Count} tiles need making again", "tiles_returned",
                "Your admin checked your tiles and sent some back.", list.Count == 1 ? "A tile needs making again" : $"{list.Count} tiles need making again",
                [
                    P($"Hi {FirstName(user)},"),
                    P("Your admin checked your tiles and sent " + (list.Count == 1 ? "this one" : "these") + " back to make again:"),
                    Rows(list.Select(t => (t.RecipeCode ?? t.RecipeName, $"{t.RecipeName} · {Clay(t.ClayBody)}"))),
                    Note($"Why: {reason}"),
                ],
                ("Open your tasks", O.CaptureAppUrl.TrimEnd('/')));
        }
    }

    public async Task ExperimentAssignedAsync(ExperimentDto experiment, CancellationToken cancellationToken)
    {
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == experiment.ParticipantUserId, cancellationToken);
        if (user is null) return;
        if (experiment.Blend is { } blend)
        {
            Send(user.Email, $"New {blend.Kind} blend to mix: {experiment.BaseCode}", "experiment_assigned", $"{experiment.Name}: {blend.Cups.Count} cups.", $"A new {blend.Kind} blend to mix",
                [
                    P($"Hi {FirstName(user)},"),
                    P($"Your admin has given you a {blend.Kind} blend on {experiment.BaseCode} · {experiment.Name}: {blend.Cups.Count} cups of {string.Join(", ", blend.Materials)}, {blend.TotalPercent.ToString("0.####", CultureInfo.InvariantCulture)}% in total in each."),
                    P("Each cup is mixed fresh. Open Capture to see what to weigh for every cup."),
                ],
                ("Open in Capture", $"{O.CaptureAppUrl.TrimEnd('/')}/experiments/{experiment.Id}"));
            return;
        }
        Send(user.Email, $"New base glaze to mix: {experiment.BaseCode}", "experiment_assigned", $"{experiment.Name}: {experiment.Stages.Count} colorant stages.", "A new base glaze to mix",
            [
                P($"Hi {FirstName(user)},"),
                P($"Your admin has given you {experiment.BaseCode} · {experiment.Name}: {experiment.CupCount} cups and {experiment.Stages.Count} colorant {(experiment.Stages.Count == 1 ? "stage" : "stages")}."),
                Rows(experiment.Stages.Select(s => ($"Stage {s.Number}", $"{s.Material} · {s.Summary}"))),
                P("Open Capture to see the base recipe and start stage 1."),
            ],
            ("Open in Capture", $"{O.CaptureAppUrl.TrimEnd('/')}/experiments/{experiment.Id}"));
    }

    /// <summary>Wraps a notification so that a fault in building it never fails the action that caused it.</summary>
    public async Task SafelyAsync(Func<Task> notify)
    {
        try { await notify(); }
        catch (Exception ex) { logger.LogError(ex, "Could not prepare a notification email"); }
    }
}

public static class NotificationsAccess
{
    /// <summary>The notifications for this request, or null outside a running app (controllers built directly in tests).</summary>
    public static Notifications? Notify(this Microsoft.AspNetCore.Mvc.ControllerBase controller) =>
        controller.HttpContext?.RequestServices?.GetService(typeof(Notifications)) as Notifications;
}
