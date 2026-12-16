using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using OrderOutbox.Core.Exceptions;

namespace OrderOutbox.Api.Middleware;

public sealed class ExceptionHandlingMiddleware
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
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
        catch (Exception ex)
        {
            if (context.Response.HasStarted)
            {
                _logger.LogError(ex, "Unhandled exception after the response started.");
                throw;
            }

            var (statusCode, title, detail) = Map(ex);
            if (statusCode >= StatusCodes.Status500InternalServerError)
            {
                _logger.LogError(ex, "Unhandled exception for {Method} {Path}.", context.Request.Method, context.Request.Path);
            }
            else
            {
                _logger.LogInformation(
                    "Request failed with status {StatusCode}: {Detail}",
                    statusCode,
                    detail);
            }

            context.Response.Clear();
            context.Response.StatusCode = statusCode;
            context.Response.ContentType = "application/problem+json";

            var problem = new ProblemDetails
            {
                Status = statusCode,
                Title = title,
                Detail = detail,
                Instance = context.Request.Path
            };
            problem.Extensions["traceId"] = context.TraceIdentifier;

            await context.Response.WriteAsync(JsonSerializer.Serialize(problem, JsonOptions));
        }
    }

    private static (int StatusCode, string Title, string Detail) Map(Exception exception) =>
        exception switch
        {
            DomainValidationException ex => (StatusCodes.Status400BadRequest, "Validation failed", ex.Message),
            EntityNotFoundException ex => (StatusCodes.Status404NotFound, "Resource not found", ex.Message),
            DuplicateSkuException ex => (StatusCodes.Status409Conflict, "Duplicate SKU", ex.Message),
            InsufficientStockException ex => (StatusCodes.Status409Conflict, "Insufficient stock", ex.Message),
            _ => (StatusCodes.Status500InternalServerError, "Unexpected error", "The server could not complete the request.")
        };
}
