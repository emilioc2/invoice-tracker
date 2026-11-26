using System.Net;
using System.Text.Json;
using InvoiceTracker.Application.Common.Exceptions;
using InvoiceTracker.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace InvoiceTracker.Api.Middleware;

/// <summary>
/// Translates Application-layer exceptions into clean HTTP status codes instead of letting them
/// surface as a bare 500 — e.g. a bad login must come back as 401/400, not an unhandled error.
/// </summary>
public class ExceptionHandlingMiddleware
{
    private const string InvoiceChangedTitle = "This invoice was changed by someone else. Review it and try again.";

    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionHandlingMiddleware> _logger;

    public ExceptionHandlingMiddleware(RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (Exception exception)
        {
            await HandleExceptionAsync(context, exception);
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        context.Response.ContentType = "application/json";

        object payload;

        switch (exception)
        {
            case ValidationException validationException:
                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                payload = new { title = "Validation failed.", errors = validationException.Errors };
                break;

            case AuthenticationFailedException authenticationFailedException:
                context.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                payload = new { title = authenticationFailedException.Message };
                break;

            case IdentityOperationException identityOperationException:
                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                payload = new { title = "Request could not be completed.", errors = identityOperationException.Errors };
                break;

            case NotFoundException notFoundException:
                context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                payload = new { title = notFoundException.Message };
                break;

            case ConflictException conflictException:
                context.Response.StatusCode = (int)HttpStatusCode.Conflict;
                payload = new { title = conflictException.Message };
                break;

            // A lost optimistic-concurrency race on an invoice (see architecture.md's "Optimistic
            // concurrency on Invoice"). Line items are included because a competing update may have
            // already deleted the rows this one tried to replace. Limited to invoice entries so the
            // message is never shown for some other entity.
            case DbUpdateConcurrencyException concurrencyException
                when concurrencyException.Entries.Any(e => e.Entity is Invoice or InvoiceLineItem or Payment):
                context.Response.StatusCode = (int)HttpStatusCode.Conflict;
                payload = new { title = InvoiceChangedTitle };
                break;

            // The same lost race, seen as a duplicate idempotency key: another request with this
            // key was saved first. Repeating the request returns the current invoice.
            case DbUpdateException
            {
                InnerException: PostgresException
                {
                    SqlState: PostgresErrorCodes.UniqueViolation,
                    ConstraintName: "IX_Payments_InvoiceId_IdempotencyKey"
                }
            }:
                context.Response.StatusCode = (int)HttpStatusCode.Conflict;
                payload = new { title = InvoiceChangedTitle };
                break;

            case BadRequestException badRequestException:
                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                payload = new { title = badRequestException.Message };
                break;

            default:
                _logger.LogError(exception, "Unhandled exception");
                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                payload = new { title = "An unexpected error occurred." };
                break;
        }

        await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
    }
}
