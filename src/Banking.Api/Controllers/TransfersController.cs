using Banking.Application.Feature1_Ledger;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Banking.Api.Controllers;

[ApiController]
[Route("api/v1/transfers")]
[Authorize]
public sealed class TransfersController(
    InternalTransferService transferService,
    LedgerQueryService ledgerQueryService) : ControllerBase
{
    public sealed record CreateInternalTransferDto(
        Guid SenderAccountId,
        Guid ReceiverAccountId,
        Guid FeeAccountId,
        long AmountMinorUnits,
        long FeeMinorUnits,
        string Currency,
        string Narrative);

    [HttpPost("internal")]
    public async Task<IActionResult> CreateInternalTransfer(
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        [FromBody] CreateInternalTransferDto body,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            return BadRequest(new { errorCode = "MISSING_IDEMPOTENCY_KEY", message = "Idempotency-Key header is required." });

        var result = await transferService.ExecuteAsync(new InternalTransferRequest(
            idempotencyKey,
            body.SenderAccountId,
            body.ReceiverAccountId,
            body.FeeAccountId,
            body.AmountMinorUnits,
            body.FeeMinorUnits,
            body.Currency,
            body.Narrative), ct);

        return Ok(result);
    }

    [HttpGet("accounts/{accountId:guid}/entries")]
    public async Task<IActionResult> GetLedgerEntries(Guid accountId, [FromQuery] int take = 50, CancellationToken ct = default)
    {
        var entries = await ledgerQueryService.GetAccountStatementAsync(accountId, take, ct);
        return Ok(entries);
    }
}
