namespace InvoiceTracker.UnitTests.TestSupport;

public sealed class SettableTimeProvider : TimeProvider
{
    public DateTimeOffset UtcNow { get; set; }

    public override DateTimeOffset GetUtcNow() => UtcNow;
}
