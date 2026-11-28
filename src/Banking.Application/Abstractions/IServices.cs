using Banking.Domain.Common;

namespace Banking.Application.Abstractions;

public interface IImmutableService<T> where T : class, IImmutableEntity
{
    Task<T?> GetAsync(Guid id, CancellationToken ct = default);
}

public interface IService<T> where T : class
{
    Task CreateAsync(T entity, CancellationToken ct = default);
    Task UpdateAsync(T entity, CancellationToken ct = default);
}
