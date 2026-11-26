using InvoiceTracker.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InvoiceTracker.Infrastructure.Identity;

/// <summary>
/// Each operation is a single <c>UPDATE</c>, so PostgreSQL's row lock serializes concurrent
/// writers, and each writes a new <c>ConcurrencyStamp</c>, so a stale <c>UserManager</c> update of
/// the same identity fails instead of overwriting the count or lockout.
/// </summary>
public class LoginAttemptStore : ILoginAttemptStore
{
    private readonly ApplicationDbContext _dbContext;
    private readonly LockoutOptions _lockout;

    public LoginAttemptStore(ApplicationDbContext dbContext, IOptions<IdentityOptions> identityOptions)
    {
        _dbContext = dbContext;
        _lockout = identityOptions.Value.Lockout;
    }

    public async Task RecordFailureAsync(Guid userId)
    {
        var now = DateTimeOffset.UtcNow;
        var lockUntil = now.Add(_lockout.DefaultLockoutTimeSpan);
        var limit = _lockout.MaxFailedAccessAttempts;
        var stamp = Guid.NewGuid().ToString();

        await _dbContext.Database.ExecuteSqlAsync($"""
            UPDATE "AspNetUsers"
            SET "AccessFailedCount" = CASE WHEN "AccessFailedCount" + 1 >= {limit} THEN 0 ELSE "AccessFailedCount" + 1 END,
                "LockoutEnd" = CASE WHEN "AccessFailedCount" + 1 >= {limit} THEN {lockUntil} ELSE "LockoutEnd" END,
                "ConcurrencyStamp" = {stamp}
            WHERE "Id" = {userId} AND "LockoutEnabled" AND ("LockoutEnd" IS NULL OR "LockoutEnd" <= {now})
            """);
    }

    public async Task<bool> TryClearOnAcceptedPasswordAsync(Guid userId)
    {
        var now = DateTimeOffset.UtcNow;
        var stamp = Guid.NewGuid().ToString();

        var updated = await _dbContext.Database.ExecuteSqlAsync($"""
            UPDATE "AspNetUsers"
            SET "AccessFailedCount" = 0, "LockoutEnd" = NULL, "ConcurrencyStamp" = {stamp}
            WHERE "Id" = {userId} AND ("LockoutEnd" IS NULL OR "LockoutEnd" <= {now})
            """);

        return updated == 1;
    }

    public async Task ClearOnPasswordResetAsync(Guid userId)
    {
        var stamp = Guid.NewGuid().ToString();

        await _dbContext.Database.ExecuteSqlAsync($"""
            UPDATE "AspNetUsers"
            SET "AccessFailedCount" = 0, "LockoutEnd" = NULL, "ConcurrencyStamp" = {stamp}
            WHERE "Id" = {userId}
            """);
    }
}
