using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class DeliveryOutcomeTests
{
    [Theory]
    [InlineData(250, RecipientState.Accepted)]
    [InlineData(251, RecipientState.Accepted)]
    [InlineData(421, RecipientState.Deferred)]
    [InlineData(450, RecipientState.Deferred)]
    [InlineData(452, RecipientState.Deferred)]
    [InlineData(500, RecipientState.Rejected)]
    [InlineData(550, RecipientState.Rejected)]
    [InlineData(554, RecipientState.Rejected)]
    public void Parsed_replies_are_classified(int code, RecipientState expected) =>
        Assert.Equal(expected, SmtpReplyClassifier.Classify(code));

    [Theory]
    [InlineData(0)]
    [InlineData(199)]
    [InlineData(354)]
    [InlineData(600)]
    public void A_reply_that_decides_nothing_is_not_a_rejection(int code) => Assert.Null(SmtpReplyClassifier.Classify(code));

    [Theory]
    [InlineData("5.1.1 No such user", "5.1.1")]
    [InlineData("4.2.2 Mailbox full", "4.2.2")]
    [InlineData("2.0.0 Ok: queued", "2.0.0")]
    [InlineData("5.999.999 Odd", "5.999.999")]
    [InlineData("No such user 5.1.1", null)]
    [InlineData("5.1 Short", null)]
    [InlineData("3.1.1 Unknown class", null)]
    [InlineData("5.1.1234 Too long", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Only_a_leading_enhanced_status_is_kept(string? reply, string? expected) =>
        Assert.Equal(expected, SmtpReplyClassifier.EnhancedStatus(reply));

    [Theory]
    [InlineData("accepted", "accepted")]
    [InlineData("accepted,rejected", "accepted")]
    [InlineData("accepted,expired,failed", "accepted")]
    [InlineData("accepted,uncertain", "uncertain")]
    [InlineData("rejected,uncertain", "uncertain")]
    [InlineData("rejected", "rejected")]
    [InlineData("rejected,expired", "expired")]
    [InlineData("rejected,failed", "failed")]
    [InlineData("expired,failed", "failed")]
    [InlineData("accepted,deferred", null)]
    [InlineData("uncertain,pending", null)]
    public void A_unit_is_finished_only_when_every_recipient_is(string recipients, string? expected) =>
        Assert.Equal(expected, Parse(recipients) is var states && DeliveryOutcomes.Unit(states) is { } state
            ? state.ToString().ToLowerInvariant() : null);

    [Theory]
    [InlineData("handing_off,pending", "handing_off")]
    [InlineData("leased,accepted", "leased")]
    [InlineData("pending,accepted", "pending")]
    [InlineData("pending,uncertain", "pending")]
    [InlineData("uncertain,accepted", "uncertain")]
    [InlineData("accepted,rejected", "sent")]
    [InlineData("rejected,expired", "failed")]
    [InlineData("failed", "failed")]
    public void The_message_status_is_derived_from_its_units(string units, string expected) =>
        Assert.Equal(expected, DeliveryOutcomes.Message(units.Split(',')));

    private static RecipientState[] Parse(string values) =>
        values.Split(',').Select(x => Enum.Parse<RecipientState>(x, true)).ToArray();
}
