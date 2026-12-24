using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Domains.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class RecoveryCodesTests
{
    [Fact]
    public void Ten_distinct_codes_of_80_bits_are_generated()
    {
        var codes = RecoveryCodes.Generate();
        Assert.Equal(10, codes.Count);
        Assert.Equal(10, codes.Distinct(StringComparer.Ordinal).Count());
        // 16 base32 characters are 80 bits.
        Assert.All(codes, code => Assert.Matches("^[A-Z2-7]{4}(-[A-Z2-7]{4}){3}$", code));
        Assert.Empty(codes.Intersect(RecoveryCodes.Generate()));
    }

    [Theory]
    [InlineData("ABCD-EFGH-IJKL-MNOP")]
    [InlineData("abcd-efgh-ijkl-mnop")]
    [InlineData(" abcdefghijklmnop ")]
    [InlineData("ABCD EFGH IJKL MNOP")]
    public void Typing_variants_give_the_same_digest(string typed)
    {
        Assert.Equal("ABCDEFGHIJKLMNOP", RecoveryCodes.Normalize(typed));
        Assert.Equal(SHA256.HashData(Encoding.ASCII.GetBytes("ABCDEFGHIJKLMNOP")), RecoveryCodes.Digest(RecoveryCodes.Normalize(typed)!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("123456")]
    [InlineData("ABCD-EFGH-IJKL-MNO")]
    [InlineData("ABCD-EFGH-IJKL-MNOPQ")]
    [InlineData("ABCD-EFGH-IJKL-MNO1")]
    [InlineData("ABCD_EFGH_IJKL_MNOP")]
    [InlineData("ABCD-EFGH-IJKL-MNOP                              ")]
    public void Anything_else_is_not_a_recovery_code(string? typed) => Assert.Null(RecoveryCodes.Normalize(typed));
}
