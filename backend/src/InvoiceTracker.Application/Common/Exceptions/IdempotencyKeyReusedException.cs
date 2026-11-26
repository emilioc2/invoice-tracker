namespace InvoiceTracker.Application.Common.Exceptions;

/// <summary>
/// The email provider rejected an idempotency key because it was already used with a different
/// payload. Retrying is not safe: the earlier request may already have been delivered.
/// </summary>
public class IdempotencyKeyReusedException : Exception
{
    public IdempotencyKeyReusedException(string message) : base(message)
    {
    }
}
