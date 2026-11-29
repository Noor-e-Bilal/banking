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
        string BeneficiaryIban,
        string RailName,
        long AmountMinorUnits,
        long FeeMinorUnits,
        string Currency);

    private const long StepUpThresholdMinorUnits = 2_500_000; // 25,000.00 PKR

    [HttpPost]
    public async Task<IActionResult> InitiateExternalTransfer(
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        [FromHeader(Name = "X-Step-Up-Challenge-Id")] Guid? stepUpChallengeId,
        [FromHeader(Name = "X-Step-Up-Signature")] string? stepUpSignature,
        [FromBody] CreateExternalTransferDto body,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            return BadRequest(new { errorCode = "MISSING_IDEMPOTENCY_KEY", message = "Idempotency-Key header is required." });

        var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub")!);
        var deviceId = Guid.Parse(User.FindFirstValue("device_id")!);

        // Dynamic-linked Step-Up enforcement above threshold
        if (body.AmountMinorUnits >= StepUpThresholdMinorUnits)
        {
            StepUpChallengeIssue? challenge = null;
            if (stepUpChallengeId is null || string.IsNullOrWhiteSpace(stepUpSignature))
            {
                challenge = await deviceAuthService.CreateStepUpChallengeAsync(
                    userId, deviceId.ToString(), "EXTERNAL_TRANSFER", body.BeneficiaryIban, body.AmountMinorUnits, body.Currency, ct);

                throw new StepUpRequiredException(
                    challenge.ChallengeId, challenge.Nonce, challenge.CanonicalPayload, challenge.ExpiresAt);
            }

            await deviceAuthService.VerifyAndConsumeStepUpAsync(
                deviceId.ToString(),
                challenge!.Nonce,
                challenge!.CanonicalPayload,
                stepUpSignature,
                ct);
        }

        var result = await externalTransferService.InitiateAsync(new ExternalTransferRequest(
            idempotencyKey,
            body.SenderAccountId,
            body.TransitAccountId,
            body.SettlementAccountId,
            body.BeneficiaryIban,
            body.RailName,
            body.AmountMinorUnits,
            body.FeeMinorUnits,
            body.Currency), ct);

        return Accepted(result);
    }

    [HttpPost("reconcile")]
    public async Task<IActionResult> RunReconciliation([FromQuery] Guid suspenseAccountId, CancellationToken ct)
    {
        var breaks = await reconciliationService.RunDailyReconciliationAsync(suspenseAccountId, ct);
        return Ok(new { breakCount = breaks.Count, breaks });
    }
}
