using System.Net;
using System.Text.Json;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The operator's list of the feedback providers that are believed (002-FR-052).</summary>
public sealed class FeedbackProviderHttpTests : TransportFixture
{
    private const string Path = "/api/admin/email/delivery/feedback-providers";

    private static string Read(JsonElement view) => string.Join(" | ",
        string.Join(",", view.GetProperty("providers").EnumerateArray().Select(x => x.GetString())),
        string.Join(",", view.GetProperty("addresses").EnumerateArray().Select(x => x.GetString())),
        view.GetProperty("bounceHost").GetString(), view.GetProperty("version").GetInt64());

    [Fact]
    public async Task The_operator_lists_the_providers_it_believes_and_nobody_else_sees_them()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var (_, customer) = await TenantAsync(host, platform, "Acme");
        using var __ = customer;
        Assert.Equal(" |  |  | 0", Read(await ReadAsync(platform, Path)));
        await ExecuteAsync("UPDATE email_direct_settings SET bounce_host='mx.platform.test'");

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(platform, Path, new
        {
            providers = new[] { " ARF.Mail.Yahoo.com ", "hotmail.com  Staff@Hotmail.com", "arf.mail.yahoo.com" },
            addresses = new[] { " Reports@Operator.test ", "reports@operator.test" },
            expectedVersion = 0
        })).Status);
        Assert.Equal("arf.mail.yahoo.com,hotmail.com staff@hotmail.com | reports@operator.test | mx.platform.test | 1",
            Read(await ReadAsync(platform, Path)));
        Assert.Equal(1L, await ScalarAsync(
            "SELECT count(*) FROM email_transport_audit WHERE action='feedback.providers_saved'"));

        using var read = await customer.SendAsync(HttpMethod.Get, Path);
        Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
        using var write = await customer.SendAsync(HttpMethod.Post, Path, new { providers = new[] { "a.test" }, addresses = Array.Empty<string>(), expectedVersion = 1 });
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        using var forged = await platform.SendAsync(HttpMethod.Post, Path,
            new { providers = Array.Empty<string>(), addresses = Array.Empty<string>(), expectedVersion = 1 },
            forged: true);
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
    }

    [Fact]
    public async Task Only_domains_and_an_address_of_their_reports_are_taken_and_a_change_made_elsewhere_is_not_lost()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        foreach (var providers in new string?[]?[]
        {
            null, ["localhost"], [""], [null], ["a.test nobody"], ["a.test b@b.test c"], ["https://a.test"],
            Enumerable.Range(0, 21).Select(i => $"p{i}.test").ToArray()
        })
            Assert.Equal("invalid_request", await CodeAsync(platform, Path,
                new { providers, addresses = Array.Empty<string>(), expectedVersion = 0 }, HttpStatusCode.BadRequest));
        foreach (var addresses in new string?[]?[]
        {
            null, [""], [null], ["nobody"], ["a@"], ["a@b.test c@d.test"], ["Reports <a@b.test>"],
            Enumerable.Range(0, 21).Select(i => $"r{i}@b.test").ToArray()
        })
            Assert.Equal("invalid_request", await CodeAsync(platform, Path,
                new { providers = Array.Empty<string>(), addresses, expectedVersion = 0 }, HttpStatusCode.BadRequest));
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(platform, Path, new { providers = new[] { "a.test" }, addresses = Array.Empty<string>(),
                expectedVersion = 0 })).Status);
        Assert.Equal("version_conflict", await CodeAsync(platform, Path,
            new { providers = Array.Empty<string>(), addresses = Array.Empty<string>(), expectedVersion = 0 },
            HttpStatusCode.Conflict));
        // Emptied, nothing is believed again.
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(platform, Path, new { providers = Array.Empty<string>(), addresses = Array.Empty<string>(),
                expectedVersion = 1 })).Status);
        Assert.Equal(" |  |  | 2", Read(await ReadAsync(platform, Path)));
    }
}
