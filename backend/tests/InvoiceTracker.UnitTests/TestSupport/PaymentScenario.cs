using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Domain.Enums;

namespace InvoiceTracker.UnitTests.TestSupport;

/// <summary>One business, client and invoice (Total 1000) with a ledger to match, saved to the database.</summary>
public sealed class PaymentScenario : IDisposable
{
    public static readonly DateTime Now = new(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc);
    public static readonly DateOnly Today = new(2026, 3, 10);

    public TestApplicationDbContext Db { get; } = TestApplicationDbContext.Create();
    public Business Business { get; } = InvoiceSeeding.MakeBusiness();
    public Client Client { get; }
    public Invoice Invoice { get; private set; } = null!;
    public TestCurrentUserService User { get; }
    public SettableTimeProvider Clock { get; } = new() { UtcNow = new DateTimeOffset(Now) };

    private PaymentScenario()
    {
        Client = InvoiceSeeding.MakeClient(Business.Id);
        User = new TestCurrentUserService(Business.Id);
    }

    /// <param name="paid">Amounts of non-voided payments already on the invoice.</param>
    public static async Task<PaymentScenario> CreateAsync(
        InvoiceStatus status, DateTime? dueDate = null, bool archived = false, params decimal[] paid)
    {
        var scenario = new PaymentScenario();
        var invoice = InvoiceSeeding.MakeInvoice(
            scenario.Business.Id, scenario.Client.Id, status, dueDate: dueDate ?? Now.Date.AddDays(10));
        invoice.ArchivedAt = archived ? Now : null;
        foreach (var amount in paid)
        {
            invoice.Payments.Add(MakePayment(invoice, amount));
            invoice.AmountPaid += amount;
        }

        scenario.Invoice = invoice;
        scenario.Db.AddRange(scenario.Business, scenario.Client, invoice);
        await scenario.Db.SaveChangesAsync();
        return scenario;
    }

    public static Payment MakePayment(Invoice invoice, decimal amount) => new()
    {
        Id = Guid.NewGuid(),
        BusinessId = invoice.BusinessId,
        InvoiceId = invoice.Id,
        Amount = amount,
        PaidAt = Today.AddDays(-1),
        IdempotencyKey = Guid.NewGuid(),
        RecordedByUserId = Guid.NewGuid(),
        CreatedAt = Now.AddDays(-1)
    };

    public void Dispose() => Db.Dispose();
}
