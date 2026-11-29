using System.Security.Cryptography;
using System.Text;
using Banking.Application.Feature3_DeviceAuth;
using Banking.Domain.Common;
using Banking.Domain.Feature3_DeviceAuth;
using Xunit;

namespace Banking.Tests;

public class DeviceAuthSecurityTests
{
    [Fact]
    public async Task ParallelRefresh_Within10Seconds_ReturnsSameRawChildToken()
    {
        var uow = new FakeUow();
        var crypto = new FakeCrypto();
        var svc = new DeviceAuthService(uow, crypto);

        var (deviceId, pem, key) = CreateDevice();
        await svc.RegisterDeviceAsync(Guid.NewGuid(), deviceId, pem);

        var challenge = await svc.IssueLoginChallengeAsync(deviceId);
        var loginSig = Sign(key, $"{deviceId}|{challenge.Nonce}");
        var pair = await svc.LoginWithDeviceSignatureAsync(deviceId, challenge.Nonce, loginSig);

        var t1 = await svc.RotateRefreshTokenAsync(pair.RefreshToken, deviceId);
        var t2 = await svc.RotateRefreshTokenAsync(pair.RefreshToken, deviceId);

        Assert.Equal(t1.RefreshToken, t2.RefreshToken);
        Assert.NotEqual(pair.RefreshToken, t1.RefreshToken);
    }

    [Fact]
    public async Task Replay_AfterGraceWindow_RevokesFamily()
    {
        var uow = new FakeUow();
        var crypto = new FakeCrypto();
        var svc = new DeviceAuthService(uow, crypto);

        var (deviceId, pem, key) = CreateDevice();
        await svc.RegisterDeviceAsync(Guid.NewGuid(), deviceId, pem);
        var challenge = await svc.IssueLoginChallengeAsync(deviceId);
        var pair = await svc.LoginWithDeviceSignatureAsync(deviceId, challenge.Nonce, Sign(key, $"{deviceId}|{challenge.Nonce}"));

        await svc.RotateRefreshTokenAsync(pair.RefreshToken, deviceId);

        // Force used token outside grace window
        var used = uow.RefreshTokenStore.Single(t => t.TokenHash == Hash(pair.RefreshToken));
        used.GetType().GetProperty("UsedAt")!.SetValue(used, DateTimeOffset.UtcNow.AddSeconds(-30));

        var ex = await Assert.ThrowsAsync<DomainException>(() => svc.RotateRefreshTokenAsync(pair.RefreshToken, deviceId));
        Assert.Equal("TOKEN_REUSE_COMPROMISE", ex.Code);
        Assert.True(uow.FamilyStore.Single().IsRevoked);
    }

    [Fact]
    public async Task Rekey_RevokesOldFamilies_AndIncrementsKeyVersion()
    {
        var uow = new FakeUow();
        var crypto = new FakeCrypto();
        var svc = new DeviceAuthService(uow, crypto);

        var (deviceId, pem, key) = CreateDevice();
        await svc.RegisterDeviceAsync(Guid.NewGuid(), deviceId, pem);
        var challenge = await svc.IssueLoginChallengeAsync(deviceId);
        await svc.LoginWithDeviceSignatureAsync(deviceId, challenge.Nonce, Sign(key, $"{deviceId}|{challenge.Nonce}"));

        var (_, newPem, _) = CreateDevice();
        await svc.RekeyDeviceAsync(deviceId, newPem, true);

        var device = uow.DeviceStore.Single(d => d.DeviceId == deviceId);
        Assert.Equal(2, device.KeyVersion);
        Assert.All(uow.FamilyStore.Where(f => f.DeviceId == deviceId), f => Assert.True(f.IsRevoked));
    }

    [Fact]
    public async Task StepUp_RejectsTamperedAmount()
    {
        var uow = new FakeUow();
        var crypto = new FakeCrypto();
        var svc = new DeviceAuthService(uow, crypto);

        var (deviceId, pem, key) = CreateDevice();
        var userId = Guid.NewGuid();
        await svc.RegisterDeviceAsync(userId, deviceId, pem);

        var issue = await svc.CreateStepUpChallengeAsync(userId, deviceId, "EXTERNAL_TRANSFER", "IBAN1", 30_000_00, "PKR");

        var tamperedPayload = $"action=EXTERNAL_TRANSFER;beneficiary=IBAN1;amount=100;currency=PKR;nonce={issue.Nonce}";
        var sig = Sign(key, tamperedPayload);

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            svc.VerifyAndConsumeStepUpAsync(deviceId, issue.Nonce, tamperedPayload, sig));

        Assert.Equal("STEP_UP_PAYLOAD_TAMPERED", ex.Code);
    }

    private static (string deviceId, string pem, ECDsa key) CreateDevice()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = key.ExportSubjectPublicKeyInfoPem();
        return (Guid.NewGuid().ToString(), pem, key);
    }

    private static string Sign(ECDsa key, string payload)
    {
        var sig = key.SignData(Encoding.UTF8.GetBytes(payload), HashAlgorithmName.SHA256);
        return Convert.ToBase64String(sig);
    }

    private static string Hash(string raw)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private sealed class FakeCrypto : ICryptoVerifier
    {
        public bool VerifyEcdsaP256Signature(string publicKeyPem, string message, string signatureBase64)
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(publicKeyPem);
            var sig = Convert.FromBase64String(signatureBase64);
            return ecdsa.VerifyData(Encoding.UTF8.GetBytes(message), sig, HashAlgorithmName.SHA256);
        }

        public string MintAccessToken(Guid userId, string deviceId, Guid familyId, int keyVersion, TimeSpan ttl)
            => Convert.ToBase64String(Guid.NewGuid().ToByteArray());
    }
}
