namespace Banking.Application.Feature1_Ledger;

public sealed record InternalTransferCommand(
    string IdempotencyKey,
    Guid SenderAccountId,
    Guid ReceiverAccountId,
    Guid FeeAccountId,
    long AmountMinorUnits,
    long FeeMinorUnits,
    string Currency,
    string Narrative);

public sealed record InternalTransferResult(
    Guid TransactionId,
    string Status,
    long SenderLedgerBalance,
    long SenderAvailableBalance);

public sealed record ReversalCommand(
    string IdempotencyKey,
    Guid OriginalTransactionId,
    string Reason);

public sealed record LedgerEntryDto(
    Guid EntryId,
    Guid TransactionId,
    Guid AccountId,
    string Direction,
    long AmountMinorUnits,
    string Currency,
    DateTimeOffset CreatedAt);
