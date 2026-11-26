using FluentAssertions;
using InvoiceTracker.Infrastructure;
using InvoiceTracker.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace InvoiceTracker.UnitTests.Auth;

public class IdentityServiceLockoutTests
{
    private const string Email = "owner@example.com";

    private readonly UserManager<ApplicationUser> _userManager = Substitute.For<UserManager<ApplicationUser>>(
        Substitute.For<IUserStore<ApplicationUser>>(), null, null, null, null, null, null, null, null);
    private readonly ILoginAttemptStore _attempts = Substitute.For<ILoginAttemptStore>();
    private readonly ApplicationUser _user = new() { Id = Guid.NewGuid(), Email = Email, MustChangePassword = true };
    private readonly IdentityService _service;

    public IdentityServiceLockoutTests()
    {
        _userManager.FindByEmailAsync(Email).Returns(_user);
        _userManager.CheckPasswordAsync(_user, "right").Returns(true);
        _userManager.CheckPasswordAsync(_user, "wrong").Returns(false);
        _attempts.TryClearOnAcceptedPasswordAsync(_user.Id).Returns(true);
        // No database: only SetPasswordAsync uses it, and that is covered against real Postgres.
        _service = new IdentityService(_userManager, _attempts, null!);
    }

    [Fact]
    public void IdentityOptions_LockAfterFiveAttemptsForFifteenMinutes_IncludingNewUsers()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(new ConfigurationBuilder().Build(), Substitute.For<IHostEnvironment>());
        using var provider = services.BuildServiceProvider();

        var lockout = provider.GetRequiredService<IOptions<IdentityOptions>>().Value.Lockout;

        lockout.MaxFailedAccessAttempts.Should().Be(5);
        lockout.DefaultLockoutTimeSpan.Should().Be(TimeSpan.FromMinutes(15));
        lockout.AllowedForNewUsers.Should().BeTrue();
    }

    [Fact]
    public async Task UnknownEmail_ReturnsNull_AndRecordsNothing()
    {
        var result = await _service.ValidateCredentialsAsync("nobody@example.com", "right");

        result.Should().BeNull();
        _attempts.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task WrongPassword_RecordsOneFailure_AndReturnsNull()
    {
        var result = await _service.ValidateCredentialsAsync(Email, "wrong");

        result.Should().BeNull();
        await _attempts.Received(1).RecordFailureAsync(_user.Id);
        _attempts.ReceivedCalls().Should().HaveCount(1);
    }

    [Theory]
    [InlineData("right")]
    [InlineData("wrong")]
    public async Task LockedIdentity_ReturnsNull_StillVerifiesThePassword_AndRecordsNothing(string password)
    {
        _userManager.IsLockedOutAsync(_user).Returns(true);

        var result = await _service.ValidateCredentialsAsync(Email, password);

        result.Should().BeNull();
        await _userManager.Received(1).CheckPasswordAsync(_user, password);
        _attempts.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task CorrectPassword_ClearsTheCount_AndReturnsTheIdentity()
    {
        var result = await _service.ValidateCredentialsAsync(Email, "right");

        result.Should().NotBeNull();
        result!.Id.Should().Be(_user.Id);
        result.MustChangePassword.Should().BeTrue();
        await _attempts.Received(1).TryClearOnAcceptedPasswordAsync(_user.Id);
    }

    [Fact]
    public async Task CorrectPassword_ReturnsNull_WhenTheClearUpdatesNoRow()
    {
        _attempts.TryClearOnAcceptedPasswordAsync(_user.Id).Returns(false);

        var result = await _service.ValidateCredentialsAsync(Email, "right");

        result.Should().BeNull();
    }

    [Fact]
    public async Task SuccessfulPasswordReset_ClearsTheCountAndLockout()
    {
        _userManager.ResetPasswordAsync(_user, "token", "NewPassword1").Returns(IdentityResult.Success);

        var result = await _service.ResetPasswordAsync(Email, "token", "NewPassword1");

        result.Succeeded.Should().BeTrue();
        await _attempts.Received(1).ClearOnPasswordResetAsync(_user.Id);
    }

    [Fact]
    public async Task FailedPasswordReset_ClearsNothing()
    {
        _userManager.ResetPasswordAsync(_user, "token", "NewPassword1")
            .Returns(IdentityResult.Failed(new IdentityError { Description = "Invalid token." }));

        var result = await _service.ResetPasswordAsync(Email, "token", "NewPassword1");

        result.Succeeded.Should().BeFalse();
        _attempts.ReceivedCalls().Should().BeEmpty();
    }
}
