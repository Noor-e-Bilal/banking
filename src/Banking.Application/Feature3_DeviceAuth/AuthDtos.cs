namespace Banking.Application.Feature3_DeviceAuth;

public sealed record RegisterDeviceCommand(
    Guid UserId,
    string DeviceId,
    string PublicKeyPem,
    string Platform);

public sealed record ChallengeResponse(
    string Nonce,
    DateTimeOffset ExpiresAt);

public sealed record DeviceLoginCommand(
    string DeviceId,
    string Nonce,
    string SignatureBase64);

public sealed record AuthTokenPair(
    string AccessToken,
    string RefreshToken,
    int AccessTokenExpiresInSeconds,
    int KeyVersion);

public sealed record RefreshTokenCommand(
    string DeviceId,
    string RefreshToken);

public sealed record RekeyDeviceCommand(
    Guid UserId,
    string DeviceId,
    string NewPublicKeyPem,
    string SecondaryVerificationProof); // Verified KYC liveness / password proof

public sealed record CreateStepUpChallengeCommand(
    Guid UserId,
    string DeviceId,
    string Action,
    string TargetId,
    long AmountMinorUnits,
    string Currency);

public sealed record VerifyStepUpCommand(
    Guid ChallengeId,
    string DeviceId,
    string Action,
    string TargetId,
    long AmountMinorUnits,
    string Currency,
    string SignatureBase64);
