namespace Banking.Domain.Common;

/// <summary>
/// Represents monetary amounts strictly in integer minor units (e.g., paisa, cents)
/// paired with an ISO 4217 currency code to eliminate binary floating-point rounding drift
/// and prevent accidental cross-currency arithmetic.
/// </summary>
public readonly record struct Money
{
    public long MinorUnits { get; }
    public string Currency { get; }

    public Money(long minorUnits, string currency)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3)
            throw new DomainException("INVALID_CURRENCY", "Currency must be a 3-letter ISO code.");

        MinorUnits = minorUnits;
        Currency = currency.Trim().ToUpperInvariant();
    }

    public static Money Zero(string currency) => new(0, currency);

    public Money Add(Money other)
    {
        EnsureSameCurrency(other);
        return new Money(checked(MinorUnits + other.MinorUnits), Currency);
    }

    public Money Subtract(Money other)
    {
        EnsureSameCurrency(other);
        return new Money(checked(MinorUnits - other.MinorUnits), Currency);
    }

    private void EnsureSameCurrency(Money other)
    {
        if (!string.Equals(Currency, other.Currency, StringComparison.Ordinal))
            throw new DomainException("CURRENCY_MISMATCH", $"Cannot combine {Currency} and {other.Currency}.");
    }

    public override string ToString() => $"{MinorUnits} {Currency} (minor)";
}
