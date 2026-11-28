namespace Banking.Application.Feature2_ExternalTransfers;

public sealed record InitiateExternalTransferCommand(
    string IdempotencyKey,
    Guid SenderAccountId,
    Guid TransitAccountId,
    Guid SettlementAssetAccountId,
    string BeneficiaryIban,
    string RailName,
    long AmountMinorUnits,
    string Currency);

public sealed record ExternalTransferDto(
    Guid TransferId,
    string EndToEndId,
    string State,
    long AmountMinorUnits,
    string Currency,
    int InquiryAttempts,
    DateTimeOffset? NextInquiryAt);

public sealed record RailWebhookPayload(
    string RailName,
    string ExternalEventId,
    string EndToEndId,
    string EventType, // "ACCEPTED", "SETTLED", "REJECTED"
    string? FailureReason);

public sealed record RailSettlementLine(
    string EndToEndId,
    long SettledAmountMinorUnits,
    string Currency,
    string RailStatus);

public sealed record ReconciliationSummary(
    int MatchedCount,
    int BreaksCreatedCount);
