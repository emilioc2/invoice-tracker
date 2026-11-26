using FluentAssertions;
using InvoiceTracker.Api.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace InvoiceTracker.UnitTests.Middleware;

/// <summary>
/// The invoice 409 itself is covered against real Postgres by the integration tests; this covers
/// that its invoice-specific message is not applied to a concurrency failure on anything else.
/// </summary>
public class ExceptionHandlingMiddlewareTests
{
    [Fact]
    public async Task ConcurrencyFailureWithoutAnInvoiceEntry_IsNotReportedAsAnInvoiceConflict()
    {
        var middleware = new ExceptionHandlingMiddleware(
            _ => throw new DbUpdateConcurrencyException("not an invoice"),
            NullLogger<ExceptionHandlingMiddleware>.Instance);
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
    }
}
