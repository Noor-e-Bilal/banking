using System.Text.Json;
using Banking.Domain.Common;

namespace Banking.Api.Middleware;

public sealed class DomainExceptionMiddleware(RequestDelegate next, ILogger<DomainExceptionMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (StepUpRequiredException stepUpEx)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                errorCode = "STEP_UP_REQUIRED",
                challengeId = stepUpEx.ChallengeId,
                nonce = stepUpEx.Nonce,
                canonicalPayload = stepUpEx.CanonicalPayload,
                expiresAt = stepUpEx.ExpiresAt
            }));
        }
        catch (DomainException domainEx)
        {
            logger.LogWarning(domainEx, "Domain rule rejected request: {Message}", domainEx.Message);
            context.Response.StatusCode = domainEx.HttpStatusCode;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                errorCode = domainEx.ErrorCode,
                message = domainEx.Message
            }));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled server error");
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                errorCode = "INTERNAL_ERROR",
                message = "An unexpected error occurred."
            }));
        }
    }
}
