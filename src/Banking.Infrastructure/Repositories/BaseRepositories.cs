using Banking.Domain.Common;
using Banking.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Banking.Infrastructure.Repositories;

public class ImmutableRepository<T>(BankDbContext db) : IImmutableRepository<T>
    where T : class, IImmutableEntity
{
    protected readonly BankDbContext Db = db;

    public async Task AddAsync(T entity, CancellationToken ct = default) =>
        await Db.Set<T>().AddAsync(entity, ct);

    public async Task AddRangeAsync(IEnumerable<T> entities, CancellationToken ct = default) =>
        await Db.Set<T>().AddRangeAsync(entities, ct);

    public async Task<T?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
        await Db.Set<T>().FindAsync([id], ct);

    public async Task<IReadOnlyList<T>> ListAsync(CancellationToken ct = default) =>
        await Db.Set<T>().AsNoTracking().ToListAsync(ct);
}

public class Repository<T>(BankDbContext db) : IRepository<T>
    where T : class
{
    protected readonly BankDbContext Db = db;

    public async Task AddAsync(T entity, CancellationToken ct = default) =>
        await Db.Set<T>().AddAsync(entity, ct);

    public async Task AddRangeAsync(IEnumerable<T> entities, CancellationToken ct = default) =>
        await Db.Set<T>().AddRangeAsync(entities, ct);

    public async Task<T?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
        await Db.Set<T>().FindAsync([id], ct);

    public async Task<IReadOnlyList<T>> ListAsync(CancellationToken ct = default) =>
        await Db.Set<T>().AsNoTracking().ToListAsync(ct);

    public void Update(T entity) => Db.Set<T>().Update(entity);
}
