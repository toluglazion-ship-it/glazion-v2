using System.Net;
using Glazion.Api.Contracts;
using Glazion.Api.Data;
using Glazion.Api.Domain;
using Glazion.Api.Email;
using Glazion.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Glazion.Api.Tests;

public sealed class EmailTests
{
    private readonly GlazionDbContext _db = new(new DbContextOptionsBuilder<GlazionDbContext>().UseInMemoryDatabase("email-" + Guid.NewGuid()).Options);
    private readonly PasswordService _passwords = new();
    private readonly EmailOutbox _outbox = new();
    private readonly IOptions<EmailOptions> _options = Options.Create(new EmailOptions { MainAppUrl = "https://main.test/" });

    private AuthService Auth => new(_db, _passwords, Options.Create(new Infrastructure.SessionOptions { AccessTokenMinutes = 15, RefreshTokenDays = 7 }), NullLogger<AuthService>.Instance);
    private Notifications Notify => new(_db, _outbox, _options, NullLogger<Notifications>.Instance);
    private PasswordResetService Resets => new(_db, Auth, Notify, _options, NullLogger<PasswordResetService>.Instance);

    private async Task<AppUser> AddUserAsync(string username, string? email, AccountStatus status = AccountStatus.Active)
    {
        var user = new AppUser { Id = Guid.NewGuid(), Username = username, DisplayName = "Ada Potter", Email = email, PasswordHash = _passwords.Hash("correct-horse"), Role = UserRole.User, Status = status };
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        return user;
    }

    private List<EmailMessage> Sent()
    {
        var sent = new List<EmailMessage>();
        while (_outbox.Reader.TryRead(out var message)) sent.Add(message);
        return sent;
    }

    private static string TokenFrom(EmailMessage message)
    {
        var start = message.Text.IndexOf("token=", StringComparison.Ordinal) + "token=".Length;
        var end = start;
        while (end < message.Text.Length && !char.IsWhiteSpace(message.Text[end]) && message.Text[end] != '&') end++;
        return Uri.UnescapeDataString(message.Text[start..end]);
    }

    [Fact]
    public async Task A_reset_link_sets_a_new_password_once_and_signs_out_everywhere()
    {
        var user = await AddUserAsync("potter", "ada@example.com");
        var login = await Auth.LoginAsync("potter", "correct-horse", CancellationToken.None);

        await Resets.RequestAsync("ADA@example.com", "capture", CancellationToken.None); // email, any case
        var email = Assert.Single(Sent());
        Assert.Equal(("ada@example.com", "password_reset"), (email.To, email.Tag));
        Assert.Contains("https://main.test/reset-password?token=", email.Html);
        Assert.Contains("&amp;app=capture", email.Html); // back to the app they asked from
        var token = TokenFrom(email);
        // Only a hash is stored, never the token itself.
        Assert.Equal(PasswordResetService.Hash(token), (await _db.PasswordResetTokens.SingleAsync()).TokenHash);

        // Too short a password changes nothing and keeps the link usable.
        await Assert.ThrowsAsync<ApiProblemException>(() => Resets.ResetAsync(token, "short", CancellationToken.None));
        await Resets.ResetAsync(token, "a-new-password", CancellationToken.None);

        await Auth.LoginAsync("potter", "a-new-password", CancellationToken.None);
        await Assert.ThrowsAsync<ApiProblemException>(() => Auth.RefreshAsync(login.Tokens.RefreshToken, CancellationToken.None));
        Assert.Equal("password_changed", Assert.Single(Sent()).Tag);

        // Used once; a second go is refused.
        Assert.Equal("invalid_token", (await Assert.ThrowsAsync<ApiProblemException>(() => Resets.ResetAsync(token, "another-password", CancellationToken.None))).Code);
        Assert.Equal(user.Id, (await _db.PasswordResetTokens.SingleAsync()).UserId);
    }

    [Fact]
    public async Task Asking_again_replaces_the_last_link_and_expired_links_are_refused()
    {
        await AddUserAsync("potter", "ada@example.com");
        await Resets.RequestAsync("potter", null, CancellationToken.None);
        var first = TokenFrom(Assert.Single(Sent()));
        await Resets.RequestAsync("potter", null, CancellationToken.None);
        var second = TokenFrom(Assert.Single(Sent()));

        Assert.Equal("invalid_token", (await Assert.ThrowsAsync<ApiProblemException>(() => Resets.ResetAsync(first, "a-new-password", CancellationToken.None))).Code);

        var row = await _db.PasswordResetTokens.SingleAsync(x => x.UsedAt == null);
        row.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();
        Assert.Equal("invalid_token", (await Assert.ThrowsAsync<ApiProblemException>(() => Resets.ResetAsync(second, "a-new-password", CancellationToken.None))).Code);
        Assert.Equal("invalid_token", (await Assert.ThrowsAsync<ApiProblemException>(() => Resets.ResetAsync("made-up", "a-new-password", CancellationToken.None))).Code);
    }

    [Fact]
    public async Task Nothing_is_sent_or_revealed_for_unknown_emailless_or_blocked_accounts()
    {
        await AddUserAsync("noemail", null);
        await AddUserAsync("blocked", "blocked@example.com", AccountStatus.Suspended);

        // Each one answers the same way as a real account: no error.
        await Resets.RequestAsync("nobody@example.com", "<script>", CancellationToken.None);
        await Resets.RequestAsync("noemail", "<script>", CancellationToken.None);
        await Resets.RequestAsync("blocked", "<script>", CancellationToken.None);

        Assert.Empty(Sent());
        Assert.Equal(0, await _db.PasswordResetTokens.CountAsync());
    }

    [Fact]
    public async Task Deleting_an_account_removes_its_reset_links()
    {
        var user = await AddUserAsync("potter", "ada@example.com");
        await Resets.RequestAsync("potter", null, CancellationToken.None);
        await Auth.DeleteAccountAsync(user.Id, "correct-horse", CancellationToken.None);
        Assert.Equal(0, await _db.PasswordResetTokens.CountAsync());
    }

    [Fact]
    public async Task New_signups_tell_the_person_and_every_active_admin_with_an_email()
    {
        var signup = await AddUserAsync("newbie", "new@example.com", AccountStatus.Pending);
        var admin = await AddUserAsync("boss", "boss@example.com");
        admin.Role = UserRole.Admin;
        var oldAdmin = await AddUserAsync("gone", "gone@example.com", AccountStatus.Disabled);
        oldAdmin.Role = UserRole.Admin;
        await _db.SaveChangesAsync();

        Notify.RegistrationReceived(signup);
        await Notify.NewSignupToAdminsAsync(signup, CancellationToken.None);

        var sent = Sent();
        Assert.Equal(["new@example.com", "boss@example.com"], sent.Select(x => x.To));
        Assert.Contains("newbie", sent[1].Text);
    }

    [Fact]
    public void Emails_are_branded_and_escape_what_people_typed()
    {
        var (html, text) = EmailTemplates.Render("https://main.test/mark.png", "Preview", "Hello <there>",
            [EmailTemplates.P("Name: <script>alert(1)</script>"), EmailTemplates.Rows([("Code", "A1-B1-1")])], ("Open", "https://capture.test/x?a=1&b=2"), "Footer");

        Assert.Contains("https://main.test/mark.png", html);
        Assert.Contains("Glazion", html);
        Assert.Contains("#0c2f7a", html); // the brand navy
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("https://capture.test/x?a=1&amp;b=2", html);
        // The plain-text copy carries everything too, with the link spelled out.
        Assert.Contains("Name: <script>alert(1)</script>", text);
        Assert.Contains("A1-B1-1", text);
        Assert.Contains("https://capture.test/x?a=1&b=2", text);
    }

    [Fact]
    public async Task Resend_gets_the_sender_recipient_content_and_key()
    {
        var handler = new Recording();
        var sender = new ResendEmailSender(new HttpClient(handler), Options.Create(new EmailOptions { ApiKey = "test-key", ReplyTo = "studio@example.com" }));

        await sender.SendAsync(new EmailMessage("ada@example.com", "Subject", "<p>Hi</p>", "Hi", "password_reset"), CancellationToken.None);

        Assert.Equal("https://api.resend.com/emails", handler.Uri);
        Assert.Equal("Bearer test-key", handler.Authorization);
        using var json = System.Text.Json.JsonDocument.Parse(handler.Body!);
        var root = json.RootElement;
        Assert.Equal("Glazion <no-reply@glazion.potterybytolu.com>", root.GetProperty("from").GetString());
        Assert.Equal("ada@example.com", root.GetProperty("to")[0].GetString());
        Assert.Equal("studio@example.com", root.GetProperty("reply_to").GetString());
        Assert.Equal("password_reset", root.GetProperty("tags")[0].GetProperty("value").GetString());

        handler.Status = HttpStatusCode.UnprocessableEntity;
        await Assert.ThrowsAsync<HttpRequestException>(() => sender.SendAsync(new EmailMessage("a@b.c", "S", "h", "t", "x"), CancellationToken.None));
    }

    private sealed class Recording : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string? Uri, Authorization, Body;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri!.ToString();
            Authorization = request.Headers.Authorization?.ToString();
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(Status) { Content = new StringContent("{}") };
        }
    }
}
