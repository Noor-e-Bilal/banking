namespace Banking.Domain.Common.Repositories;

/// <summary>
/// Standard repository contract for mutable domain aggregates (e.g., Account balances, Transfer state).
/// </summary>
public interface IRepository<T> where T : class
{
    Task AddAsync(T entity, CancellationToken ct = default);
    Task<T?> GetByIdAsync(Guid id, CancellationToken ct = default);
    void Update(T entity);
}
