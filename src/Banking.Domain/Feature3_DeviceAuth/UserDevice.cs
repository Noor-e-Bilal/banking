using Banking.Domain.Common;

namespace Banking.Domain.Feature3_DeviceAuth;

/// <summary>
/// Represents a mobile device bound via a hardware-backed asymmetric key pair (Secure Enclave / Android Keystore).
/// Supports explicit KeyVersion rotation when OS biometric changes invalidate the enclave key.
/// </summary>
public sealed class UserDevice
{
    public Guid DeviceId { get; private set; }
    public Guid UserId { get; private set; }
    public string DeviceFingerprint { get; private set; } = string.Empty;
    public string PublicKeyPem { get; private set; } = string.Empty;
    public int KeyVersion { get; private set; }
    public DeviceKeyStatus KeyStatus { get; private set; }
    public DateTimeOffset RegisteredAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    private UserDevice() { } // For EF Core

    public UserDevice(Guid deviceId, Guid userId, string deviceFingerprint, string publicKeyPem)
    {
        if (string.IsNullOrWhiteSpace(publicKeyPem))
            throw new DomainException("INVALID_PUBLIC_KEY", "Hardware public key PEM is required.");

        DeviceId = deviceId;
        UserId = userId;
        DeviceFingerprint = deviceFingerprint;
        PublicKeyPem = publicKeyPem.Trim();
        KeyVersion = 1;
        KeyStatus = DeviceKeyStatus.Active;
        RegisteredAtUtc = DateTimeOffset.UtcNow;
        UpdatedAtUtc = RegisteredAtUtc;
    }

    public void EnsureActive()
    {
        if (KeyStatus != DeviceKeyStatus.Active)
            throw new DomainException("DEVICE_KEY_NOT_ACTIVE",
                $"Device {DeviceId} key status is {KeyStatus}; re-enrollment required.");
    }

    public void MarkKeyInvalidated()
    {
        if (KeyStatus == DeviceKeyStatus.Revoked)
            throw new DomainException("DEVICE_REVOKED", "Revoked device cannot be re-keyed.");

        KeyStatus = DeviceKeyStatus.KeyInvalidated;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Atomically replaces the invalidated hardware public key after secondary/KYC step-up verification
    /// and bumps KeyVersion so all older token families can be revoked.
    /// </summary>
    public void RotateKey(string newPublicKeyPem)
    {
        if (KeyStatus == DeviceKeyStatus.Revoked)
            throw new DomainException("DEVICE_REVOKED", "Revoked device cannot rotate keys.");
        if (string.IsNullOrWhiteSpace(newPublicKeyPem))
            throw new DomainException("INVALID_PUBLIC_KEY", "New hardware public key PEM is required.");

        PublicKeyPem = newPublicKeyPem.Trim();
        KeyVersion++;
        KeyStatus = DeviceKeyStatus.Active;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    public void Revoke()
    {
        KeyStatus = DeviceKeyStatus.Revoked;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }
}
