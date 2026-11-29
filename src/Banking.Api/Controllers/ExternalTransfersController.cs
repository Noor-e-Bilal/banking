using System.Security.Claims;
using Banking.Application.Feature2_ExternalTransfers;
using Banking.Application.Feature3_DeviceAuth;
using Banking.Domain.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Banking.Api.Controllers;

[ApiController]
[Route("api/v1/transfers/external")]
[Authorize]
public sealed class ExternalTransfersController(
    ExternalTransferService externalTransferService,
    DeviceAuthService deviceAuthService,
    ReconciliationService reconciliationService) : ControllerBase
{
    public sealed record CreateExternalTransferDto(
        Guid SenderAccountId,
        Guid TransitAccountId,
        Guid SettlementAccountId,
        Guid FeeAccountId,
        string BeneficiaryIban,
        string RailName,
        long AmountMinorUnits,
        long FeeMinorUnits,
        string Currency);

    private const long StepUpThresholdMinorUnits = 2_500_000; // 25,000.00 PKR

    [HttpPost]
    public async Task<IActionResult> InitiateExternalTransfer(
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        [FromHeader(Name = "X-Step-Up-Nonce")] string? stepUpNonce,
        [FromHeader(Name = "X-Step-Up-Signature")] string? stepUpSignature,
        [FromBody] CreateExternalTransferDto body,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            return BadRequest(new { errorCode = "MISSING_IDEMPOTENCY_KEY", message = "Idempotency-Key header is required." });

        var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub")!);
        var deviceId = User.FindFirstValue("device_id")
            ?? throw new DomainException("INVALID_TOKEN", "device_id claim is missing.");

        // Dynamic-linked Step-Up enforcement above threshold
        if (body.AmountMinorUnits >= StepUpThresholdMinorUnits
            && (string.IsNullOrWhiteSpace(stepUpNonce) || string.IsNullOrWhiteSpace(stepUpSignature)))
        {
            var challenge = await deviceAuthService.CreateStepUpChallengeAsync(
                userId, deviceId.ToString(), "EXTERNAL_TRANSFER", body.BeneficiaryIban, body.AmountMinorUnits, body.Currency, ct);

            throw new StepUpRequiredException(
                challenge.ChallengeId, challenge.Nonce, challenge.CanonicalPayload, challenge.ExpiresAt);
        }

        var result = await externalTransferService.InitiateAsync(
            new ExternalTransferRequest(
                idempotencyKey,
                body.SenderAccountId,
                body.TransitAccountId,
                body.SettlementAccountId,
                body.FeeAccountId,
                body.BeneficiaryIban,
                body.RailName,
                body.AmountMinorUnits,
                body.FeeMinorUnits,
                body.Currency),
            deviceId.ToString(),
            stepUpNonce,
            stepUpSignature,
            ct);

        return Accepted(result);
    }

    [HttpPost("reconcile")]
    public async Task<IActionResult> RunReconciliation([FromQuery] Guid suspenseAccountId, CancellationToken ct)
    {
        var breaks = await reconciliationService.RunDailyReconciliationAsync(suspenseAccountId, ct);
        return Ok(new { breaks.Count, items = breaks.ToList() });
    }
}
