using Banking.Domain.Common;

namespace Banking.Domain.Feature3_DeviceAuth;

public enum DeviceKeyStatus { ACTIVE, KEY_INVALIDATED, REVOKED }

public sealed class UserDevice
{
    public string DeviceId { get; private set; } = string.Empty;
    public Guid UserId { get; private set; }
    public string PublicKeyPem { get; private set; } = string.Empty;
    public int KeyVersion { get; private set; }
    public DeviceKeyStatus KeyStatus { get; private set; }
    public DateTimeOffset RegisteredAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private UserDevice() { }

    public UserDevice(string deviceId, Guid userId, string publicKeyPem)
    {
        DeviceId = deviceId;
        UserId = userId;
        PublicKeyPem = publicKeyPem;
        KeyVersion = 1;
        KeyStatus = DeviceKeyStatus.ACTIVE;
        RegisteredAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RotateKey(string newPublicKeyPem)
    {
        if (KeyStatus == DeviceKeyStatus.REVOKED)
            throw new DomainException("DEVICE_REVOKED", "Revoked device cannot be re-keyed.");

        PublicKeyPem = newPublicKeyPem;
        KeyVersion++;
        KeyStatus = DeviceKeyStatus.ACTIVE;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}

public sealed class TokenFamily
{
    public Guid FamilyId { get; private set; }
    public Guid UserId { get; private set; }
    public string DeviceId { get; private set; } = string.Empty;
    public int KeyVersion { get; private set; }
    public bool IsRevoked { get; private set; }
    public string? RevocationReason { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    private TokenFamily() { }

    public TokenFamily(Guid familyId, Guid userId, string deviceId, int keyVersion)
    {
        FamilyId = familyId;
        UserId = userId;
        DeviceId = deviceId;
        KeyVersion = keyVersion;
        IsRevoked = false;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public void Revoke(string reason)
    {
        IsRevoked = true;
        RevocationReason = reason;
    }
}

public sealed class RefreshToken
{
    public string TokenHash { get; private set; } = string.Empty;
    public Guid FamilyId { get; private set; }
    public string? ParentTokenHash { get; private set; }
    public DateTimeOffset? UsedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    private RefreshToken() { }

    public RefreshToken(string tokenHash, Guid familyId, string? parentTokenHash, DateTimeOffset expiresAt)
    {
        TokenHash = tokenHash;
        FamilyId = familyId;
        ParentTokenHash = parentTokenHash;
        ExpiresAt = expiresAt;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt;
    public bool IsUsed => UsedAt.HasValue;
    public bool IsWithinParallelGraceWindow(DateTimeOffset now, TimeSpan graceWindow) =>
        UsedAt.HasValue && (now - UsedAt.Value) <= graceWindow;

    public void MarkUsed(DateTimeOffset now) => UsedAt = now;
}

public sealed class StepUpChallenge
{
    public string Nonce { get; private set; } = string.Empty;
    public Guid UserId { get; private set; }
    public string DeviceId { get; private set; } = string.Empty;
    public string Action { get; private set; } = string.Empty;
    public string ExpectedPayloadHash { get; private set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset? ConsumedAt { get; private set; }

    private StepUpChallenge() { }

    public StepUpChallenge(string nonce, Guid userId, string deviceId, string action, string expectedPayloadHash, DateTimeOffset expiresAt)
    {
        Nonce = nonce;
        UserId = userId;
        DeviceId = deviceId;
        Action = action;
        ExpectedPayloadHash = expectedPayloadHash;
        ExpiresAt = expiresAt;
    }

    public void Consume(DateTimeOffset now)
    {
        if (ConsumedAt.HasValue)
            throw new DomainException("STEP_UP_NONCE_REPLAYED", "Step-up challenge has already been consumed.");
        if (now >= ExpiresAt)
            throw new DomainException("STEP_UP_EXPIRED", "Step-up challenge expired.");

        ConsumedAt = now;
    }
}
