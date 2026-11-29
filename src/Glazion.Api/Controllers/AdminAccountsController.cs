using Glazion.Api.Accounts;
using Glazion.Api.Contracts;
using Glazion.Api.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Glazion.Api.Controllers;

/// <summary>
/// Deleted accounts (kept for 10 years, restorable), legal hold and the full export of an account. Admins only; every
/// restore, hold and export is recorded in the account's history.
/// </summary>
[ApiController]
[Route("api/v2/admin")]
[Authorize(Roles = "Admin")]
public sealed class AdminAccountsController(AccountArchiveService accounts) : ControllerBase
{
    /// <summary>Deleted accounts, newest first, by who they were. search: name, username, email or participant code.</summary>
    [HttpGet("deleted-accounts")]
    public Task<IReadOnlyList<DeletedAccountDto>> Deleted([FromQuery] string? search, CancellationToken cancellationToken) => accounts.ListDeletedAsync(search, cancellationToken);

    /// <summary>
    /// Brings a deleted account back with everything it had. It gets a new password: a link to choose one is emailed
    /// (a day to use it), or set one in Users when it has no email. 409 username_taken: pass another username.
    /// </summary>
    [HttpPost("deleted-accounts/{archiveId:guid}/restore")]
    public Task<RestoreAccountResponse> Restore(Guid archiveId, [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] RestoreAccountRequest? request,
        CancellationToken cancellationToken) => accounts.RestoreAsync(archiveId, request ?? new RestoreAccountRequest(null), User.GetUserId(), cancellationToken);

    /// <summary>Puts the account (live or deleted) on legal hold, with a reason (required), or lifts it.</summary>
    [HttpPut("users/{userId:guid}/legal-hold")]
    public Task<UserDto> LegalHold(Guid userId, LegalHoldRequest request, CancellationToken cancellationToken) =>
        accounts.SetLegalHoldAsync(userId, request, User.GetUserId(), cancellationToken);

    /// <summary>What happened to the account: deleted, restored, held, exported. Newest first.</summary>
    [HttpGet("users/{userId:guid}/history")]
    public Task<IReadOnlyList<AccountAuditEventDto>> History(Guid userId, CancellationToken cancellationToken) => accounts.HistoryAsync(userId, cancellationToken);

    /// <summary>Everything held about the account, live or deleted, as a JSON file. Recorded in its history.</summary>
    [HttpGet("users/{userId:guid}/export")]
    public async Task<IActionResult> Export(Guid userId, CancellationToken cancellationToken)
    {
        var (fileName, content) = await accounts.ExportAsync(userId, User.GetUserId(), cancellationToken);
        return File(content, "application/json", fileName);
    }
}
