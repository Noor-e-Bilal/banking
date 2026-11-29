using Banking.Domain.Common;

namespace Banking.Domain.Feature3_DeviceAuth;

public enum DeviceKeyStatus { ACTIVE, KEY_INVALIDATED, REVOKED }

public sealed class UserDevice
{
    public string DeviceId { get; set; } = string.Empty;
    public Guid UserId { get; set; }
    public string PublicKeyPem { get; set; } = string.Empty;
    public int KeyVersion { get; set; }
    public DeviceKeyStatus KeyStatus { get; set; }
    public DateTimeOffset RegisteredAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public UserDevice() { }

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
    public Guid FamilyId { get; set; }
    public Guid UserId { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public int KeyVersion { get; set; }
    public bool IsRevoked { get; set; }
    public string? RevocationReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public TokenFamily() { }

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
    public Guid TokenId { get; set; } = Guid.NewGuid();
    public string TokenHash { get; set; } = string.Empty;
    public Guid FamilyId { get; set; }
    public Guid? ParentTokenId { get; set; }
    public string? ParentTokenHash { get; set; }
    public string? ReplacedByRawToken { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public RefreshToken() { }

    public RefreshToken(string tokenHash, Guid familyId, string? parentTokenHash, DateTimeOffset expiresAt)
    {
        TokenId = Guid.NewGuid();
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

    public void MarkUsed(DateTimeOffset now, string replacedByRawToken)
    {
        UsedAt = now;
        ReplacedByRawToken = replacedByRawToken;
    }
}

public sealed class StepUpChallenge
{
    public Guid ChallengeId { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public string Nonce { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string BeneficiaryIban { get; set; } = string.Empty;
    public long AmountMinorUnits { get; set; }
    public string Currency { get; set; } = "USD";
    public string ExpectedPayloadHash { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public bool IsConsumed { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public StepUpChallenge() { }

    public StepUpChallenge(string nonce, Guid userId, string deviceId, string action, string expectedPayloadHash, DateTimeOffset expiresAt)
    {
        ChallengeId = Guid.NewGuid();
        Nonce = nonce;
        UserId = userId;
        DeviceId = deviceId;
        Action = action;
        ExpectedPayloadHash = expectedPayloadHash;
        ExpiresAt = expiresAt;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public static StepUpChallenge Create(Guid userId, string deviceId, string action, string beneficiaryIban, long amountMinorUnits, string currency, TimeSpan ttl)
    {
        var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var challenge = new StepUpChallenge
        {
            ChallengeId = Guid.NewGuid(),
            UserId = userId,
            DeviceId = deviceId,
            Nonce = nonce,
            Action = action,
            BeneficiaryIban = beneficiaryIban,
            AmountMinorUnits = amountMinorUnits,
            Currency = currency.ToUpperInvariant(),
            ExpiresAt = DateTimeOffset.UtcNow.Add(ttl),
            CreatedAt = DateTimeOffset.UtcNow
        };
        challenge.ExpectedPayloadHash = Hashing(challenge.CanonicalPayload());
        return challenge;
    }

    public string CanonicalPayload() =>
        $"action={Action};beneficiary={BeneficiaryIban};amount={AmountMinorUnits};currency={Currency};nonce={Nonce}";

    private static string Hashing(string input)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public void Consume(DateTimeOffset now)
    {
        if (IsConsumed || ConsumedAt.HasValue)
            throw new DomainException("CHALLENGE_CONSUMED", "Step-up challenge already used.");
        if (now > ExpiresAt)
            throw new DomainException("CHALLENGE_EXPIRED", "Step-up challenge expired.");
        IsConsumed = true;
        ConsumedAt = now;
    }
}

public sealed class AuthChallenge
{
    public Guid ChallengeId { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public string Nonce { get; set; } = string.Empty;
    public bool Consumed { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public AuthChallenge() { }

    public AuthChallenge(Guid challengeId, string deviceId, string nonce, DateTimeOffset expiresAt)
    {
        ChallengeId = challengeId;
        DeviceId = deviceId;
        Nonce = nonce;
        ExpiresAt = expiresAt;
        CreatedAt = DateTimeOffset.UtcNow;
        Consumed = false;
    }

    public void MarkConsumed()
    {
        if (Consumed || ExpiresAt <= DateTimeOffset.UtcNow)
            throw new DomainException("CHALLENGE_EXPIRED", "Auth challenge expired or already consumed.");
        Consumed = true;
    }
}
