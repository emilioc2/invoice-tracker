namespace InvoiceTracker.Infrastructure.Identity;

/// <summary>
/// Failed-login counting and lockout state (see architecture.md's "Account lockout"). Used instead
/// of <c>UserManager.AccessFailedAsync</c>, which can lose counts when failures arrive in parallel.
/// </summary>
public interface ILoginAttemptStore
{
    /// <summary>Counts a failure, locking the identity at the limit. No effect while locked.</summary>
    Task RecordFailureAsync(Guid userId);

    /// <summary>Clears the count unless the identity is locked; false if no row was updated.</summary>
    Task<bool> TryClearOnAcceptedPasswordAsync(Guid userId);

    /// <summary>Clears the count and any lockout.</summary>
    Task ClearOnPasswordResetAsync(Guid userId);
}
