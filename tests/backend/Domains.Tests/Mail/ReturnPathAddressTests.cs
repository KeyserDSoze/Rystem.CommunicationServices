using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class ReturnPathAddressTests
{
    private static readonly Guid Token = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    [Fact]
    public void The_address_carries_only_the_token_at_the_return_path_host_of_the_sender_domain()
    {
        var address = ReturnPathAddress.Format(Token, "bounce", "example.test");
        Assert.Equal("b+0f8fad5bd9cb469fa16570867728950e@bounce.example.test", address);
        Assert.True(ReturnPathAddress.TryParse(address, "bounce", out var token, out var domain));
        Assert.Equal((Token, "example.test"), (token, domain));
    }

    [Theory]
    // A peer may change the case of the whole address.
    [InlineData("B+0F8FAD5BD9CB469FA16570867728950E@BOUNCE.EXAMPLE.TEST")]
    public void A_report_addressed_in_another_case_is_recognised(string address)
    {
        Assert.True(ReturnPathAddress.TryParse(address, "bounce", out var token, out var domain));
        Assert.Equal((Token, "example.test"), (token, domain));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("user@example.test")]
    [InlineData("b+0f8fad5bd9cb469fa16570867728950e@example.test")]
    [InlineData("b+0f8fad5bd9cb469fa16570867728950e@bounce")]
    [InlineData("b+0f8fad5bd9cb469fa16570867728950e@other.example.test")]
    [InlineData("b+0f8fad5b-d9cb-469f-a165-70867728950e@bounce.example.test")]
    [InlineData("b+0f8fad5bd9cb469fa16570867728950@bounce.example.test")]
    [InlineData("b+0f8fad5bd9cb469fa16570867728950g@bounce.example.test")]
    [InlineData("c+0f8fad5bd9cb469fa16570867728950e@bounce.example.test")]
    [InlineData("b+0f8fad5bd9cb469fa16570867728950e@bounce.example.test@x.test")]
    public void Anything_else_is_not_a_return_path(string? address) =>
        Assert.False(ReturnPathAddress.TryParse(address, "bounce", out _, out _));

    [Theory]
    [InlineData("b+0f8fad5bd9cb469fa16570867728950e@bounce.example.test", "0f8fad5bd9cb469fa16570867728950e", "bounce.example.test")]
    [InlineData("B+0F8FAD5BD9CB469FA16570867728950E@Returns.Example.TEST", "0f8fad5bd9cb469fa16570867728950e", "returns.example.test")]
    // The preflight probe (002-FR-047 check 5) carries no message.
    [InlineData("b+00000000000000000000000000000000@bounce.mx.example.test", "00000000000000000000000000000000", "bounce.mx.example.test")]
    public void A_report_address_is_read_before_the_label_is_known(string address, string token, string host)
    {
        Assert.True(ReturnPathAddress.TryRead(address, out var read, out var name));
        Assert.Equal((Guid.ParseExact(token, "N"), host), (read, name));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("postmaster@bounce.example.test")]
    [InlineData("b+0f8fad5bd9cb469fa16570867728950e@localhost")]
    [InlineData("b+0f8fad5bd9cb469fa16570867728950e@bounce.example.test@x.test")]
    [InlineData("b+0f8fad5bd9cb469fa16570867728950e@[192.0.2.1]")]
    [InlineData("b+0f8fad5bd9cb469fa16570867728950@bounce.example.test")]
    public void Other_addresses_are_not_report_addresses(string? address) =>
        Assert.False(ReturnPathAddress.TryRead(address, out _, out _));

    [Theory]
    [InlineData("bounce", true)]
    [InlineData("rp-1", true)]
    [InlineData("", false)]
    [InlineData("a.b", false)]
    [InlineData("-a", false)]
    [InlineData("a_b", false)]
    [InlineData("Bounce", false)]
    public void The_label_is_one_lower_case_host_label(string label, bool valid) =>
        Assert.Equal(valid, ReturnPathAddress.IsValidLabel(label));

    [Fact]
    public void A_token_or_label_that_cannot_be_read_back_is_refused()
    {
        Assert.Throws<ArgumentException>(() => ReturnPathAddress.Format(Guid.Empty, "bounce", "example.test"));
        Assert.Throws<ArgumentException>(() => ReturnPathAddress.Format(Token, "a.b", "example.test"));
    }
}
