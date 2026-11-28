using Banking.Application.Common;
using Banking.Domain.Common;
using Banking.Domain.Feature1_Ledger;

namespace Banking.Application.Feature1_Ledger;

public sealed class LedgerQueryService(IUnitOfWork uow) : IImmutableService<LedgerEntry>
{
    public Task<LedgerEntry?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => uow.LedgerEntries.GetByIdAsync(id, ct);
}
