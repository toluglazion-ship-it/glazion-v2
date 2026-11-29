using System.Text.Json;
using Glazion.Api.Accounts;
using Glazion.Api.Contracts;
using Glazion.Api.Data;
using Glazion.Api.Domain;
using Glazion.Api.Email;
using Glazion.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Glazion.Api.Tests;

public sealed class AccountArchiveTests : IAsyncDisposable
{
    private readonly GlazionDbContext _db = new(new DbContextOptionsBuilder<GlazionDbContext>().UseInMemoryDatabase("archive-" + Guid.NewGuid()).Options);
    private readonly PasswordService _passwords = new();
    private readonly EmailOutbox _outbox = new();
    private readonly IOptions<EmailOptions> _email = Options.Create(new EmailOptions());
    private readonly AppUser _admin = new() { Id = Guid.NewGuid(), Username = "boss", DisplayName = "Tolu", Role = UserRole.Admin, Status = AccountStatus.Active, PasswordHash = "x" };

    private AuthService Auth => new(_db, _passwords, Options.Create(new Infrastructure.SessionOptions { AccessTokenMinutes = 15, RefreshTokenDays = 7 }), NullLogger<AuthService>.Instance);
    private Notifications Notify => new(_db, _outbox, _email, NullLogger<Notifications>.Instance);
    private AccountArchiveService Archive => new(_db, _passwords, new PasswordResetService(_db, Auth, Notify, _email, NullLogger<PasswordResetService>.Instance), Notify,
        NullLogger<AccountArchiveService>.Instance);

    public ValueTask DisposeAsync() => _db.DisposeAsync();

    private List<EmailMessage> Sent()
    {
        var sent = new List<EmailMessage>();
        while (_outbox.Reader.TryRead(out var message)) sent.Add(message);
        return sent;
    }

    /// <summary>Ada, with a conversation, a search and a tile, who then deletes her account.</summary>
    private async Task<(AppUser Ada, Guid ArchiveId)> DeletedAdaAsync()
    {
        var ada = new AppUser { Id = Guid.NewGuid(), Username = "ada", DisplayName = "Ada Potter", Email = "ada@example.com", ParticipantCode = "A1", Role = UserRole.User,
            Status = AccountStatus.Active, PasswordHash = _passwords.Hash("correct-horse") };
        var recipe = new Recipe { Id = Guid.NewGuid(), Name = "Celadon", Code = "A1-B1-1" };
        var conversation = new Conversation { Id = Guid.NewGuid(), OwnerUserId = ada.Id, Title = "Crazing" };
        _db.AddRange(_admin, ada, recipe, conversation,
            new ChatMessage { Id = Guid.NewGuid(), ConversationId = conversation.Id, Role = "user", Content = "Why does my glaze craze?" },
            new SearchRun { Id = Guid.NewGuid(), RequesterUserId = ada.Id, QueryType = "raw_recipe", QuerySnapshotJson = "{\"materials\":[]}" },
            new TileTask { Id = Guid.NewGuid(), RecipeId = recipe.Id, ClayBody = "stoneware", AssignedUserId = ada.Id, CreatedBy = _admin.Id, DoneAt = DateTimeOffset.UtcNow });
        await _db.SaveChangesAsync();
        await Auth.DeleteAccountAsync(ada.Id, "correct-horse", CancellationToken.None);
        _db.ChangeTracker.Clear();
        return (ada, (await _db.DeletedAccountArchives.SingleAsync()).Id);
    }

    [Fact]
    public async Task A_deleted_account_is_listed_by_who_it_was_and_restores_with_everything_it_had()
    {
        var (ada, archiveId) = await DeletedAdaAsync();

        var listed = Assert.Single(await Archive.ListDeletedAsync("ada", CancellationToken.None));
        Assert.Equal(("ada", "ada@example.com", 1, 1), (listed.Username, listed.Email, listed.Tasks, listed.Conversations));

        var restored = await Archive.RestoreAsync(archiveId, new RestoreAccountRequest(null), _admin.Id, CancellationToken.None);
        Assert.Equal(("ada", "Ada Potter", "ada@example.com", "A1", AccountStatus.Active), (restored.User.Username, restored.User.DisplayName, restored.User.Email, restored.User.ParticipantCode, restored.User.AccountStatus));
        Assert.True(restored.PasswordLinkEmailed);
        Assert.Empty(await _db.DeletedAccountArchives.ToListAsync());
        Assert.Null((await _db.Users.SingleAsync(x => x.Id == ada.Id)).DeletedAt);
        Assert.Equal(1, await _db.Conversations.CountAsync(c => c.OwnerUserId == ada.Id));

        // The old password is gone; the emailed link sets a new one, then she signs in as before.
        await Assert.ThrowsAsync<ApiProblemException>(() => Auth.LoginAsync("ada", "correct-horse", CancellationToken.None));
        var email = Assert.Single(Sent(), m => m.Tag == "account_restored");
        var start = email.Text.IndexOf("token=", StringComparison.Ordinal) + 6;
        var token = Uri.UnescapeDataString(email.Text[start..email.Text.IndexOf('&', start)]);
        await new PasswordResetService(_db, Auth, Notify, _email, NullLogger<PasswordResetService>.Instance).ResetAsync(token, "a-new-password", CancellationToken.None);
        await Auth.LoginAsync("ada", "a-new-password", CancellationToken.None);

        Assert.Equal(["restored", "deleted"], (await Archive.HistoryAsync(ada.Id, CancellationToken.None)).Select(h => h.Kind));
    }

    [Fact]
    public async Task Restoring_when_the_username_is_taken_asks_for_another()
    {
        var (_, archiveId) = await DeletedAdaAsync();
        _db.Users.Add(new AppUser { Id = Guid.NewGuid(), Username = "ada", DisplayName = "Another Ada", Role = UserRole.User, Status = AccountStatus.Active, PasswordHash = "x" });
        await _db.SaveChangesAsync();

        Assert.Equal("username_taken", (await Assert.ThrowsAsync<ApiProblemException>(() => Archive.RestoreAsync(archiveId, new RestoreAccountRequest(null), _admin.Id, CancellationToken.None))).Code);
        var restored = await Archive.RestoreAsync(archiveId, new RestoreAccountRequest("ada.potter"), _admin.Id, CancellationToken.None);
        Assert.Equal("ada.potter", restored.User.Username);
    }

    [Fact]
    public async Task After_ten_years_the_records_go_unless_the_account_is_on_legal_hold()
    {
        var (ada, _) = await DeletedAdaAsync();
        var tenYearsOn = DateTimeOffset.UtcNow.AddYears(10).AddDays(1);

        Assert.Equal("validation_error", (await Assert.ThrowsAsync<ApiProblemException>(() => Archive.SetLegalHoldAsync(ada.Id, new LegalHoldRequest(true, " "), _admin.Id, CancellationToken.None))).Code);
        var held = await Archive.SetLegalHoldAsync(ada.Id, new LegalHoldRequest(true, "Court order 2026/114"), _admin.Id, CancellationToken.None);
        Assert.True(held.LegalHold);

        // Not before the end of the period, and never while held.
        Assert.Equal(0, await Archive.PurgeAsync(DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal(0, await Archive.PurgeAsync(tenYearsOn, CancellationToken.None));
        Assert.Equal(1, await _db.Conversations.CountAsync());

        await Archive.SetLegalHoldAsync(ada.Id, new LegalHoldRequest(false, null), _admin.Id, CancellationToken.None);
        Assert.Equal(1, await Archive.PurgeAsync(tenYearsOn, CancellationToken.None));
        Assert.Equal((0, 0, 0), (await _db.Conversations.CountAsync(), await _db.ChatMessages.CountAsync(), await _db.SearchRuns.CountAsync()));
        Assert.Empty(await _db.DeletedAccountArchives.ToListAsync());
        Assert.Equal(1, await _db.TileTasks.CountAsync()); // lab work stays, belonging to no one
        // The "Ada (deleted)" kept on that work goes too.
        var forgotten = await _db.Users.AsNoTracking().SingleAsync(x => x.Id == ada.Id);
        Assert.Equal("Deleted user", forgotten.DisplayName);
        Assert.StartsWith("deleted-", forgotten.Username);
        Assert.Equal(["purged", "legal_hold_off", "legal_hold_on", "deleted"], (await Archive.HistoryAsync(ada.Id, CancellationToken.None)).Select(h => h.Kind));
    }

    [Fact]
    public async Task The_export_holds_everything_about_a_deleted_account_and_is_recorded()
    {
        var (ada, _) = await DeletedAdaAsync();

        var (fileName, content) = await Archive.ExportAsync(ada.Id, _admin.Id, CancellationToken.None);
        Assert.Equal($"glazion-account-ada-{DateTimeOffset.UtcNow:yyyy-MM-dd}.json", fileName);
        using var json = JsonDocument.Parse(content);
        var root = json.RootElement;
        Assert.Equal(("deleted", "ada", "ada@example.com", "A1"),
            (root.GetProperty("account").GetProperty("state").GetString(), root.GetProperty("account").GetProperty("username").GetString(),
             root.GetProperty("account").GetProperty("email").GetString(), root.GetProperty("account").GetProperty("participantCode").GetString()));
        Assert.Equal("Why does my glaze craze?", root.GetProperty("conversations")[0].GetProperty("messages")[0].GetProperty("text").GetString());
        Assert.Equal("A1-B1-1", root.GetProperty("tiles")[0].GetProperty("code").GetString());
        Assert.Equal(1, root.GetProperty("searches").GetArrayLength());
        Assert.Equal("boss", root.GetProperty("export").GetProperty("exportedBy").GetString());

        Assert.Equal("exported", (await Archive.HistoryAsync(ada.Id, CancellationToken.None))[0].Kind);
    }

    [Fact]
    public async Task Deleted_accounts_leave_the_users_list_and_cant_be_changed_until_restored()
    {
        var (ada, _) = await DeletedAdaAsync();
        var admin = new Glazion.Api.Controllers.AdminController(_db, _passwords, null!, Auth, NullLogger<Glazion.Api.Controllers.AdminController>.Instance)
        {
            ControllerContext = new() { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
                { User = new(new System.Security.Claims.ClaimsIdentity([new(System.Security.Claims.ClaimTypes.NameIdentifier, _admin.Id.ToString())], "test")) } },
        };

        var users = await admin.Users(null, null, null, null, CancellationToken.None);
        Assert.DoesNotContain(users.Items, u => u.Id == ada.Id);
        Assert.Equal("account_deleted", (await Assert.ThrowsAsync<ApiProblemException>(() => admin.SetStatus(ada.Id, new SetStatusRequest(AccountStatus.Active), CancellationToken.None))).Code);
    }
}
