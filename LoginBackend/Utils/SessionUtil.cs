using System.Security.Cryptography;
using System.Text;

namespace LoginBackend.Utils;

public class SessionUtil
{
    public static string GenerateToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}