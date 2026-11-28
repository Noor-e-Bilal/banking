using Banking.Domain.Common;

namespace Banking.Domain.Feature3_DeviceAuth;

public enum RefreshRotationDecision
{
    RotateNewToken = 1,
    ReturnGraceChild = 2,
    RevokeFamilyTheftDetected = 3
}

/// <summary>
/// Single-use opaque refresh token stored as a SHA-256 hash.
/// Implements a 10-second grace window for parallel mobile wake-up requests
/// while triggering full family revocation on delayed token replay.
/// </summary>
public sealed class RefreshToken
{
    public static readonly TimeSpan ParallelGraceWindow = TimeSpan.FromSeconds(10);

    public Guid TokenId { get; private set; }
    public Guid FamilyId { get; private set; }
    public string TokenHash { get; private set; } = string.Empty;
    public Guid? ChildTokenId { get; private set; }
    public DateTimeOffset ExpiresAtUtc { get; private set; }
    public DateTimeOffset? UsedAtUtc { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }

    private RefreshToken() { } // For EF Core

    public RefreshToken(Guid familyId, string tokenHash, TimeSpan lifetime)
    {
        TokenId = Guid.NewGuid();
        FamilyId = familyId;
        TokenHash = tokenHash;
        CreatedAtUtc = DateTimeOffset.UtcNow;
        ExpiresAtUtc = CreatedAtUtc.Add(lifetime);
    }

    public RefreshRotationDecision EvaluateUsage(DateTimeOffset nowUtc)
    {
        if (nowUtc >= ExpiresAtUtc)
            throw new DomainException("REFRESH_TOKEN_EXPIRED", "Refresh token has expired.");

        if (UsedAtUtc is null)
            return RefreshRotationDecision.RotateNewToken;

        // If rotated less than 10 seconds ago, treat as a legitimate parallel mobile request
        if (ChildTokenId.HasValue && (nowUtc - UsedAtUtc.Value) <= ParallelGraceWindow)
            return RefreshRotationDecision.ReturnGraceChild;

        // Replay outside the 10s grace window => compromised token
        return RefreshRotationDecision.RevokeFamilyTheftDetected;
    }

    public void MarkRotated(Guid childTokenId, DateTimeOffset nowUtc)
    {
        UsedAtUtc = nowUtc;
        ChildTokenId = childTokenId;
    }
}
