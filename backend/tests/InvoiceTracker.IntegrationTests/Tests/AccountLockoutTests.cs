using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using InvoiceTracker.Application.Auth.Common;
using InvoiceTracker.Application.Common.Interfaces;
using InvoiceTracker.Infrastructure.Identity;
using InvoiceTracker.Infrastructure.Persistence;
using InvoiceTracker.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace InvoiceTracker.IntegrationTests.Tests;

/// <summary>
/// Account lockout against real Postgres (see architecture.md's "Account lockout"). Expiry is
/// tested by moving <c>LockoutEnd</c> into the past, never by waiting.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public class AccountLockoutTests : IntegrationTestBase
{
    private const string Password = "P@ssw0rd123!";
    private const string WrongPassword = "TotallyWrongPassword123!";

    public AccountLockoutTests(IntegrationTestWebApplicationFactory factory) : base(factory)
    {
    }

    [Fact]
    public async Task FourFailuresThenTheCorrectPassword_Succeeds_AndResetsTheCount()
    {
        var (_, auth) = await RegisterBusinessAsync("lock-reset-count", Password);

        await FailLoginAsync(auth.Email!, 4);
        (await LoadUserAsync(auth.Email!)).AccessFailedCount.Should().Be(4);

        (await LoginAsync(auth.Email!, Password)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await LoadUserAsync(auth.Email!)).AccessFailedCount.Should().Be(0);

        await FailLoginAsync(auth.Email!, 4);
        (await LoadUserAsync(auth.Email!)).LockoutEnd.Should().BeNull();
        (await LoginAsync(auth.Email!, Password)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task FiveFailures_LockForFifteenMinutes_AndTheResponseMatchesWrongPasswordAndUnknownEmail()
    {
        var (_, auth) = await RegisterBusinessAsync("lock-body", Password);

        var wrongPassword = await LoginAsync(auth.Email!, WrongPassword);
        await FailLoginAsync(auth.Email!, 4);

        var user = await LoadUserAsync(auth.Email!);
        user.LockoutEnd.Should().BeCloseTo(DateTimeOffset.UtcNow.AddMinutes(15), TimeSpan.FromMinutes(1));
        user.AccessFailedCount.Should().Be(0);

        var locked = await LoginAsync(auth.Email!, Password);
        var unknown = await LoginAsync(UniqueEmail("lock-nobody"), Password);

        locked.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var lockedBody = await ComparableBodyAsync(locked);
        lockedBody.Should().Be(await ComparableBodyAsync(wrongPassword));
        lockedBody.Should().Be(await ComparableBodyAsync(unknown));
    }

    [Fact]
    public async Task AttemptsWhileLocked_DoNotCountOrExtend_AndAfterExpiryTheCorrectPasswordSucceeds()
    {
        var (_, auth) = await RegisterBusinessAsync("lock-expiry", Password);
        await FailLoginAsync(auth.Email!, 5);
        var lockoutEnd = (await LoadUserAsync(auth.Email!)).LockoutEnd;
        lockoutEnd.Should().NotBeNull();

        await FailLoginAsync(auth.Email!, 1);
        (await LoginAsync(auth.Email!, Password)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var stillLocked = await LoadUserAsync(auth.Email!);
        stillLocked.LockoutEnd.Should().Be(lockoutEnd);
        stillLocked.AccessFailedCount.Should().Be(0);

        await ExpireLockoutAsync(auth.Email!);

        (await LoginAsync(auth.Email!, Password)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await LoadUserAsync(auth.Email!)).LockoutEnd.Should().BeNull();
    }

    [Fact]
    public async Task AfterExpiry_FailuresAreCountedFromZero()
    {
        var (_, auth) = await RegisterBusinessAsync("lock-recount", Password);
        await FailLoginAsync(auth.Email!, 5);
        await ExpireLockoutAsync(auth.Email!);

        await FailLoginAsync(auth.Email!, 4);

        (await LoadUserAsync(auth.Email!)).AccessFailedCount.Should().Be(4);
        (await LoginAsync(auth.Email!, Password)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task FourParallelWrongPasswords_AreAllCounted()
    {
        var (_, auth) = await RegisterBusinessAsync("lock-parallel4", Password);

        var responses = await LoginWhileRowIsLockedAsync(auth.Email!, WrongPassword, 4);

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Unauthorized);
        var user = await LoadUserAsync(auth.Email!);
        user.AccessFailedCount.Should().Be(4);
        user.LockoutEnd.Should().BeNull();
    }

    [Theory]
    [InlineData(5)]
    [InlineData(12)]
    public async Task FiveOrMoreParallelWrongPasswords_LockTheIdentity(int attempts)
    {
        var (_, auth) = await RegisterBusinessAsync($"lock-parallel{attempts}", Password);

        var responses = await LoginWhileRowIsLockedAsync(auth.Email!, WrongPassword, attempts);

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Unauthorized);
        var user = await LoadUserAsync(auth.Email!);
        user.LockoutEnd.Should().BeAfter(DateTimeOffset.UtcNow);
        user.AccessFailedCount.Should().Be(0, "attempts landing after the lockout are not counted");
    }

    [Fact]
    public async Task CorrectPassword_IsRejected_WhenALockoutIsWrittenWhileItIsBeingVerified()
    {
        var (_, auth) = await RegisterBusinessAsync("lock-race", Password);
        var lockoutEnd = DateTimeOffset.UtcNow.AddMinutes(15);

        // The request reads an unlocked identity, then blocks clearing it; the lockout commits first.
        var responses = await LoginWhileRowIsLockedAsync(auth.Email!, Password, 1,
            db => db.Users.Where(u => u.Email == auth.Email!)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnd, lockoutEnd)));

        responses.Single().StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await LoadUserAsync(auth.Email!)).LockoutEnd.Should().BeCloseTo(lockoutEnd, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task RecordedFailure_MakesAStaleUserManagerUpdateFail()
    {
        var (_, auth) = await RegisterBusinessAsync("lock-stamp", Password);
        using var scope = Factory.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var staleUser = (await userManager.FindByEmailAsync(auth.Email!))!;

        await FailLoginAsync(auth.Email!, 1);
        var result = await userManager.UpdateAsync(staleUser);

        result.Succeeded.Should().BeFalse();
        (await LoadUserAsync(auth.Email!)).AccessFailedCount.Should().Be(1);
    }

    [Fact]
    public async Task SuccessfulPasswordReset_Unlocks_AndTheNewPasswordLogsIn()
    {
        var (_, auth) = await RegisterBusinessAsync("lock-pw-reset", Password);
        await FailLoginAsync(auth.Email!, 5);
        var token = await RequestResetTokenAsync(auth.Email!);

        const string newPassword = "NewP@ssw0rd456!";
        var reset = await CreateClient().PostAsJsonAsync("/api/auth/reset-password",
            new { Email = auth.Email!, Token = token, NewPassword = newPassword });

        reset.StatusCode.Should().Be(HttpStatusCode.OK);
        var user = await LoadUserAsync(auth.Email!);
        user.LockoutEnd.Should().BeNull();
        user.AccessFailedCount.Should().Be(0);
        (await LoginAsync(auth.Email!, newPassword)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task FailedPasswordReset_LeavesTheIdentityLocked()
    {
        var (_, auth) = await RegisterBusinessAsync("lock-bad-reset", Password);
        await FailLoginAsync(auth.Email!, 5);
        var lockoutEnd = (await LoadUserAsync(auth.Email!)).LockoutEnd;
        lockoutEnd.Should().NotBeNull();

        var reset = await CreateClient().PostAsJsonAsync("/api/auth/reset-password",
            new { Email = auth.Email!, Token = "not-a-real-token", NewPassword = "NewP@ssw0rd456!" });

        reset.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await LoadUserAsync(auth.Email!)).LockoutEnd.Should().Be(lockoutEnd);
        (await LoginAsync(auth.Email!, Password)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Lockout_AppliesAcrossBusinesses_ButIssuedTokensKeepWorking()
    {
        var (ownerClient, auth) = await RegisterBusinessAsync("lock-multi", Password);
        var addBusiness = await ownerClient.PostAsJsonAsync("/api/auth/businesses", new
        {
            BusinessName = $"Lock Multi B {Guid.NewGuid():N}",
            BusinessEmail = UniqueEmail("lock-multi-b")
        });
        addBusiness.EnsureSuccessStatusCode();
        var secondBusiness = (await addBusiness.Content.ReadFromJsonAsync<AuthResultDto>())!;

        await FailLoginAsync(auth.Email!, 5);

        (await LoginAsync(auth.Email!, Password)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await ownerClient.GetAsync("/api/dashboard/summary")).StatusCode.Should().Be(HttpStatusCode.OK);
        var switched = await ownerClient.PostAsJsonAsync("/api/auth/switch-business",
            new { secondBusiness.BusinessId });
        switched.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task RegisteredOwnerAndOwnerCreatedStaff_HaveLockoutEnabled()
    {
        var (ownerClient, auth) = await RegisterBusinessAsync("lock-enabled", Password);
        var staffEmail = UniqueEmail("lock-enabled-staff");
        (await ownerClient.PostAsJsonAsync("/api/users", new { Email = staffEmail })).EnsureSuccessStatusCode();

        (await LoadUserAsync(auth.Email!)).LockoutEnabled.Should().BeTrue();
        (await LoadUserAsync(staffEmail)).LockoutEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task ChangePassword_KeepsThePassword_WhenAFailedLoginLandsBetweenRemoveAndAdd()
    {
        await ChangePasswordWithAFailedLoginAfterAsync(user => user.PasswordHash is null);
    }

    [Fact]
    public async Task ChangePassword_ClearsMustChangePassword_WhenAFailedLoginLandsBeforeTheClear()
    {
        await ChangePasswordWithAFailedLoginAfterAsync(user => user.PasswordHash is not null && user.MustChangePassword);
    }

    [Fact]
    public async Task SetPassword_RejectedNewPassword_LeavesTheOldPassword()
    {
        var (_, auth) = await RegisterBusinessAsync("lock-set-rejected", Password);
        using (var scope = Factory.Services.CreateScope())
        {
            var identityService = scope.ServiceProvider.GetRequiredService<IIdentityService>();

            var result = await identityService.SetPasswordAsync(auth.UserId!.Value, "weak");

            result.Succeeded.Should().BeFalse();
        }

        (await LoginAsync(auth.Email!, Password)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    /// A temp-password Staff user changes password while a wrong-password login runs right after the
    /// save matching <paramref name="after"/>. The login either completes there or blocks on the
    /// identity's row until the change commits; the change must succeed in full either way.
    /// </summary>
    private async Task ChangePasswordWithAFailedLoginAfterAsync(Func<ApplicationUser, bool> after)
    {
        var (ownerClient, _) = await RegisterBusinessAsync("lock-change", Password);
        var email = UniqueEmail("lock-change-staff");
        (await ownerClient.PostAsJsonAsync("/api/users", new { Email = email })).EnsureSuccessStatusCode();
        var tempPassword = Regex.Match(Factory.EmailSender.FindLatestTo(email)!.Body,
            @"Temporary password: (?<password>[^.\s]+)\.").Groups["password"].Value;
        var staffAuth = (await (await LoginAsync(email, tempPassword)).Content.ReadFromJsonAsync<AuthResultDto>())!;
        var staffClient = Authorize(CreateClient(), staffAuth.AccessToken);
        var userId = (await LoadUserAsync(email)).Id;

        const string newPassword = "BrandNewPassword1";
        Task<HttpResponseMessage>? failedLogin = null;
        HttpResponseMessage change;
        using (Factory.CompetingWrites.AfterNextSaveOfUser(userId, after, async () =>
        {
            failedLogin = Task.Run(() => LoginAsync(email, WrongPassword));
            await WaitUntilCompletedOrBlockedAsync(failedLogin);
        }))
        {
            change = await staffClient.PostAsJsonAsync("/api/auth/change-password", new { NewPassword = newPassword });
        }

        failedLogin.Should().NotBeNull("the competing login should have run");
        (await failedLogin!).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var user = await LoadUserAsync(email);
        user.PasswordHash.Should().NotBeNull("an identity must never be left without a password");
        change.StatusCode.Should().Be(HttpStatusCode.NoContent);
        user.MustChangePassword.Should().BeFalse();
        user.AccessFailedCount.Should().Be(1, "the competing failure is still counted");
        (await LoginAsync(email, newPassword)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task WaitUntilCompletedOrBlockedAsync(Task competing)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!competing.IsCompleted && await CountLockWaitersAsync() == 0)
        {
            DateTime.UtcNow.Should().BeBefore(deadline);
            await Task.Delay(50);
        }
    }

    private async Task<int> CountLockWaitersAsync()
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.Database
            .SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'""")
            .SingleAsync();
    }

    [Fact]
    public async Task Migration_EnablesLockout_OnAnExistingIdentityThatHadItOff()
    {
        // Its own database on the shared container, so it can be migrated in two steps.
        var connectionString = new NpgsqlConnectionStringBuilder(Factory.ConnectionString)
        {
            Database = $"lockout_migration_{Guid.NewGuid():N}",
            Pooling = false
        }.ConnectionString;
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connectionString).Options;
        await using var db = new ApplicationDbContext(options);

        try
        {
            await db.GetService<IMigrator>().MigrateAsync("20261126110052_AddMultiInstanceSupport");
            db.Users.Add(new ApplicationUser { Id = Guid.NewGuid(), UserName = "old@example.com", LockoutEnabled = false });
            await db.SaveChangesAsync();

            await db.Database.MigrateAsync();

            (await db.Users.AsNoTracking().SingleAsync()).LockoutEnabled.Should().BeTrue();
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    private Task<HttpResponseMessage> LoginAsync(string email, string password) =>
        CreateClient().PostAsJsonAsync("/api/auth/login", new { Email = email, Password = password });

    private async Task FailLoginAsync(string email, int times)
    {
        for (var i = 0; i < times; i++)
        {
            (await LoginAsync(email, WrongPassword)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    /// <summary>
    /// Forces the requests to overlap instead of relying on timing: holds the identity's row lock,
    /// starts the logins, waits until every one of them is blocked trying to write that row (so all
    /// have already read it), then commits.
    /// </summary>
    private async Task<HttpResponseMessage[]> LoginWhileRowIsLockedAsync(
        string email, string password, int count, Func<ApplicationDbContext, Task>? beforeRelease = null)
    {
        using var holderScope = Factory.Services.CreateScope();
        var holder = holderScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var transaction = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlAsync($"""SELECT 1 FROM "AspNetUsers" WHERE "Email" = {email} FOR UPDATE""");

        var logins = Enumerable.Range(0, count).Select(_ => Task.Run(() => LoginAsync(email, password))).ToArray();

        var deadline = DateTime.UtcNow.AddSeconds(15);
        var blocked = 0;
        while (blocked < count)
        {
            logins.Count(l => l.IsCompleted).Should().Be(0, "every login should be waiting on the identity's row lock");
            DateTime.UtcNow.Should().BeBefore(deadline, $"only {blocked} of {count} logins reached the row lock");
            await Task.Delay(50);
            blocked = await CountLockWaitersAsync();
        }

        if (beforeRelease is not null)
        {
            await beforeRelease(holder);
        }

        await transaction.CommitAsync();
        return await Task.WhenAll(logins);
    }

    private async Task<ApplicationUser> LoadUserAsync(string email)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.Users.AsNoTracking().SingleAsync(u => u.Email == email);
    }

    private async Task ExpireLockoutAsync(string email)
    {
        using var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var past = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.Users.Where(u => u.Email == email)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnd, past));
    }

    private async Task<string> RequestResetTokenAsync(string email)
    {
        (await CreateClient().PostAsJsonAsync("/api/auth/forgot-password", new { Email = email })).EnsureSuccessStatusCode();
        var sentEmail = Factory.EmailSender.FindLatestTo(email);
        var match = Regex.Match(sentEmail!.Body, @"reset-password\?email=[^&]+&token=(?<token>[^\s]+)");
        match.Success.Should().BeTrue();
        return Uri.UnescapeDataString(match.Groups["token"].Value);
    }

    /// <summary>The response body without per-request fields.</summary>
    private static async Task<string> ComparableBodyAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        body.Remove("traceId");
        return body.ToJsonString();
    }
}
