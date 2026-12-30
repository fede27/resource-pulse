using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace TimeSloth.Services.Access;

/// <summary>
/// The secret in an invitation link (ADR-0042). It is in the mail and nowhere else: we
/// keep its hash, which is enough to recognise it.
/// </summary>
public static class InviteToken
{
    /// <summary>How long a link works. The invite it belongs to does not expire.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    public static string Create() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    // No salt and no slow hash: there is nothing to guess in 256 random bits.
    public static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
