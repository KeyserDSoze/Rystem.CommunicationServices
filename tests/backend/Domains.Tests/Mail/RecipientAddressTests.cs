using Rystem.CommunicationServices.Domains.Mail.Mailboxes;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class RecipientAddressTests
{
    [Theory]
    [InlineData("Anna.Rossi@Mail.Test", "anna.rossi@mail.test")]
    [InlineData("o'brien+news@mail.test", "o'brien+news@mail.test")]
    [InlineData("a@xn--bcher-kva.test", "a@xn--bcher-kva.test")]
    public void Addresses_are_ascii_and_case_insensitive(string value, string expected) =>
        Assert.Equal(expected, RecipientAddress.TryParse(value)?.Value);

    [Theory]
    [InlineData("")]
    [InlineData("anna")]
    [InlineData("@mail.test")]
    [InlineData("anna@")]
    [InlineData("an na@mail.test")]
    [InlineData(".anna@mail.test")]
    [InlineData("anna.@mail.test")]
    [InlineData("an..na@mail.test")]
    [InlineData("\"anna\"@mail.test")]
    [InlineData("anna%other.test@mail.test")]
    [InlineData("other.test!anna@mail.test")]
    [InlineData("annà@mail.test")]
    [InlineData("anna@bücher.test")]
    [InlineData("anna@[192.0.2.1]")]
    [InlineData("anna@mail@test.org")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa@mail.test")]
    public void Other_forms_are_refused(string value) => Assert.Null(RecipientAddress.TryParse(value));

    [Theory]
    [InlineData("anna+shop@mail.test", "anna@mail.test")]
    [InlineData("anna+a+b@mail.test", "anna@mail.test")]
    [InlineData("anna@mail.test", null)]
    [InlineData("+anna@mail.test", null)]
    public void A_plus_tag_has_a_base_address(string value, string? expected) =>
        Assert.Equal(expected, RecipientAddress.TryParse(value)!.PlusBase);

    [Theory]
    [InlineData("postmaster", true)]
    [InlineData("abuse", true)]
    [InlineData("postmaster+x", false)]
    [InlineData("admin", false)]
    public void Postmaster_and_abuse_are_reserved_names(string local, bool expected) =>
        Assert.Equal(expected, RecipientAddress.IsReserved(local));
}
