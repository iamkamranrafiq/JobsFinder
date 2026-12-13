using System.Text;
using JobsFinder.Infrastructure.Identity;

namespace JobsFinder.IntegrationTests.Auth;

/// <summary>
/// F1.1-AC6: the RFC 6238 TOTP verifier. Pure functions, no database; they live here because <see cref="Totp"/> is
/// internal to Infrastructure, which is visible to this project only.
/// </summary>
public class TotpTests
{
    // RFC 6238 Appendix B: the SHA-1 seed is the ASCII string "12345678901234567890".
    private static readonly byte[] RfcKey = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    [InlineData(59L, "94287082")]
    [InlineData(1111111109L, "07081804")]
    [InlineData(1111111111L, "14050471")]
    [InlineData(1234567890L, "89005924")]
    [InlineData(2000000000L, "69279037")]
    [InlineData(20000000000L, "65353130")]
    public void Totp_Rfc6238Vectors_Match_F1_1_AC6(long unixSeconds, string expected)
    {
        var step = Totp.TimeStep(DateTimeOffset.FromUnixTimeSeconds(unixSeconds));

        Assert.Equal(expected, Totp.Compute(RfcKey, step, digits: 8));
        // The 6-digit code is the last 6 digits of the same truncated value.
        Assert.Equal(expected[2..], Totp.Compute(RfcKey, step));
    }

    [Fact]
    public void Totp_AcceptsOneStepDrift_RejectsTwo_F1_1_AC6()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_015);
        var step = Totp.TimeStep(now);

        Assert.Equal(step, Totp.Verify(RfcKey, Totp.Compute(RfcKey, step), now));
        Assert.Equal(step - 1, Totp.Verify(RfcKey, Totp.Compute(RfcKey, step - 1), now));
        Assert.Equal(step + 1, Totp.Verify(RfcKey, Totp.Compute(RfcKey, step + 1), now));
        Assert.Null(Totp.Verify(RfcKey, Totp.Compute(RfcKey, step - 2), now));
        Assert.Null(Totp.Verify(RfcKey, Totp.Compute(RfcKey, step + 2), now));
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12345a")]
    [InlineData(" 12345")]
    public void Totp_WrongLengthOrNonDigits_Rejected_F1_1_AC6(string code)
    {
        Assert.Null(Totp.Verify(RfcKey, code, DateTimeOffset.FromUnixTimeSeconds(59)));
    }

    [Fact]
    public void Totp_DecodeKey_ReadsRfc4648Base32_F1_1_AC6()
    {
        // RFC 4648 §10 test vector, and the RFC 6238 seed in base32 (spaces and lower case as users type it).
        Assert.Equal("foobar"u8.ToArray(), Totp.DecodeKey("MZXW6YTBOI======"));
        Assert.Equal(RfcKey, Totp.DecodeKey("gezd gnbv gy3t qojq gezd gnbv gy3t qojq"));
        Assert.Throws<FormatException>(() => Totp.DecodeKey("NOT1BASE32"));
    }
}
