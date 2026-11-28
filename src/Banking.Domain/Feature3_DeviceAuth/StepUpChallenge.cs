using System.Security.Cryptography;
using System.Text;
using Banking.Domain.Common;

namespace Banking.Domain.Feature3_DeviceAuth;

/// <summary>
/// Dynamically linked SCA challenge binding the hardware signature to the exact
/// user, action, target beneficiary, amount, currency, and single-use nonce.
/// </summary>
public sealed class StepUpChallenge
{
    public Guid ChallengeId { get; private set; }
    public Guid UserId { get; private set; }
    public Guid DeviceId { get; private set; }
    public string Action { get; private set; } = string.Empty;
    public string CanonicalPayloadHash { get; private set; } = string.Empty;
    public string Nonce { get; private set; } = string.Empty;
    public DateTimeOffset ExpiresAtUtc { get; private set; }
    public DateTimeOffset? ConsumedAtUtc { get; private set; }

    private StepUpChallenge() { } // For EF Core

    public StepUpChallenge(
        Guid userId,
        Guid deviceId,
        string action,
        string targetId,
        long amountMinorUnits,
        string currency,
        string nonce,
        TimeSpan ttl)
    {
        ChallengeId = Guid.NewGuid();
        UserId = userId;
        DeviceId = deviceId;
        Action = action.Trim().ToUpperInvariant();
        Nonce = nonce;
        CanonicalPayloadHash = ComputeCanonicalHash(userId, Action, targetId, amountMinorUnits, currency, nonce);
        ExpiresAtUtc = DateTimeOffset.UtcNow.Add(ttl);
    }

    public static string ComputeCanonicalHash(
        Guid userId,
        string action,
        string targetId,
        long amountMinorUnits,
        string currency,
        string nonce)
    {
        var canonical = $"v1|{userId:D}|{action.Trim().ToUpperInvariant()}|{targetId.Trim()}|{amountMinorUnits}|{currency.Trim().ToUpperInvariant()}|{nonce}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public void ValidateAndConsume(string expectedPayloadHash, DateTimeOffset nowUtc)
    {
        if (ConsumedAtUtc.HasValue)
            throw new DomainException("STEP_UP_REPLAYED", "Step-up challenge has already been consumed.");
        if (nowUtc >= ExpiresAtUtc)
            throw new DomainException("STEP_UP_EXPIRED", "Step-up challenge has expired.");
        if (!string.Equals(CanonicalPayloadHash, expectedPayloadHash, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("STEP_UP_BINDING_MISMATCH", "Step-up signature does not match the requested transaction payload.");

        ConsumedAtUtc = nowUtc;
    }
}
