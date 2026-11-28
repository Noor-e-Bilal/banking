using Banking.Domain.Common;
using Banking.Domain.Feature2_ExternalTransfers;

namespace Banking.Application.Feature2_ExternalTransfers;

public sealed class ReconciliationService(IUnitOfWork uow)
{
    public async Task<ReconciliationSummary> ReconcileSettlementFileAsync(
        string railName,
        IReadOnlyList<RailSettlementLine> railLines,
        CancellationToken ct = default)
    {
        await uow.BeginTransactionAsync(ct);
        try
        {
            var internalTransfers = await uow.ExternalTransfers.GetByRailForDateAsync(railName, DateOnly.FromDateTime(DateTime.UtcNow), ct);
            var internalByE2E = internalTransfers.ToDictionary(t => t.EndToEndId);
            var railByE2E = railLines.ToDictionary(l => l.EndToEndId);

            int matched = 0;
            int breaks = 0;

            // 1. Check every line reported by the Rail
            foreach (var line in railLines)
            {
                if (!internalByE2E.TryGetValue(line.EndToEndId, out var internalTx))
                {
                    await uow.ReconciliationBreaks.AddAsync(new ReconciliationBreak(
                        Guid.NewGuid(), railName, line.EndToEndId, BreakType.InRailFileOnly,
                        null, line.SettledAmountMinorUnits, line.Currency), ct);
                    breaks++;
                    continue;
                }

                if (internalTx.AmountMinorUnits != line.SettledAmountMinorUnits)
                {
                    await uow.ReconciliationBreaks.AddAsync(new ReconciliationBreak(
                        Guid.NewGuid(), railName, line.EndToEndId, BreakType.AmountMismatch,
                        internalTx.AmountMinorUnits, line.SettledAmountMinorUnits, line.Currency), ct);
                    breaks++;
                    continue;
                }

                if (internalTx.State != ExternalTransferState.Completed)
                {
                    await uow.ReconciliationBreaks.AddAsync(new ReconciliationBreak(
                        Guid.NewGuid(), railName, line.EndToEndId, BreakType.StateMismatch,
                        internalTx.AmountMinorUnits, line.SettledAmountMinorUnits, line.Currency), ct);
                    breaks++;
                    continue;
                }

                matched++;
            }

            // 2. Check for transfers marked COMPLETED internally that are missing from Rail's settlement file
            foreach (var internalTx in internalTransfers.Where(t => t.State == ExternalTransferState.Completed))
            {
                if (!railByE2E.ContainsKey(internalTx.EndToEndId))
                {
                    await uow.ReconciliationBreaks.AddAsync(new ReconciliationBreak(
                        Guid.NewGuid(), railName, internalTx.EndToEndId, BreakType.InInternalBooksOnly,
                        internalTx.AmountMinorUnits, null, internalTx.Currency), ct);
                    breaks++;
                }
            }

            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
            return new ReconciliationSummary(matched, breaks);
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }
}
