using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Validation;
using SekibanDcbDeciderAws.ApiService.Views;

namespace SekibanDcbDeciderAws.ApiService.Exceptions;

/// <summary>
/// Global exception handler that maps exceptions to appropriate HTTP responses
/// </summary>
public class GlobalExceptionHandler : IExceptionHandler
{
    private readonly ILogger<GlobalExceptionHandler> _logger;

    public GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger)
    {
        _logger = logger;
    }

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var problemDetails = exception switch
        {
            BadHttpRequestException badRequest => new ProblemDetails
            {
                Status = badRequest.StatusCode,
                Title = "Bad Request",
                Detail = badRequest.Message
            },

            NotFoundException notFound => new ProblemDetails
            {
                Status = StatusCodes.Status404NotFound,
                Title = "Resource Not Found",
                Detail = notFound.Message,
                Type = "https://tools.ietf.org/html/rfc7231#section-6.5.4",
                Extensions =
                {
                    ["resourceType"] = notFound.ResourceType,
                    ["resourceId"] = notFound.ResourceId
                }
            },

            ValidationException validation => new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "Validation Error",
                Detail = validation.Message,
                Type = "https://tools.ietf.org/html/rfc7231#section-6.5.1",
                Extensions =
                {
                    ["errors"] = validation.Errors ?? new Dictionary<string, string[]>()
                }
            },

            ConflictException conflict => new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = "Conflict",
                Detail = conflict.Message,
                Type = "https://tools.ietf.org/html/rfc7231#section-6.5.8"
            },

            // Optimistic concurrency: another command wrote to a tag this command read (for example a
            // reservation cancelled while an approval decision was being recorded). Retrying with fresh
            // state is safe.
            Exception concurrency when IsConcurrencyConflict(concurrency) => new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = "Conflict",
                Detail = "The data was changed by someone else. Reload and try again.",
                Type = "https://tools.ietf.org/html/rfc7231#section-6.5.8"
            },

            ViewNotUpToDateException notUpToDate => new ProblemDetails
            {
                Status = StatusCodes.Status504GatewayTimeout,
                Title = "List Not Up To Date",
                Detail = notUpToDate.Message,
                Type = "https://tools.ietf.org/html/rfc7231#section-6.6.5"
            },

            SekibanValidationException sekibanValidation => new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "Validation Error",
                Detail = sekibanValidation.Message,
                Type = "https://tools.ietf.org/html/rfc7231#section-6.5.1",
                Extensions =
                {
                    ["errors"] = sekibanValidation.Errors
                        .GroupBy(error => error.PropertyName)
                        .ToDictionary(group => group.Key, group => group.Select(error => error.ErrorMessage).ToArray())
                }
            },

            System.ComponentModel.DataAnnotations.ValidationException dataAnnotations => new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "Validation Error",
                Detail = dataAnnotations.Message,
                Type = "https://tools.ietf.org/html/rfc7231#section-6.5.1",
                Extensions =
                {
                    ["errors"] = dataAnnotations.ValidationResult.MemberNames
                        .Distinct()
                        .ToDictionary(member => member, _ => new[] { dataAnnotations.ValidationResult.ErrorMessage ?? dataAnnotations.Message })
                }
            },

            // Thrown by command handlers when the acting user may not perform the action
            // (for example cancelling someone else's reservation).
            UnauthorizedAccessException forbidden => new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = "Forbidden",
                Detail = forbidden.Message,
                Type = "https://tools.ietf.org/html/rfc7231#section-6.5.3"
            },

            ApplicationException appEx => new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "Bad Request",
                Detail = appEx.Message,
                Type = "https://tools.ietf.org/html/rfc7231#section-6.5.1"
            },

            _ => new ProblemDetails
            {
                Status = StatusCodes.Status500InternalServerError,
                Title = "Internal Server Error",
                Detail = "An unexpected error occurred while processing your request.",
                Type = "https://tools.ietf.org/html/rfc7231#section-6.6.1"
            }
        };

        // Log the exception
        LogException(exception, problemDetails.Status!.Value);

        // Set response status code
        httpContext.Response.StatusCode = problemDetails.Status.Value;

        // Write ProblemDetails response
        await httpContext.Response.WriteAsJsonAsync(problemDetails, cancellationToken);

        return true; // Exception was handled
    }

    /// <summary>
    ///     The library reports a tag consistency conflict as an InvalidOperationException whose message starts
    ///     with "Failed to reserve tags:" (the tag was modified after the command read it), and a store-side
    ///     conditional append conflict as <see cref="ExpectedTagPositionConflictException" />.
    /// </summary>
    internal static bool IsConcurrencyConflict(Exception exception) =>
        exception is ExpectedTagPositionConflictException
        || (exception is InvalidOperationException invalid
            && invalid.Message.StartsWith("Failed to reserve tags:", StringComparison.Ordinal));

    private void LogException(Exception exception, int statusCode)
    {
        var logLevel = statusCode switch
        {
            >= 500 => LogLevel.Error,
            >= 400 => LogLevel.Warning,
            _ => LogLevel.Information
        };

        _logger.Log(
            logLevel,
            exception,
            "Exception occurred: {ExceptionType} - {Message}",
            exception.GetType().Name,
            exception.Message);
    }
}
