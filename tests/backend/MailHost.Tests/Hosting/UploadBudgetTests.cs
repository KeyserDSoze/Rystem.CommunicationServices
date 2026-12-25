using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Rystem.CommunicationServices.MailHost.Hosting;
using Rystem.CommunicationServices.MailHost.Imap;
using Rystem.CommunicationServices.MailHost.Submission;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Hosting;

/// <summary>What the uploads held at once may take of memory and of the temporary folder, for everybody and for each
/// user, and how it is configured.</summary>
public sealed class UploadBudgetTests
{
    private const long MiB = 1024 * 1024;
    private static readonly Guid Anna = Guid.NewGuid(), Bruno = Guid.NewGuid();

    [Fact]
    public void A_user_holds_no_more_than_their_share_and_others_are_not_affected()
    {
        var budget = new UploadBudget(total: 100, perPrincipal: 40);
        using var first = budget.Reserve(Anna, 30);
        using var second = budget.Reserve(Anna, 10);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(budget.Reserve(Anna, 1));
        using var other = budget.Reserve(Bruno, 40);
        Assert.NotNull(other);
    }

    [Fact]
    public void All_users_together_hold_no_more_than_the_node_has()
    {
        var budget = new UploadBudget(total: 100, perPrincipal: 60);
        using var first = budget.Reserve(Anna, 60);
        Assert.Null(budget.Reserve(Bruno, 41));
        using var second = budget.Reserve(Bruno, 40);
        Assert.NotNull(second);
        Assert.Null(budget.Reserve(Guid.NewGuid(), 1));
    }

    [Fact]
    public void What_is_released_is_free_again_and_only_once()
    {
        var budget = new UploadBudget(total: 100, perPrincipal: 100);
        var first = budget.Reserve(Anna, 60)!;
        using var second = budget.Reserve(Anna, 40);
        first.Dispose();
        first.Dispose();
        using var third = budget.Reserve(Anna, 60);
        Assert.NotNull(third);
        Assert.Null(budget.Reserve(Anna, 1));
    }

    [Fact]
    public void A_refused_reservation_takes_nothing()
    {
        var budget = new UploadBudget(total: 100, perPrincipal: 100);
        Assert.Null(budget.Reserve(Anna, 101));
        using var all = budget.Reserve(Anna, 100);
        Assert.NotNull(all);
        Assert.Null(budget.Reserve(Bruno, 1));
    }

    [Fact]
    public void Imap_defaults_leave_room_for_a_full_message_and_can_be_changed()
    {
        var defaults = Imap();
        Assert.Equal((384 * MiB, 96 * MiB), (defaults.MaximumUploadBytes, defaults.MaximumUploadBytesPerPrincipal));
        Assert.True(defaults.MaximumUploadBytesPerPrincipal >= defaults.MaximumAppendBytes);

        var set = Imap(("Imap:MaximumAppendBytes", "1048576"), ("Imap:MaximumUploadBytesPerPrincipal", "1048576"),
            ("Imap:MaximumUploadBytes", "2097152"));
        Assert.Equal((2 * MiB, MiB), (set.MaximumUploadBytes, set.MaximumUploadBytesPerPrincipal));
        // A share larger than the default for the node raises that default.
        Assert.Equal(500 * MiB, Imap(("Imap:MaximumUploadBytesPerPrincipal", "524288000")).MaximumUploadBytes);
    }

    [Theory]
    [InlineData("Imap:MaximumUploadBytesPerPrincipal", "75497471")]
    [InlineData("Imap:MaximumUploadBytes", "100663295")]
    [InlineData("Imap:MaximumUploadBytes", "many")]
    public void Imap_refuses_a_budget_that_a_full_message_does_not_fit(string key, string value) =>
        Assert.Throws<InvalidOperationException>(() => Imap((key, value)));

    [Fact]
    public void Submission_defaults_keep_processing_slots_free_for_others_and_can_be_changed()
    {
        var defaults = Submission();
        Assert.Equal((384 * MiB, 40 * MiB), (defaults.MaximumUploadBytes, defaults.MaximumUploadBytesPerPrincipal));
        // Fewer slots than usual, a smaller share; one message at a time stays possible.
        Assert.Equal(20 * MiB, Submission(("Submission:MaximumConcurrentMessages", "4")).MaximumUploadBytesPerPrincipal);
        Assert.Equal(10 * MiB, Submission(("Submission:MaximumConcurrentMessages", "1")).MaximumUploadBytesPerPrincipal);
        Assert.Equal(40 * MiB, Submission(("Submission:MaximumConcurrentMessages", "100")).MaximumUploadBytesPerPrincipal);
        var set = Submission(("Submission:MaximumUploadBytesPerPrincipal", "73400320"),
            ("Submission:MaximumUploadBytes", "104857600"));
        Assert.Equal((100 * MiB, 70 * MiB), (set.MaximumUploadBytes, set.MaximumUploadBytesPerPrincipal));
    }

    [Theory]
    [InlineData("Submission:MaximumUploadBytesPerPrincipal", "10485759")]
    // Eight slots: no user may hold all of them.
    [InlineData("Submission:MaximumUploadBytesPerPrincipal", "73400321")]
    [InlineData("Submission:MaximumUploadBytes", "41943039")]
    public void Submission_refuses_a_budget_that_is_too_small_or_lets_one_user_take_every_slot(string key, string value) =>
        Assert.Throws<InvalidOperationException>(() => Submission((key, value)));

    private static ImapOptions Imap(params (string, string?)[] values) => ImapOptions.Read(Configuration(values,
        ("MailHost:Role", "imap"), ("Imap:Enabled", "true"), ("MailPlatform:ImapHostName", "imap.platform.test")), new Production());

    private static SubmissionOptions Submission(params (string, string?)[] values) => SubmissionOptions.Read(Configuration(values,
        ("MailHost:Role", "submission"), ("Submission:Enabled", "true"),
        ("MailPlatform:SubmissionHostName", "smtp.platform.test")), new Production());

    private static IConfiguration Configuration((string, string?)[] values, params (string, string?)[] required) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            required.Concat(values).Select(x => KeyValuePair.Create(x.Item1, x.Item2))).Build();

    private sealed class Production : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "MailHost";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
