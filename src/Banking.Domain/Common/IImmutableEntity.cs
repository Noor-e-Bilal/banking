namespace Banking.Domain.Common;

/// <summary>
/// Compile-time and runtime marker interface for append-only banking records.
/// Entities implementing this interface cannot be updated or deleted via EF Core or repositories.
/// </summary>
public interface IImmutableEntity
{
}
