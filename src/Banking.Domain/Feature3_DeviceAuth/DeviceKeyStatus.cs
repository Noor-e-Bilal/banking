namespace Banking.Domain.Feature3_DeviceAuth;

public enum DeviceKeyStatus
{
    Active = 1,
    KeyInvalidated = 2, // Triggered when OS biometric enrollment changes (KeyPermanentlyInvalidatedException)
    Revoked = 3
}
