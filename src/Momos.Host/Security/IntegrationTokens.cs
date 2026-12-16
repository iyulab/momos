using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Momos.Host.Security;

/// <summary>
/// Tokens for integration clients: a recognizable prefix and 32 random bytes. A fast hash is enough
/// to store them — there is no low-entropy secret to slow a guesser down on.
/// </summary>
public static class IntegrationTokens
{
    public const string Prefix = "mtk_";

    public static string Generate() => Prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
