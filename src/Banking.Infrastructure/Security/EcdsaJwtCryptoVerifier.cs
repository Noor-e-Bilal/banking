using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Banking.Application.Feature3_DeviceAuth;
using Microsoft.IdentityModel.Tokens;

namespace Banking.Infrastructure.Security;

public sealed class EcdsaJwtCryptoVerifier : ICryptoVerifier
{
    private readonly SymmetricSecurityKey _signingKey;
    private readonly string _issuer;
    private readonly string _audience;

    public EcdsaJwtCryptoVerifier(string jwtSecret, string issuer = "BankingEngine", string audience = "BankingClients")
    {
        _signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret));
        _issuer = issuer;
        _audience = audience;
    }

    public bool VerifyEcdsaP256Signature(string publicKeyPem, string payload, string base64Signature)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(publicKeyPem);
            var dataBytes = Encoding.UTF8.GetBytes(payload);
            var sigBytes = Convert.FromBase64String(base64Signature);
            return ecdsa.VerifyData(dataBytes, sigBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                || ecdsa.VerifyData(dataBytes, sigBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch
        {
            return false;
        }
    }

    public string IssueShortLivedAccessToken(Guid userId, Guid deviceId, Guid familyId, int keyVersion, TimeSpan ttl)
    {
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
            new Claim("device_id", deviceId.ToString()),
            new Claim("family_id", familyId.ToString()),
            new Claim("key_version", keyVersion.ToString()),
            new Claim("amr", "hwk,bio")
        };

        var creds = new SigningCredentials(_signingKey, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: _issuer,
            audience: _audience,
            claims: claims,
            notBefore: DateTime.UtcNow,
            expires: DateTime.UtcNow.Add(ttl),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public string GenerateSecureRandomToken(int byteLength = 32)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteLength);
        return Convert.ToBase64String(bytes);
    }
}
