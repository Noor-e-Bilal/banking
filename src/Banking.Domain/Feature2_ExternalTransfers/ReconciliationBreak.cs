using Banking.Domain.Common;

namespace Banking.Domain.Feature2_ExternalTransfers;

public enum BreakCategory
{
    MissingInInternalLedger = 1,
    MissingInRailSettlementFile = 2,
    AmountMismatch = 3
}

public enum BreakStatus
{
    Open = 1,
    Resolved = 2
}

/// <summary>
/// Tracks discrepancies discovered during nightly reconciliation between internal ledger
/// postings and external rail settlement reports while funds sit safely in Suspense.
/// </summary>
public sealed class ReconciliationBreak
{
    public Guid BreakId { get; private set; }
    public DateOnly SettlementDate { get; private set; }
    public string EndToEndId { get; private set; } = string.Empty;
    public BreakCategory Category { get; private set; }
    public long InternalAmountMinorUnits { get; private set; }
    public long RailAmountMinorUnits { get; private set; }
    public string Currency { get; private set; } = string.Empty;
    public BreakStatus Status { get; private set; }
    public string? ResolutionNote { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset? ResolvedAtUtc { get; private set; }

    private ReconciliationBreak() { } // For EF Core

    public ReconciliationBreak(
        DateOnly settlementDate,
        string endToEndId,
        BreakCategory category,
        long internalAmountMinorUnits,
        long railAmountMinorUnits,
        string currency)
    {
        BreakId = Guid.NewGuid();
        SettlementDate = settlementDate;
        EndToEndId = endToEndId;
        Category = category;
        InternalAmountMinorUnits = internalAmountMinorUnits;
        RailAmountMinorUnits = railAmountMinorUnits;
        Currency = currency.Trim().ToUpperInvariant();
        Status = BreakStatus.Open;
        CreatedAtUtc = DateTimeOffset.UtcNow;
    }

    public void Resolve(string resolutionNote)
    {
        if (Status == BreakStatus.Resolved)
            throw new DomainException("ALREADY_RESOLVED", "Reconciliation break is already resolved.");
        if (string.IsNullOrWhiteSpace(resolutionNote))
            throw new DomainException("MISSING_NOTE", "Resolution audit note is required.");

        Status = BreakStatus.Resolved;
        ResolutionNote = resolutionNote.Trim();
        ResolvedAtUtc = DateTimeOffset.UtcNow;
    }
}
