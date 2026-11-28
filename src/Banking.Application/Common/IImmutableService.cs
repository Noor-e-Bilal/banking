using Banking.Domain.Common;

namespace Banking.Application.Common;

public interface IImmutableService<T> where T : class, IImmutableEntity
{
    Task<T?> GetByIdAsync(Guid id, CancellationToken ct = default);
}
