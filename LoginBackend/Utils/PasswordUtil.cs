using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;
using LoginBackend.service;

namespace LoginBackend.Utils;

public class PasswordUtil
{
    private static readonly PasswordHashingOptions DefaultOptions = new();

    public static byte[] HashPassword(string password, byte[] salt, PasswordHashingOptions? options = null)
    {
        var settings = options ?? DefaultOptions;
        using var hasher = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            DegreeOfParallelism = settings.DegreeOfParallelism,
            MemorySize = settings.MemorySizeKb,
            Iterations = settings.Iterations
        };
        return hasher.GetBytes(32);
    }

    public static byte[] GenerateSalt(int length)
    {
        var salt = new byte[length];
        RandomNumberGenerator.Fill(salt);
        return salt;
    }

    public static bool VerifyPassword(string password, byte[] salt, byte[] storedHash, PasswordHashingOptions? options = null)
    {
        var newHash = HashPassword(password, salt, options);
        return CryptographicOperations.FixedTimeEquals(newHash, storedHash);
    }
}