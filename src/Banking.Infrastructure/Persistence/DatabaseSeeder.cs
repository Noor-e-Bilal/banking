using Banking.Domain.Common;
using Banking.Domain.Feature1_Ledger;
using Microsoft.EntityFrameworkCore;
using Banking.Domain.Feature2_ExternalTransfers;
using Banking.Infrastructure.Persistence;

namespace Banking.Infrastructure.Persistence;

public sealed class DatabaseSeeder
{
    public static readonly Guid FeeIncomeAccountId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid TransitAccountId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    public static readonly Guid SettlementAccountId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    public static readonly Guid SuspenseAccountId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    public static readonly Guid AliceCustomerId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    public static readonly Guid BobCustomerId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    public static readonly Guid BankOwnerId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private const string LedgerMutationGuardTriggerDdl = """
CREATE OR REPLACE FUNCTION prevent_ledger_mutation() RETURNS TRIGGER AS $$
BEGIN
    RAISE EXCEPTION 'ledger_entries is append-only; UPDATE and DELETE are forbidden';
END;
$$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS trg_immutable_ledger_entries ON ledger_entries;
CREATE TRIGGER trg_immutable_ledger_entries
BEFORE UPDATE OR DELETE ON ledger_entries
FOR EACH ROW EXECUTE FUNCTION prevent_ledger_mutation();
""";

    public static async Task InitializeAndSeedAsync(BankDbContext db, CancellationToken ct = default)
    {
        var createdNow = await db.Database.EnsureCreatedAsync(ct);
        await db.Database.ExecuteSqlRawAsync(LedgerMutationGuardTriggerDdl, ct);

        if (!createdNow && await db.Accounts.AnyAsync(ct))
        {
            return;
        }

        var accounts = new List<Account>
        {
            new(FeeIncomeAccountId, BankOwnerId, AccountType.FEE_INCOME, "PKR"),
            new(TransitAccountId, BankOwnerId, AccountType.TRANSIT, "PKR"),
            new(SettlementAccountId, BankOwnerId, AccountType.SETTLEMENT, "PKR"),
            new(SuspenseAccountId, BankOwnerId, AccountType.SUSPENSE, "PKR"),
            new(AliceCustomerId, Guid.Parse("00000000-0000-0000-0000-000000000002"), AccountType.CUSTOMER_DEPOSIT, "PKR", 10_000_000, 500_000),
            new(BobCustomerId, Guid.Parse("00000000-0000-0000-0000-000000000003"), AccountType.CUSTOMER_DEPOSIT, "PKR", 5_000_000, 0),
        };

        await db.Database.ExecuteSqlRawAsync("DELETE FROM accounts", ct);
        await db.Accounts.AddRangeAsync(accounts);
        await db.SaveChangesAsync(ct);
    }
}
