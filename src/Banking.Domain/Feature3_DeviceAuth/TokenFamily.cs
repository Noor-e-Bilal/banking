namespace Banking.Domain.Feature3_DeviceAuth;

/// <summary>
/// Tracks a login session lineage for rotating refresh tokens.
/// If an already-used refresh token is replayed outside the parallel grace window,
/// the entire family is revoked immediately.
/// </summary>
public sealed class TokenFamily
{
    public Guid FamilyId { get; private set; }
    public Guid UserId { get; private set; }
    public Guid DeviceId { get; private set; }
    public int BoundKeyVersion { get; private set; }
    public bool IsRevoked { get; private set; }
    public string? RevocationReason { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset? RevokedAtUtc { get; private set; }

    private TokenFamily() { } // For EF Core

    public TokenFamily(Guid userId, Guid deviceId, int boundKeyVersion)
    {
        FamilyId = Guid.NewGuid();
        UserId = userId;
        DeviceId = deviceId;
        BoundKeyVersion = boundKeyVersion;
        IsRevoked = false;
        CreatedAtUtc = DateTimeOffset.UtcNow;
    }

    public void Revoke(string reason)
    {
        if (IsRevoked) return;
        IsRevoked = true;
        RevocationReason = reason;
        RevokedAtUtc = DateTimeOffset.UtcNow;
    }
}
