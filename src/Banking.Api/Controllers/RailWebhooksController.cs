using Banking.Application.Feature2_ExternalTransfers;
using Banking.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Banking.Api.Controllers;

[ApiController]
[Route("api/v1/webhooks/rail")]
[AllowAnonymous] // In production, secured via mTLS / HMAC webhook signature
public sealed class RailWebhooksController(ExternalTransferService externalTransferService) : ControllerBase
{
    public sealed record RailWebhookDto(
        string RailName,
        string ExternalEventId,
        string EndToEndId,
        string EventType, // "ACCEPTED" | "SETTLED" | "REJECTED"
        string? ReasonCode);

    [HttpPost]
    public async Task<IActionResult> HandleRailCallback([FromBody] RailWebhookDto webhook, CancellationToken ct)
    {
        await externalTransferService.HandleRailWebhookAsync(new RailWebhookPayload(
            webhook.RailName,
            webhook.ExternalEventId,
            webhook.EndToEndId,
            webhook.EventType,
            webhook.ReasonCode), DatabaseSeeder.TransitAccountId, ct);

        return Ok(new { acknowledged = true });
    }
}
