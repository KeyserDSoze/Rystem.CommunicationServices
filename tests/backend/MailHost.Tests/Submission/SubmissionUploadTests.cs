using System.Diagnostics;
using Rystem.CommunicationServices.MailHost.Tests.Smtp;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;
using static Rystem.CommunicationServices.MailHost.Tests.Submission.SubmissionWorld;

namespace Rystem.CommunicationServices.MailHost.Tests.Submission;

/// <summary>A message being received takes memory, temporary space and later a processing slot, which all sessions
/// share: room for it is promised before it is asked for.</summary>
[Collection("DKIM signing")]
public sealed class SubmissionUploadTests : SubmissionHostFixture
{
    private const string OneMessage = "10485760";

    private static async Task<string> DataAsync(Wire wire)
    {
        Assert.StartsWith("250 ", await wire.CommandAsync($"MAIL FROM:<{Address}>"));
        Assert.StartsWith("250 ", await wire.CommandAsync("RCPT TO:<first@example.org>"));
        return await wire.CommandAsync("DATA");
    }

    private static async Task<string> CompleteAsync(Wire wire)
    {
        await wire.SendAsync(SubmissionLab.Message());
        return await wire.CommandAsync(".");
    }

    [Fact]
    public async Task A_user_over_their_share_is_asked_to_come_back_before_any_data()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Submission:MaximumUploadBytesPerPrincipal", OneMessage));
        await using var first = await world.SignedInAsync(host);
        await using var second = await world.SignedInAsync(host);
        Assert.StartsWith("354 ", await DataAsync(first));

        Assert.StartsWith("451 4.3.1 ", await DataAsync(second));
        // The transaction is over and nothing that follows is taken for a message.
        Assert.StartsWith("503 ", await second.CommandAsync("DATA"));

        // Processed: the room is free before the answer is given.
        Assert.StartsWith("250 2.0.0 ", await CompleteAsync(first));
        Assert.StartsWith("354 ", await DataAsync(second));
        Assert.StartsWith("250 2.0.0 ", await CompleteAsync(second));
    }

    [Fact]
    public async Task A_refused_message_and_a_dropped_session_give_their_room_back()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Submission:MaximumUploadBytesPerPrincipal", OneMessage));
        await using var second = await world.SignedInAsync(host);
        await using (var first = await world.SignedInAsync(host))
        {
            Assert.StartsWith("354 ", await DataAsync(first));
            await first.SendAsync(SubmissionLab.Message(from: "ceo@mail.test"));
            Assert.StartsWith("550 ", await first.CommandAsync("."));
            Assert.StartsWith("354 ", await DataAsync(first));
            Assert.StartsWith("451 4.3.1 ", await DataAsync(second));
        }

        var waited = Stopwatch.StartNew();
        string answer;
        while ((answer = await DataAsync(second)).StartsWith("451", StringComparison.Ordinal) && waited.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(100);
        Assert.StartsWith("354 ", answer);
    }

    [Fact]
    public async Task By_default_one_user_cannot_hold_every_processing_slot()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        var wires = new List<Wire>();
        try
        {
            var answers = new List<string>();
            for (var i = 0; i < 5; i++)
            {
                wires.Add(await world.SignedInAsync(host));
                answers.Add((await DataAsync(wires[i]))[..3]);
            }
            Assert.Equal(["354", "354", "354", "354", "451"], answers);
        }
        finally
        {
            foreach (var wire in wires) await wire.DisposeAsync();
        }
    }
}
