using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using JobsFinder.Application.Auth;

namespace JobsFinder.Infrastructure.Identity;

/// <summary>
/// RFC 6238 time-based one-time passwords (HMAC-SHA1, as authenticator apps use by default) for F1.1-AC6.
/// Unlike Identity's <c>AuthenticatorTokenProvider</c>, <see cref="Verify"/> reports which time step matched, so the
/// caller can refuse a code whose step was already used (replay), and it takes "now" from <see cref="TimeProvider"/>.
/// </summary>
internal static class Totp
{
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>The RFC 6238 time step that <paramref name="time"/> falls in (T0 = Unix epoch).</summary>
    public static long TimeStep(DateTimeOffset time) => time.ToUnixTimeSeconds() / AuthLimits.TotpPeriodSeconds;

    /// <summary>The code for <paramref name="timeStep"/> (RFC 4226 dynamic truncation), zero-padded to <paramref name="digits"/>.</summary>
    public static string Compute(byte[] key, long timeStep, int digits = AuthLimits.TotpDigits)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfLessThan(digits, 6);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(digits, 8);

        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, timeStep);

        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(key, counter, hash);

        var offset = hash[^1] & 0x0F;
        var binary = BinaryPrimitives.ReadInt32BigEndian(hash.Slice(offset, 4)) & 0x7FFFFFFF;
        var modulo = 1;
        for (var i = 0; i < digits; i++)
        {
            modulo *= 10;
        }

        return (binary % modulo).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(digits, '0');
    }

    /// <summary>
    /// The time step whose code is <paramref name="code"/>, within <see cref="AuthLimits.TotpAllowedDriftSteps"/> of
    /// <paramref name="now"/>; null when none matches. Every candidate is compared in constant time.
    /// </summary>
    public static long? Verify(byte[] key, string code, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (code is not { Length: AuthLimits.TotpDigits } || !code.All(char.IsAsciiDigit))
        {
            return null;
        }

        var given = Encoding.ASCII.GetBytes(code);
        var current = TimeStep(now);
        long? match = null;
        for (var step = current - AuthLimits.TotpAllowedDriftSteps; step <= current + AuthLimits.TotpAllowedDriftSteps; step++)
        {
            // No early exit: the time taken does not depend on which step (if any) matched.
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Compute(key, step)), given))
            {
                match = step;
            }
        }

        return match;
    }

    /// <summary>Decodes an RFC 4648 base32 key, as Identity generates it (upper case; spaces and padding ignored).</summary>
    public static byte[] DecodeKey(string base32)
    {
        ArgumentNullException.ThrowIfNull(base32);

        var output = new List<byte>(base32.Length * 5 / 8);
        var buffer = 0;
        var bits = 0;
        foreach (var raw in base32)
        {
            if (raw is ' ' or '=' or '-')
            {
                continue;
            }

            var value = Base32Alphabet.IndexOf(char.ToUpperInvariant(raw), StringComparison.Ordinal);
            if (value < 0)
            {
                throw new FormatException("The authenticator key is not base32.");
            }

            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                output.Add((byte)(buffer >> bits));
                buffer &= (1 << bits) - 1;
            }
        }

        return [.. output];
    }
}
