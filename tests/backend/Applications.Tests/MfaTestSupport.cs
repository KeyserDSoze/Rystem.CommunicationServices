using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Rystem.CommunicationServices.Domains.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>A frozen clock, so a test chooses the time step of every code.</summary>
internal sealed class TestClock : TimeProvider
{
    private DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 * 30);
    public override DateTimeOffset GetUtcNow() => now;
    public void NextStep() => now = now.AddSeconds(30);
    public void Advance(TimeSpan by) => now += by;
    public string Code(byte[] secret, int offset = 0) => Totp.Code(secret, Totp.Step(now) + offset);
}

/// <summary>An enrolled authenticator as the user's phone and notes would hold it.</summary>
internal sealed record Enrolment(byte[] Secret, string[] RecoveryCodes)
{
    /// <summary>Enrols the signed-in browser. Confirmation ends its sessions.</summary>
    public static Task<Enrolment> CreateAsync(TestBrowser browser, TestClock clock) =>
        CreateAsync((path, body) => browser.SendAsync(HttpMethod.Post, path, body), clock);

    public static Task<Enrolment> CreateAsync(HttpClient client, TestClock clock) => CreateAsync(async (path, body) =>
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        var token = await client.GetFromJsonAsync<JsonElement>("/api/admin/auth/csrf");
        request.Headers.Add("X-CSRF-TOKEN", token.GetProperty("token").GetString());
        return await client.SendAsync(request);
    }, clock);

    private static async Task<Enrolment> CreateAsync(Func<string, object, Task<HttpResponseMessage>> post, TestClock clock)
    {
        using var started = await post("/api/admin/auth/mfa/enrollment", new { });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var secret = Decode((await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!);
        using var confirmed = await post("/api/admin/auth/mfa/confirm", new { code = clock.Code(secret) });
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var codes = (await confirmed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("recoveryCodes")
            .EnumerateArray().Select(x => x.GetString()!).ToArray();
        // The confirmation consumed this step; later codes come from the next one.
        clock.NextStep();
        return new(secret, codes);
    }

    public static byte[] Decode(string base32)
    {
        var result = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var character in base32)
        {
            buffer = (buffer << 5 | "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(character)) & 0xFFFF;
            bits += 5;
            if (bits >= 8) { bits -= 8; result.Add((byte)(buffer >> bits)); }
        }
        return [.. result];
    }
}
