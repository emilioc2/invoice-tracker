namespace InvoiceTracker.Application.Invoices.Common;

/// <summary>User ids, the idempotency key and BusinessId are deliberately not exposed.</summary>
public record PaymentDto(
    Guid Id,
    decimal Amount,
    DateOnly PaidAt,
    string? Method,
    string? Reference,
    DateTime CreatedAt,
    DateTime? VoidedAt,
    string? VoidReason);
