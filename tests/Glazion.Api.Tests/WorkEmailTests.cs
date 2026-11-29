using Glazion.Api.Contracts;
using Glazion.Api.Data;
using Glazion.Api.Domain;
using Glazion.Api.Email;
using Glazion.Api.Infrastructure;
using Glazion.Api.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Glazion.Api.Tests;

public sealed class WorkEmailTests : IAsyncDisposable
{
    private readonly GlazionDbContext _db = new(new DbContextOptionsBuilder<GlazionDbContext>().UseInMemoryDatabase("work-email-" + Guid.NewGuid()).Options);
    private readonly EmailOutbox _outbox = new();
    private readonly IOptions<EmailOptions> _options = Options.Create(new EmailOptions { DigestHourUtc = DateTime.UtcNow.Hour });
    private readonly AppUser _admin = new() { Id = Guid.NewGuid(), Username = "boss", DisplayName = "Tolu", Email = "boss@example.com", Role = UserRole.Admin, Status = AccountStatus.Active };
    private readonly AppUser _ada = new() { Id = Guid.NewGuid(), Username = "ada", DisplayName = "Ada Potter", Email = "ada@example.com", Role = UserRole.User, Status = AccountStatus.Active, ParticipantCode = "A1" };
    private readonly AppUser _ben = new() { Id = Guid.NewGuid(), Username = "ben", DisplayName = "Ben", Email = "ben@example.com", Role = UserRole.User, Status = AccountStatus.Active, ParticipantCode = "A2" };
    private readonly Recipe _celadon = new() { Id = Guid.NewGuid(), Name = "Celadon", Code = "A1-B1-1" };
    private readonly Recipe _shino = new() { Id = Guid.NewGuid(), Name = "Shino", Code = "A1-B1-2" };

    private TileTaskService Tasks => new(_db, Options.Create(new IngestionOptions()), NullLogger<TileTaskService>.Instance);
    private Notifications Notify => new(_db, _outbox, _options, NullLogger<Notifications>.Instance);
    private WorkEmails Work => new(_db, Notify, _options, NullLogger<WorkEmails>.Instance);

    public ValueTask DisposeAsync() => _db.DisposeAsync();

    private async Task<List<Guid>> SetUpAsync(DateOnly? due = null)
    {
        _db.Users.AddRange(_admin, _ada, _ben);
        _db.Recipes.AddRange(_celadon, _shino);
        await _db.SaveChangesAsync();
        var assigned = await Tasks.AssignAsync(new AssignTileTasksRequest([_celadon.Id, _shino.Id], ["stoneware"], _ada.Id, due, null), _admin.Id, CancellationToken.None);
        _db.ChangeTracker.Clear();
        return assigned.Created.OrderBy(t => t.RecipeCode).Select(t => t.Id).ToList();
    }

    private List<EmailMessage> Sent()
    {
        var sent = new List<EmailMessage>();
        while (_outbox.Reader.TryRead(out var message)) sent.Add(message);
        return sent;
    }

    private static DateTimeOffset Later(int minutes) => DateTimeOffset.UtcNow.AddMinutes(minutes);

    [Fact]
    public async Task An_admins_changes_reach_the_participant_in_one_email_once_the_admin_has_finished()
    {
        var ids = await SetUpAsync();
        await Tasks.UpdateAsync(ids[0], new UpdateTileTaskRequest(new DateOnly(2030, 1, 20), null, "Thin coat this time", null), _admin.Id, CancellationToken.None);
        _db.ChangeTracker.Clear();
        await Tasks.CancelAsync(ids[1], new CancelTileTaskRequest("We have enough of this one", null), _admin.Id, CancellationToken.None);
        _db.ChangeTracker.Clear();

        // The admin may still be going: nothing yet.
        await Work.ProcessTaskEventsAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Empty(Sent());

        await Work.ProcessTaskEventsAsync(Later(2), CancellationToken.None);
        var email = Assert.Single(Sent());
        Assert.Equal(("ada@example.com", "tile_changes", "Changes to your Glazion tiles"), (email.To, email.Tag, email.Subject));
        Assert.Contains("Due 20 Jan 2030 · Note: Thin coat this time", email.Text);
        Assert.Contains("A1-B1-2 We have enough of this one", email.Text);

        // Each event is looked at once.
        await Work.ProcessTaskEventsAsync(Later(5), CancellationToken.None);
        Assert.Empty(Sent());
    }

    [Fact]
    public async Task Checked_tiles_tell_the_participant_to_fire_and_photograph_them()
    {
        var ids = await SetUpAsync();
        foreach (var id in ids)
        {
            await Tasks.StartAsync(_ada.Id, id, CancellationToken.None);
            await Tasks.MarkDoneAsync(_ada.Id, id, CancellationToken.None);
        }
        _db.ChangeTracker.Clear();
        await Tasks.ApproveAsync(ids, _admin.Id, CancellationToken.None);
        _db.ChangeTracker.Clear();

        await Work.ProcessTaskEventsAsync(Later(2), CancellationToken.None);
        var email = Assert.Single(Sent(), m => m.To == "ada@example.com");
        Assert.Equal("2 tiles are ready to fire and photograph", email.Subject);
        Assert.Contains("/to-photograph", email.Html);
    }

    [Fact]
    public async Task Tiles_made_reach_the_admins_once_the_participant_stops_and_only_those_still_waiting()
    {
        var ids = await SetUpAsync();
        foreach (var id in ids)
        {
            await Tasks.StartAsync(_ada.Id, id, CancellationToken.None);
            await Tasks.MarkDoneAsync(_ada.Id, id, CancellationToken.None);
        }
        await Tasks.UndoDoneAsync(_ada.Id, ids[1], CancellationToken.None); // changed her mind about one
        _db.ChangeTracker.Clear();

        await Work.ProcessTaskEventsAsync(Later(2), CancellationToken.None);
        Assert.Empty(Sent()); // she may still be marking

        await Work.ProcessTaskEventsAsync(Later(11), CancellationToken.None);
        var email = Assert.Single(Sent());
        Assert.Equal(("boss@example.com", "Ada Potter made A1-B1-1: ready to check"), (email.To, email.Subject));
        Assert.Contains("/tile-check", email.Html);
    }

    [Fact]
    public async Task Moving_a_tile_tells_the_participant_who_lost_it()
    {
        var ids = await SetUpAsync();
        await Tasks.ReassignAsync([ids[0]], _ben.Id, null, "Ada is away", null, single: true, _admin.Id, CancellationToken.None);
        _db.ChangeTracker.Clear();

        await Work.ProcessTaskEventsAsync(Later(2), CancellationToken.None);
        var email = Assert.Single(Sent());
        Assert.Equal(("ada@example.com", "A1-B1-1 was taken off your list"), (email.To, email.Subject));
        Assert.Contains("Given to another participant: Ada is away", email.Text);
    }

    [Fact]
    public async Task Reminders_go_once_for_overdue_tiles_stuck_photos_and_the_admins_morning_summary()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var ids = await SetUpAsync();
        // Due two days ago (a past date can't be given, so it's set as if time had passed).
        foreach (var task in await _db.TileTasks.ToListAsync()) task.DueOn = today.AddDays(-2);
        _db.Uploads.Add(new Upload
        {
            Id = Guid.NewGuid(), OwnerUserId = _ada.Id, RecipeId = _celadon.Id, ObjectKey = "k/1", OriginalFileName = "t.jpg", ContentType = "image/jpeg",
            Status = UploadStatus.AwaitingUpload, CreatedAt = DateTimeOffset.UtcNow.AddHours(-3),
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var now = DateTimeOffset.UtcNow;
        await Work.RemindAsync(now, CancellationToken.None);
        var sent = Sent();
        Assert.Equal(["reminder_overdue", "reminder_upload_stuck"], sent.Select(m => m.Tag).Order());
        Assert.Equal("2 tiles are overdue", sent.Single(m => m.Tag == "reminder_overdue").Subject);

        // Not again.
        await Work.RemindAsync(now.AddMinutes(15), CancellationToken.None);
        Assert.Empty(Sent());

        // The summary goes at its hour, once.
        // (The summary hour is set to this hour for the test.)
        await Work.SummaryAsync(now.AddHours(-2), CancellationToken.None);
        Assert.Empty(Sent());
        await Work.SummaryAsync(now, CancellationToken.None);
        var summary = Assert.Single(Sent());
        Assert.Equal(("boss@example.com", "admin_summary"), (summary.To, summary.Tag));
        Assert.Contains("2 tiles past the due date, not made", summary.Text);
        Assert.Contains("1 photo that never finished uploading", summary.Text);
        await Work.SummaryAsync(now.AddSeconds(1), CancellationToken.None);
        Assert.Empty(Sent());
    }

    [Fact]
    public async Task Changing_a_recipe_tells_whoever_still_has_to_make_it()
    {
        var ids = await SetUpAsync();
        await Tasks.StartAsync(_ada.Id, ids[0], CancellationToken.None);
        _db.ChangeTracker.Clear();

        await Notify.RecipeChangedAsync([_celadon.Id], CancellationToken.None);
        var email = Assert.Single(Sent());
        Assert.Equal(("ada@example.com", "The recipe for A1-B1-1 was changed"), (email.To, email.Subject));
        Assert.Contains("If you've already mixed or made it with the old recipe", email.Text);
    }
}
