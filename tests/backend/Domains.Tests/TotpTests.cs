using System.Text;
using Rystem.CommunicationServices.Domains.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class TotpTests
{
    // RFC 6238 appendix B, SHA-1 secret.
    private static readonly byte[] Secret = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    [InlineData(59L, "94287082")]
    [InlineData(1111111109L, "07081804")]
    [InlineData(1111111111L, "14050471")]
    [InlineData(1234567890L, "89005924")]
    [InlineData(2000000000L, "69279037")]
    [InlineData(20000000000L, "65353130")]
    public void Codes_follow_the_rfc_test_vectors(long seconds, string expected)
    {
        var step = Totp.Step(DateTimeOffset.FromUnixTimeSeconds(seconds));
        Assert.Equal(expected, Totp.Code(Secret, step, 8));
        Assert.Equal(expected[2..], Totp.Code(Secret, step));
    }

    [Theory]
    [InlineData(-2, false)]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void One_step_of_clock_drift_is_accepted(int offset, bool accepted)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1234567890);
        var step = Totp.Step(now) + offset;
        Assert.Equal(accepted ? step : null, Totp.Match(Secret, Totp.Code(Secret, step), now, 0));
    }

    [Fact]
    public void An_accepted_step_and_every_earlier_one_are_refused()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1234567890);
        var step = Totp.Step(now);
        Assert.Equal(step, Totp.Match(Secret, Totp.Code(Secret, step), now, step - 1));
        Assert.Null(Totp.Match(Secret, Totp.Code(Secret, step), now, step));
        Assert.Null(Totp.Match(Secret, Totp.Code(Secret, step - 1), now, step));
        Assert.Equal(step + 1, Totp.Match(Secret, Totp.Code(Secret, step + 1), now, step));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12a456")]
    [InlineData("１２３４５６")]
    public void Anything_that_is_not_six_digits_never_matches(string? code) =>
        Assert.Null(Totp.Match(Secret, code, DateTimeOffset.FromUnixTimeSeconds(59), 0));

    [Fact]
    public void Spaces_typed_by_the_user_are_ignored()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(59);
        var code = Totp.Code(Secret, Totp.Step(now));
        Assert.Equal(Totp.Step(now), Totp.Match(Secret, $" {code[..3]} {code[3..]} ", now, 0));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("f", "MY")]
    [InlineData("fo", "MZXQ")]
    [InlineData("foo", "MZXW6")]
    [InlineData("foobar", "MZXW6YTBOI")]
    public void The_text_key_is_unpadded_base32(string value, string expected) =>
        Assert.Equal(expected, Totp.Base32(Encoding.ASCII.GetBytes(value)));

    [Fact]
    public void New_secrets_are_160_random_bits()
    {
        var first = Totp.NewSecret();
        Assert.Equal(20, first.Length);
        Assert.NotEqual(first, Totp.NewSecret());
    }

    [Fact]
    public void The_provisioning_uri_names_the_account_and_fixes_the_parameters() =>
        Assert.Equal("otpauth://totp/Rystem:ad%20min?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&issuer=Rystem&algorithm=SHA1&digits=6&period=30",
            Totp.ProvisioningUri("ad min", Secret));
}
