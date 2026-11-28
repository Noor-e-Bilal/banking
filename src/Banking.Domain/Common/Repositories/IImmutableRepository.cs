namespace Banking.Domain.Common.Repositories;

/// <summary>
/// Repository contract for append-only banking records.
/// Deliberately omits Update and Delete operations at the type level.
/// </summary>
public interface IImmutableRepository<T> where T : class, IImmutableEntity
{
    Task AddAsync(T entity, CancellationToken ct = default);
    Task AddRangeAsync(IEnumerable<T> entities, CancellationToken ct = default);
    Task<T?> GetByIdAsync(Guid id, CancellationToken ct = default);
}
