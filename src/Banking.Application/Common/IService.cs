namespace Banking.Application.Common;

public interface IService<T> where T : class
{
    Task<T?> GetByIdAsync(Guid id, CancellationToken ct = default);
}
