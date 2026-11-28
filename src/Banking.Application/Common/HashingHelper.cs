using System.Security.Cryptography;
using System.Text;

namespace Banking.Application.Common;

public static class HashingHelper
{
    public static string Sha256Hex(string raw)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
