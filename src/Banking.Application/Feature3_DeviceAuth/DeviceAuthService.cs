using Banking.Application.Common;
using Banking.Domain.Common;
using Banking.Domain.Feature3_DeviceAuth;

namespace Banking.Application.Feature3_DeviceAuth;

public sealed class DeviceAuthService(IUnitOfWork uow, ICryptoVerifier crypto)
{
    public async Task<UserDevice> RegisterDeviceAsync(RegisterDeviceCommand cmd, CancellationToken ct = default)
    {
        await uow.BeginTransactionAsync(ct);
        try
        {
            var existing = await uow.Devices.GetLockedByDeviceIdAsync(cmd.DeviceId, ct);
            if (existing is not null)
                throw new DomainException("Device is already registered. Use /devices/rekey for biometric key rotation.");

            var device = new UserDevice(cmd.DeviceId, cmd.UserId, cmd.PublicKeyPem, cmd.Platform);
            await uow.Devices.AddAsync(device, ct);
            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
            return device;
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<AuthTokenPair> LoginWithDeviceAsync(DeviceLoginCommand cmd, CancellationToken ct = default)
    {
        await uow.BeginTransactionAsync(ct);
        try
        {
            var device = await uow.Devices.GetLockedByDeviceIdAsync(cmd.DeviceId, ct)
                ?? throw new DomainException("Device not registered.");

            if (device.Status != DeviceKeyStatus.Active)
                throw new DomainException($"Device key is {device.Status}; re-enrollment required.");

            var signedPayload = $"{cmd.DeviceId}|{cmd.Nonce}|{device.KeyVersion}";
            if (!crypto.VerifyEcdsaP256Signature(device.PublicKeyPem, signedPayload, cmd.SignatureBase64))
                throw new DomainException("Invalid device hardware signature.");

            var family = new TokenFamily(Guid.NewGuid(), device.UserId, device.DeviceId, device.KeyVersion);
            var rawRefresh = crypto.GenerateOpaqueRefreshToken();
            var refreshHash = HashingHelper.Sha256Hex(rawRefresh);

            var refreshEntity = new RefreshToken(
                Guid.NewGuid(), family.FamilyId, refreshHash, null, DateTimeOffset.UtcNow.AddDays(14));

            await uow.TokenFamilies.AddAsync(family, ct);
            await uow.RefreshTokens.AddAsync(refreshEntity, ct);

            var accessToken = crypto.MintJwtAccessToken(
                device.UserId, device.DeviceId, family.FamilyId, device.KeyVersion, new[] { "hwk", "bio" });

            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
            return new AuthTokenPair(accessToken, rawRefresh, 300, device.KeyVersion);
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// Single-use refresh rotation with 10-second parallel grace window (Bug 1 Fix)
    /// and immediate family revocation on stale replay.
    /// </summary>
    public async Task<AuthTokenPair> RotateRefreshTokenAsync(RefreshTokenCommand cmd, CancellationToken ct = default)
    {
        var presentedHash = HashingHelper.Sha256Hex(cmd.RefreshToken);

        await uow.BeginTransactionAsync(ct);
        try
        {
            var token = await uow.RefreshTokens.GetLockedByHashAsync(presentedHash, ct)
                ?? throw new DomainException("Invalid refresh token.");

            var family = await uow.TokenFamilies.GetLockedByIdAsync(token.FamilyId, ct)
                ?? throw new DomainException("Token family not found.");

            if (family.IsRevoked)
                throw new DomainException("Session family has been revoked. Re-authenticate.");

            if (family.DeviceId != cmd.DeviceId)
            {
                family.Revoke("Device ID mismatch on refresh.");
                uow.TokenFamilies.Update(family);
                await uow.SaveChangesAsync(ct);
                await uow.CommitAsync(ct);
                throw new DomainException("Security alert: refresh token presented from wrong device.");
            }

            if (token.IsExpired(DateTimeOffset.UtcNow))
                throw new DomainException("Refresh token expired.");

            // Check if token was already used: either within 10s parallel grace window OR theft replay!
            if (token.IsAlreadyUsed)
            {
                if (token.IsWithinParallelGraceWindow(DateTimeOffset.UtcNow) && token.ReplacedByRawTokenCache is not null)
                {
                    var graceAccess = crypto.MintJwtAccessToken(
                        family.UserId, family.DeviceId, family.FamilyId, family.BoundKeyVersion, new[] { "hwk" });
                    await uow.CommitAsync(ct);
                    return new AuthTokenPair(graceAccess, token.ReplacedByRawTokenCache, 300, family.BoundKeyVersion);
                }

                // Theft detected! Revoke entire family immediately.
                family.Revoke("Refresh token replay detected outside grace window.");
                uow.TokenFamilies.Update(family);
                await uow.SaveChangesAsync(ct);
                await uow.CommitAsync(ct);
                throw new DomainException("Security alert: refresh token reuse detected; session revoked.");
            }

            var newRawRefresh = crypto.GenerateOpaqueRefreshToken();
            var newHash = HashingHelper.Sha256Hex(newRawRefresh);

            token.MarkRotated(newHash, newRawRefresh);
            var childToken = new RefreshToken(
                Guid.NewGuid(), family.FamilyId, newHash, token.TokenHash, DateTimeOffset.UtcNow.AddDays(14));

            uow.RefreshTokens.Update(token);
            await uow.RefreshTokens.AddAsync(childToken, ct);

            var accessToken = crypto.MintJwtAccessToken(
                family.UserId, family.DeviceId, family.FamilyId, family.BoundKeyVersion, new[] { "hwk" });

            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
            return new AuthTokenPair(accessToken, newRawRefresh, 300, family.BoundKeyVersion);
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// Bug 2 Fix: Graceful biometric key re-enrollment when OS invalidates hardware key on fingerprint change.
    /// Atomically increments KeyVersion and revokes all token families bound to old KeyVersion.
    /// </summary>
    public async Task<UserDevice> RekeyDeviceAsync(RekeyDeviceCommand cmd, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cmd.SecondaryVerificationProof))
            throw new DomainException("STEP_UP_REQUIRED: Password + KYC liveness verification required to rekey device.");

        await uow.BeginTransactionAsync(ct);
        try
        {
            var device = await uow.Devices.GetLockedByDeviceIdAsync(cmd.DeviceId, ct)
                ?? throw new DomainException("Device not found.");

            if (device.UserId != cmd.UserId)
                throw new DomainException("Device does not belong to user.");

            device.RotateKey(cmd.NewPublicKeyPem);
            uow.Devices.Update(device);

            // Revoke all active token families tied to previous key versions
            var activeFamilies = await uow.TokenFamilies.GetActiveByDeviceAsync(cmd.DeviceId, ct);
            foreach (var fam in activeFamilies)
            {
                fam.Revoke($"Device rekeyed to version {device.KeyVersion}");
                uow.TokenFamilies.Update(fam);
            }

            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
            return device;
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// Creates a dynamic-linked Step-Up challenge bound to exact action, target, amount, and nonce.
    /// </summary>
    public async Task<StepUpChallenge> CreateStepUpChallengeAsync(CreateStepUpChallengeCommand cmd, CancellationToken ct = default)
    {
        var nonce = Guid.NewGuid().ToString("N");
        var boundHash = ComputeStepUpHash(cmd.UserId, cmd.Action, cmd.TargetId, cmd.AmountMinorUnits, cmd.Currency, nonce);

        var challenge = new StepUpChallenge(
            Guid.NewGuid(), cmd.UserId, cmd.DeviceId, boundHash, nonce, DateTimeOffset.UtcNow.AddSeconds(60));

        await uow.BeginTransactionAsync(ct);
        try
        {
            await uow.StepUpChallenges.AddAsync(challenge, ct);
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

    public async Task VerifyAndConsumeStepUpAsync(VerifyStepUpCommand cmd, CancellationToken ct = default)
    {
        await uow.BeginTransactionAsync(ct);
        try
        {
            var challenge = await uow.StepUpChallenges.GetLockedByIdAsync(cmd.ChallengeId, ct)
                ?? throw new DomainException("Step-up challenge not found.");

            var device = await uow.Devices.GetLockedByDeviceIdAsync(cmd.DeviceId, ct)
                ?? throw new DomainException("Device not found.");

            var expectedHash = ComputeStepUpHash(
                challenge.UserId, cmd.Action, cmd.TargetId, cmd.AmountMinorUnits, cmd.Currency, challenge.Nonce);

            if (!crypto.VerifyEcdsaP256Signature(device.PublicKeyPem, expectedHash, cmd.SignatureBase64))
                throw new DomainException("Step-up hardware signature verification failed.");

            challenge.VerifyAndConsume(expectedHash, DateTimeOffset.UtcNow);
            uow.StepUpChallenges.Update(challenge);

            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    public static string ComputeStepUpHash(
        Guid userId, string action, string targetId, long amountMinorUnits, string currency, string nonce)
        => HashingHelper.Sha256Hex($"{userId}|{action}|{targetId}|{amountMinorUnits}|{currency.ToUpperInvariant()}|{nonce}");
}
