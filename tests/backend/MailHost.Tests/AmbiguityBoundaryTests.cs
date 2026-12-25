using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests;

/// <summary>002-AC-09: only a connection lost after the message data started, without a final reply, is uncertain.</summary>
[Collection("DKIM signing")]
public sealed class AmbiguityBoundaryTests
{
    public static TheoryData<PeerDrop, bool, RecipientState> Phases()
    {
        var data = new TheoryData<PeerDrop, bool, RecipientState>();
        foreach (var stall in new[] { false, true })
        {
            data.Add(PeerDrop.Greeting, stall, RecipientState.Deferred);
            data.Add(PeerDrop.Ehlo, stall, RecipientState.Deferred);
            data.Add(PeerDrop.Mail, stall, RecipientState.Deferred);
            data.Add(PeerDrop.Rcpt, stall, RecipientState.Deferred);
            data.Add(PeerDrop.Data, stall, RecipientState.Deferred);
            data.Add(PeerDrop.FinalReply, stall, RecipientState.Uncertain);
        }
        data.Add(PeerDrop.DuringData, false, RecipientState.Uncertain);
        data.Add(PeerDrop.AfterFinalReply, false, RecipientState.Accepted);
        return data;
    }

    [Theory]
    [MemberData(nameof(Phases))]
    public async Task A_lost_or_silent_connection_is_uncertain_only_after_the_data_started(PeerDrop phase, bool stall,
        RecipientState expected)
    {
        await using var peer = new FakeSmtpPeer { OfferStartTls = false };
        if (stall) peer.Stall = phase; else peer.Drop = phase;
        var harness = new DirectHarness();

        var result = await harness.DeliverAsync(peer.Port);

        Assert.Equal(expected, Assert.Single(result.Recipients).State);
        Assert.InRange(harness.Fences, 0, 1);
    }
}
