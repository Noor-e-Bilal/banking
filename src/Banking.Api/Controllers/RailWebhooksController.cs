using System.Text;
using System.Text.Json;
using Banking.Application.Feature2_ExternalTransfers;
using Banking.Infrastructure.Persistence;
using Banking.Infrastructure.Security;
using Microsoft.AspNetCore.Mvc;

namespace Banking.Api.Controllers;

[ApiController]
[Route("api/v1/webhooks/rail")]
public sealed class RailWebhooksController(
    ExternalTransferService externalTransferService,
    IConfiguration configuration) : ControllerBase
{
    public sealed record RailWebhookDto(
        string RailName,
        string ExternalEventId,
        string EndToEndId,
        string EventType, // "ACCEPTED" | "SETTLED" | "REJECTED"
        string? ReasonCode);

    [HttpPost]
    public async Task<IActionResult> HandleRailCallback(CancellationToken ct)
    {
        // The HMAC must be computed over the exact bytes the rail signed,
        // so read the raw body before any model binding/deserialization.
        Request.EnableBuffering();
        using var reader = new StreamReader(
            Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var rawBody = await reader.ReadToEndAsync(ct);
        Request.Body.Position = 0;

        var signature = Request.Headers[RailWebhookSignature.HeaderName].ToString();
        if (!RailWebhookSignature.Verify(rawBody, signature, configuration["RailWebhookSecret"]))
            return Unauthorized(new { errorCode = "INVALID_WEBHOOK_SIGNATURE", message = "Missing or invalid X-Rail-Signature header." });

        RailWebhookDto? webhook;
        try
        {
            webhook = JsonSerializer.Deserialize<RailWebhookDto>(rawBody, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return BadRequest(new { errorCode = "INVALID_WEBHOOK_BODY", message = "Malformed webhook body." });
        }

        if (webhook is null)
            return BadRequest(new { errorCode = "INVALID_WEBHOOK_BODY", message = "Webhook body is required." });

        await externalTransferService.HandleRailWebhookAsync(new RailWebhookPayload(
            webhook.RailName,
            webhook.ExternalEventId,
            webhook.EndToEndId,
            webhook.EventType,
            webhook.ReasonCode), DatabaseSeeder.TransitAccountId, ct);

        return Ok(new { acknowledged = true });
    }
}
