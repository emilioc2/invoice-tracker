using System.Net;
using System.Text.Json;
using InvoiceTracker.Application.Common.Exceptions;
using InvoiceTracker.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace InvoiceTracker.Api.Middleware;

/// <summary>
/// Translates Application-layer exceptions into clean HTTP status codes instead of letting them
/// surface as a bare 500 — e.g. a bad login must come back as 401/400, not an unhandled error.
/// </summary>
public class ExceptionHandlingMiddleware
{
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
                when concurrencyException.Entries.Any(e => e.Entity is Invoice or InvoiceLineItem):
                context.Response.StatusCode = (int)HttpStatusCode.Conflict;
                payload = new { title = "This invoice was changed by someone else. Review it and try again." };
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
