using System.Security.Cryptography;
using System.Text;
using Banking.Domain.Common;

namespace Banking.Application.Common;

// Append-only service contract for immutable entities (LedgerEntry, JournalTransaction, OutboxEvent)
public interface IImmutableService<T> where T : class, IImmutableEntity
{
    Task<T?> GetByIdAsync(Guid id, CancellationToken ct = default);
}

// Mutable service contract (does NOT inherit IImmutableService<T> so T does not require IImmutableEntity)
public interface IService<T> where T : class
{
    Task<T?> GetByIdAsync(Guid id, CancellationToken ct = default);
}

public static class HashingHelper
{
    public static string ComputeSha256(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
