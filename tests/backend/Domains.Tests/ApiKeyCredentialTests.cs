using System.Security.Cryptography;
using System.Text.Json;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class ApiKeyCredentialTests
{
    [Fact]
    public void Generated_credentials_round_trip_and_reveal_only_once()
    {
        var first = ApiKeyCredential.Generate();
        var second = ApiKeyCredential.Generate();
        var token = first.RevealOnce()!;
        Assert.NotEqual(Guid.Empty, first.Id);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(ApiKeyCredential.TokenLength, token.Length);
        Assert.Null(first.RevealOnce());
        Assert.NotEqual(token, second.RevealOnce());
        Assert.True(ApiKeyCredential.TryDigest(token, out var id, out var digest));
        Assert.Equal(first.Id, id);
        Assert.Equal(ApiKeyCredential.DigestLength, digest.Length);
        Assert.Equal(first.CopyDigest(), digest);
        Assert.True(ApiKeyCredential.Verify(token, first.Id, first.CopyDigest()));
        Assert.False(ApiKeyCredential.Verify(token, second.Id, first.CopyDigest()));
        Assert.False(ApiKeyCredential.Verify(token, first.Id, second.CopyDigest()));
        Assert.False(ApiKeyCredential.Verify(token, first.Id, new byte[31]));
        var altered = token[..^1] + (token[^1] == '0' ? '1' : '0');
        Assert.False(ApiKeyCredential.Verify(altered, first.Id, first.CopyDigest()));
    }

    [Fact]
    public async Task Concurrent_reveal_has_only_one_winner()
    {
        var material = ApiKeyCredential.Generate();
        var tokens = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(material.RevealOnce)));
        var token = Assert.Single(tokens, value => value is not null);
        Assert.True(ApiKeyCredential.Verify(token, material.Id, material.CopyDigest()));
    }

    [Fact]
    public void Secret_and_digest_are_not_serialized_or_logged_and_digest_is_defensively_copied()
    {
        var material = ApiKeyCredential.Generate();
        var json = JsonSerializer.Serialize(material);
        var token = material.RevealOnce()!;
        Assert.DoesNotContain(token, json, StringComparison.Ordinal);
        Assert.DoesNotContain(token, material.ToString(), StringComparison.Ordinal);
        using var document = JsonDocument.Parse(json);
        Assert.Single(document.RootElement.EnumerateObject());
        var copy = material.CopyDigest();
        CryptographicOperations.ZeroMemory(copy);
        Assert.True(ApiKeyCredential.Verify(token, material.Id, material.CopyDigest()));
    }

    [Fact]
    public void Rejects_noncanonical_and_malformed_credentials()
    {
        var material = ApiKeyCredential.Generate();
        var token = material.RevealOnce()!;
        var malformed = new string?[] { null, "", token + " ", " " + token, token[..^1],
            token.Replace("v1", "v2", StringComparison.Ordinal), token.ToUpperInvariant(),
            token[..^1] + "g", token[..^1] + "A", token.Replace('.', ':'), "rystem_v1_" + new string('0',32) + "." + new string('a',64),
            new string('a',4096) };
        foreach (var input in malformed)
        {
            Assert.False(ApiKeyCredential.TryDigest(input, out var id, out var digest));
            Assert.Equal(Guid.Empty,id);
            Assert.Empty(digest);
            Assert.False(ApiKeyCredential.Verify(input,material.Id,material.CopyDigest()));
        }
    }

    [Fact]
    public void Grant_shape_is_bounded_explicit_and_duplicate_free()
    {
        var id = Guid.NewGuid();
        var sender = new SendGrant("email.send",GrantTarget.Sender,id);
        var group = new SendGrant("email.send",GrantTarget.Group,id);
        Assert.True(ApiKeyGrants.IsValid([sender,group]));
        Assert.False(ApiKeyGrants.IsValid(null));
        Assert.False(ApiKeyGrants.IsValid([]));
        Assert.False(ApiKeyGrants.IsValid([sender,sender]));
        Assert.False(ApiKeyGrants.IsValid([sender with { Action = "*" }]));
        Assert.False(ApiKeyGrants.IsValid([sender with { Action = "EMAIL.SEND" }]));
        Assert.False(ApiKeyGrants.IsValid([sender with { Target = (GrantTarget)99 }]));
        Assert.False(ApiKeyGrants.IsValid([sender with { TargetId = Guid.Empty }]));
        Assert.False(ApiKeyGrants.IsValid([null!]));
        var maximum = Enumerable.Range(0,ApiKeyGrants.Maximum)
            .Select(_ => new SendGrant("email.send",GrantTarget.Sender,Guid.NewGuid())).ToArray();
        Assert.True(ApiKeyGrants.IsValid(maximum));
        Assert.False(ApiKeyGrants.IsValid([..maximum,group]));
    }
}
