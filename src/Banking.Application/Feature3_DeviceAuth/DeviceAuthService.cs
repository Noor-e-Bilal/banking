using System.Security.Cryptography;
using Banking.Application.Common;
using Banking.Domain.Common;
using Banking.Domain.Feature3_DeviceAuth;

namespace Banking.Application.Feature3_DeviceAuth;

public interface ICryptoVerifier
{
    bool VerifyEcdsaP256Signature(string publicKeyPem, string message, string signatureBase64);
    string MintAccessToken(Guid userId, string deviceId, Guid familyId, int keyVersion, TimeSpan ttl);
}

public sealed record AuthTokenPair(string AccessToken, string RefreshToken, int ExpiresInSeconds);

public sealed record StepUpChallengeIssue(
    Guid ChallengeId, string Nonce, string CanonicalPayload, DateTimeOffset ExpiresAt);

public sealed class DeviceAuthService(IUnitOfWork uow, ICryptoVerifier crypto)
{
    private static readonly TimeSpan AccessTokenTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RefreshTokenTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan ParallelRefreshGraceWindow = TimeSpan.FromSeconds(10);

    public async Task<string> RegisterDeviceAsync(Guid userId, string deviceId, string publicKeyPem, CancellationToken ct = default)
    {
        await uow.BeginTransactionAsync(ct);
        try
        {
            var existing = await uow.Devices.GetByDeviceIdAsync(deviceId, ct);
            if (existing is not null)
                throw new DomainException("DEVICE_ALREADY_REGISTERED", "Device already registered. Use /devices/rekey for biometric key rotation.");

            var device = new UserDevice(deviceId, userId, publicKeyPem);
            await uow.Devices.AddAsync(device, ct);
            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
            return deviceId;
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<AuthTokenPair> LoginWithDeviceSignatureAsync(
        string deviceId, string challengeNonce, string signatureBase64, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        await uow.BeginTransactionAsync(ct);
        try
        {
            var device = await uow.Devices.GetLockedByDeviceIdAsync(deviceId, ct)
                ?? throw new DomainException("DEVICE_NOT_FOUND", "Unknown device.");

            if (device.KeyStatus != DeviceKeyStatus.ACTIVE)
                throw new DomainException("DEVICE_KEY_INVALIDATED", "Device key invalidated by OS biometric change; rekey required.");

            var payloadToVerify = $"{deviceId}|{challengeNonce}";
            if (!crypto.VerifyEcdsaP256Signature(device.PublicKeyPem, payloadToVerify, signatureBase64))
                throw new DomainException("INVALID_SIGNATURE", "Hardware key signature verification failed.");

            var authChallenge = await uow.AuthChallenges.GetLockedByNonceAsync(challengeNonce, ct)
                ?? throw new DomainException("INVALID_AUTH_CHALLENGE", "Auth challenge not found.");
            if (authChallenge.Consumed || authChallenge.ExpiresAt <= now || authChallenge.DeviceId != deviceId)
                throw new DomainException("INVALID_AUTH_CHALLENGE", "Auth challenge expired, already consumed, or bound to another device.");
            authChallenge.MarkConsumed();
            uow.AuthChallenges.Update(authChallenge);

            var family = new TokenFamily(Guid.NewGuid(), device.UserId, device.DeviceId, device.KeyVersion);
            await uow.TokenFamilies.AddAsync(family, ct);

            var rawRefresh = GenerateOpaqueToken();
            var refreshHash = HashingHelper.ComputeSha256(rawRefresh);
            var refreshEntity = new RefreshToken(refreshHash, family.FamilyId, null, now.Add(RefreshTokenTtl));
            await uow.RefreshTokens.AddAsync(refreshEntity, ct);

            var accessJwt = crypto.MintAccessToken(device.UserId, device.DeviceId, family.FamilyId, device.KeyVersion, AccessTokenTtl);

            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);

            return new AuthTokenPair(accessJwt, rawRefresh, (int)AccessTokenTtl.TotalSeconds);
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<AuthTokenPair> RotateRefreshTokenAsync(string rawRefreshToken, string deviceId, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var incomingHash = HashingHelper.ComputeSha256(rawRefreshToken);

        await uow.BeginTransactionAsync(ct);
        try
        {
            var token = await uow.RefreshTokens.GetLockedByHashAsync(incomingHash, ct)
                ?? throw new DomainException("INVALID_REFRESH_TOKEN", "Refresh token not recognized.");

            var family = await uow.TokenFamilies.LockFamilyAsync(token.FamilyId, ct)
                ?? throw new DomainException("FAMILY_NOT_FOUND", "Token family missing.");

            if (family.IsRevoked)
                throw new DomainException("SESSION_REVOKED", "Token family has been revoked.");

            if (family.DeviceId != deviceId)
            {
                family.Revoke("DEVICE_BINDING_MISMATCH");
                uow.TokenFamilies.Update(family);
                await uow.SaveChangesAsync(ct);
                await uow.CommitAsync(ct);
                throw new DomainException("DEVICE_MISMATCH", "Refresh token presented from unbound device.");
            }

            if (token.IsExpired(now))
                throw new DomainException("REFRESH_EXPIRED", "Refresh token expired.");

            // Reuse detection with 10-second parallel mobile request grace window
            if (token.IsUsed)
            {
                if (token.IsWithinParallelGraceWindow(now, ParallelRefreshGraceWindow))
                {
                    var child = await uow.RefreshTokens.GetChildByParentHashAsync(token.TokenHash, ct);
                    if (child is not null && !child.IsUsed && !string.IsNullOrEmpty(token.ReplacedByRawToken))
                    {
                        var freshJwt = crypto.MintAccessToken(family.UserId, family.DeviceId, family.FamilyId, family.KeyVersion, AccessTokenTtl);
                        await uow.CommitAsync(ct);
                        return new AuthTokenPair(freshJwt, token.ReplacedByRawToken!, (int)AccessTokenTtl.TotalSeconds);
                    }
                }

                // Token replay outside grace window -> compromise detected -> revoke entire family
                family.Revoke("REFRESH_TOKEN_REUSE_DETECTED");
                uow.TokenFamilies.Update(family);
                await uow.SaveChangesAsync(ct);
                await uow.CommitAsync(ct);
                throw new DomainException("TOKEN_REUSE_COMPROMISE", "Refresh token replay detected; entire session family revoked.");
            }

            var nextRawRefresh = GenerateOpaqueToken();
            token.MarkUsed(now, nextRawRefresh);
            uow.RefreshTokens.Update(token);

            var nextHash = HashingHelper.ComputeSha256(nextRawRefresh);
            var nextToken = new RefreshToken(nextHash, family.FamilyId, token.TokenHash, now.Add(RefreshTokenTtl));
            await uow.RefreshTokens.AddAsync(nextToken, ct);

            var accessJwt = crypto.MintAccessToken(family.UserId, family.DeviceId, family.FamilyId, family.KeyVersion, AccessTokenTtl);

            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);

            return new AuthTokenPair(accessJwt, nextRawRefresh, (int)AccessTokenTtl.TotalSeconds);
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    public async Task RekeyDeviceAsync(
        string deviceId, string newPublicKeyPem, bool secondaryFactorVerified, CancellationToken ct = default)
    {
        if (!secondaryFactorVerified)
            throw new DomainException("STEP_UP_REQUIRED", "Secondary KYC/password verification required before rekeying device.");

        await uow.BeginTransactionAsync(ct);
        try
        {
            var device = await uow.Devices.GetLockedByDeviceIdAsync(deviceId, ct)
                ?? throw new DomainException("DEVICE_NOT_FOUND", "Unknown device.");

            device.RotateKey(newPublicKeyPem);
            uow.Devices.Update(device);

            // Revoke all token families bound to the invalidated key version
            await uow.TokenFamilies.RevokeAllForDeviceAsync(deviceId, "BIOMETRIC_KEY_ROTATED", ct);

            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<AuthChallenge> IssueLoginChallengeAsync(string deviceId, CancellationToken ct = default)
    {
        var nonce = GenerateOpaqueToken()[..24];
        var challenge = new AuthChallenge(Guid.NewGuid(), deviceId, nonce, DateTimeOffset.UtcNow.AddMinutes(5));
        await uow.BeginTransactionAsync(ct);
        try
        {
            await uow.AuthChallenges.AddAsync(challenge, ct);
            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
            return challenge;
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<StepUpChallengeIssue> CreateStepUpChallengeAsync(
        Guid userId, string deviceId, string action, string beneficiaryIban, long amountMinorUnits, string currency, CancellationToken ct = default)
    {
        var challenge = StepUpChallenge.Create(
            userId, deviceId, action, beneficiaryIban, amountMinorUnits, currency, TimeSpan.FromMinutes(5));

        await uow.BeginTransactionAsync(ct);
        try
        {
            await uow.StepUpChallenges.AddAsync(challenge, ct);
            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
            return new StepUpChallengeIssue(challenge.ChallengeId, challenge.Nonce, challenge.CanonicalPayload(), challenge.ExpiresAt);
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    public async Task VerifyAndConsumeStepUpAsync(
        string deviceId, string nonce, string canonicalPayload, string signatureBase64, CancellationToken ct = default)
    {
        var device = await uow.Devices.GetByDeviceIdAsync(deviceId, ct)
            ?? throw new DomainException("DEVICE_NOT_FOUND", "Unknown device.");

        var challenge = await uow.StepUpChallenges.GetLockedByNonceAsync(nonce, ct)
            ?? throw new DomainException("INVALID_STEP_UP_NONCE", "Step-up challenge not found.");

        var recomputedHash = HashingHelper.ComputeSha256(canonicalPayload);
        if (!string.Equals(challenge.ExpectedPayloadHash, recomputedHash, StringComparison.Ordinal))
            throw new DomainException("STEP_UP_PAYLOAD_TAMPERED", "Step-up signature does not match transaction parameters.");

        if (!crypto.VerifyEcdsaP256Signature(device.PublicKeyPem, canonicalPayload, signatureBase64))
            throw new DomainException("INVALID_STEP_UP_SIGNATURE", "Hardware signature verification failed.");

        challenge.Consume(DateTimeOffset.UtcNow);
        uow.StepUpChallenges.Update(challenge);
    }

    private static string GenerateOpaqueToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
}
