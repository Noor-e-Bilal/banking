namespace Banking.Application.Feature3_DeviceAuth;

public interface ICryptoVerifier
{
    bool VerifyEcdsaP256Signature(string publicKeyPem, string payload, string signatureBase64);
    string MintJwtAccessToken(Guid userId, string deviceId, Guid familyId, int keyVersion, IEnumerable<string> amrClaims);
    string GenerateOpaqueRefreshToken();
}
