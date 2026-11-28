namespace Banking.Domain.Entities;

public class UserDevice
{
    public Guid DeviceId { get; set; }
    public Guid UserId { get; set; }
    public string PublicKeyPem { get; set; } = string.Empty;
    public int KeyVersion { get; set; } = 1;
    public string KeyStatus { get; set; } = "ACTIVE"; // ACTIVE, KEY_INVALIDATED, REVOKED
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class RefreshTokenFamily
{
    public Guid FamilyId { get; set; }
    public Guid UserId { get; set; }
    public Guid DeviceId { get; set; }
    public int KeyVersion { get; set; }
    public bool IsRevoked { get; set; }
    public string? RevocationReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class RefreshTokenRecord
{
    public string TokenHash { get; set; } = string.Empty;
    public Guid FamilyId { get; set; }
    public string? ParentTokenHash { get; set; }
    public string? ReplacedByTokenHash { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

public class StepUpChallenge
{
    public Guid ChallengeId { get; set; }
    public Guid UserId { get; set; }
    public Guid DeviceId { get; set; }
    public string BoundPayloadHash { get; set; } = string.Empty; // SHA256(userId|action|target|amount|nonce)
    public string Nonce { get; set; } = string.Empty;
    public bool IsConsumed { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}
