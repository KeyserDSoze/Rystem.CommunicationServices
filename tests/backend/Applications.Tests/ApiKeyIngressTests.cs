using System.Net;
using Microsoft.AspNetCore.Http;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class ApiKeyIngressTests
{
    [Fact]
    public void Normalizes_mapped_IP_and_groups_IPv6_prefix()
    {
        Assert.Equal(ApiKeyIngressSource.Bucket(IPAddress.Parse("192.0.2.1")),
            ApiKeyIngressSource.Bucket(IPAddress.Parse("::ffff:192.0.2.1")));
        Assert.Equal(ApiKeyIngressSource.Bucket(IPAddress.Parse("2001:db8:1:2::1")),
            ApiKeyIngressSource.Bucket(IPAddress.Parse("2001:db8:1:2:ffff::2")));
        Assert.Equal(4096,ApiKeyIngressSource.Bucket(null));
        Assert.InRange(ApiKeyIngressSource.Bucket(IPAddress.IPv6Loopback),0,4095);
    }

    [Fact]
    public async Task Requires_https_and_admission_before_bearer_authentication()
    {
        var material = ApiKeyCredential.Generate();
        var secret = material.RevealOnce()!;
        var admission = new Admission();
        var lookup = new Lookup(material);
        var ingress = new ApiKeyIngress(admission,new ApiKeyAuthenticationService(lookup));
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
        http.Request.Headers.Authorization = "Bearer "+secret;
        Assert.Equal(ApiKeyIngressStatus.InsecureTransport,(await ingress.AuthenticateAsync(http,CancellationToken.None)).Status);
        Assert.Empty(admission.Buckets);
        Assert.Empty(lookup.Ids);
        http.Request.Scheme="https";
        http.Request.Headers["X-Forwarded-For"]="203.0.113.5";
        admission.Allowed=false;
        Assert.Equal(ApiKeyIngressStatus.Throttled,(await ingress.AuthenticateAsync(http,CancellationToken.None)).Status);
        Assert.Equal("60",http.Response.Headers.RetryAfter.ToString());
        Assert.Empty(lookup.Ids);
        admission.Allowed=true;
        var result = await ingress.AuthenticateAsync(http,CancellationToken.None);
        Assert.Equal(ApiKeyIngressStatus.Authenticated,result.Status);
        Assert.Equal(material.Id,result.Identity!.KeyId);
        Assert.Equal("no-store",http.Response.Headers.CacheControl.ToString());
        Assert.All(admission.Buckets,b=>Assert.Equal(ApiKeyIngressSource.Bucket(http.Connection.RemoteIpAddress),b));
    }

    [Fact]
    public async Task Malformed_or_multiple_headers_consume_admission_without_accepting_credentials()
    {
        var material = ApiKeyCredential.Generate();
        var secret = material.RevealOnce()!;
        var admission = new Admission();
        var lookup = new Lookup(material);
        var ingress = new ApiKeyIngress(admission,new ApiKeyAuthenticationService(lookup));
        var http = new DefaultHttpContext();
        http.Request.Scheme="https";
        foreach (var header in new[] {"Bearer  "+secret,"Basic "+secret,"Bearer "+secret+" ","Bearer "+secret+",Bearer "+secret})
        {
            http.Request.Headers.Authorization=header;
            Assert.Equal(ApiKeyIngressStatus.Invalid,(await ingress.AuthenticateAsync(http,CancellationToken.None)).Status);
        }
        http.Request.Headers.Authorization=new Microsoft.Extensions.Primitives.StringValues(new[] {"Bearer "+secret,"Bearer "+secret});
        Assert.Equal(ApiKeyIngressStatus.Invalid,(await ingress.AuthenticateAsync(http,CancellationToken.None)).Status);
        http.Request.Headers.Remove("Authorization");
        Assert.Equal(ApiKeyIngressStatus.Invalid,(await ingress.AuthenticateAsync(http,CancellationToken.None)).Status);
        Assert.Equal(6,admission.Buckets.Count);
        Assert.All(admission.Buckets,b=>Assert.Equal(4096,b));
        Assert.Equal(6,lookup.Ids.Count);
        Assert.All(lookup.Ids,id=>Assert.Equal(Guid.Empty,id));
    }

    [Fact]
    public async Task Trusted_proxy_requires_single_address_and_ignores_untrusted_forwarding()
    {
        var material=ApiKeyCredential.Generate();
        var secret=material.RevealOnce()!;
        var admission=new Admission();
        var lookup=new Lookup(material);
        var ingress=new ApiKeyIngress(admission,new ApiKeyAuthenticationService(lookup),new TrustedPublicProxy("192.0.2.10"));
        var http=new DefaultHttpContext();
        http.Request.Scheme="https";
        http.Request.Host=new HostString("example.test");
        http.Connection.RemoteIpAddress=IPAddress.Parse("::ffff:192.0.2.10");
        http.Request.Headers.Authorization="Bearer "+secret;
        foreach(var value in new[]{"","203.0.113.5, 192.0.2.1","203.0.113.5:80"," 203.0.113.5",
            "127.1","fe80::1%2","0.0.0.0","::ffff:203.0.113.5"})
        {
            http.Request.Headers["X-Forwarded-For"]=value;
            Assert.Equal(ApiKeyIngressStatus.InvalidProxy,(await ingress.AuthenticateAsync(http,CancellationToken.None)).Status);
        }
        http.Request.Headers["X-Forwarded-For"]=new Microsoft.Extensions.Primitives.StringValues(new[]{"203.0.113.5","203.0.113.6"});
        Assert.Equal(ApiKeyIngressStatus.InvalidProxy,(await ingress.AuthenticateAsync(http,CancellationToken.None)).Status);
        Assert.Empty(admission.Buckets);
        Assert.Empty(lookup.Ids);
        http.Request.Headers["X-Forwarded-For"]="203.0.113.5";
        http.Request.Headers["X-Forwarded-Proto"]="http";
        Assert.Equal(ApiKeyIngressStatus.Authenticated,(await ingress.AuthenticateAsync(http,CancellationToken.None)).Status);
        Assert.Equal(ApiKeyIngressSource.Bucket(IPAddress.Parse("203.0.113.5")),Assert.Single(admission.Buckets));
        Assert.Equal("https",http.Request.Scheme);
        Assert.Equal("example.test",http.Request.Host.Value);
        Assert.Equal(IPAddress.Parse("::ffff:192.0.2.10"),http.Connection.RemoteIpAddress);
        http.Connection.RemoteIpAddress=IPAddress.Parse("192.0.2.11");
        Assert.Equal(ApiKeyIngressStatus.Authenticated,(await ingress.AuthenticateAsync(http,CancellationToken.None)).Status);
        Assert.Equal(ApiKeyIngressSource.Bucket(http.Connection.RemoteIpAddress),admission.Buckets.Last());
        http.Request.Scheme="http";
        http.Request.Headers["X-Forwarded-Proto"]="https";
        Assert.Equal(ApiKeyIngressStatus.InsecureTransport,(await ingress.AuthenticateAsync(http,CancellationToken.None)).Status);
        Assert.Equal(2,admission.Buckets.Count);
        foreach(var invalid in new[]{"","*","192.0.2.0/24","127.1","0.0.0.0","::","::ffff:192.0.2.10"})
            Assert.Throws<InvalidOperationException>(()=>new TrustedPublicProxy(invalid));
    }

    private sealed class Admission : IApiKeyIngressStore
    {
        public bool Allowed { get; set; } = true;
        public List<int> Buckets { get; } = [];
        public Task<bool> ReserveAsync(int bucket,CancellationToken ct)
        {
            Buckets.Add(bucket);
            return Task.FromResult(Allowed);
        }
    }

    private sealed class Lookup(NewApiKey material) : IApiKeyAuthenticationStore
    {
        public List<Guid> Ids { get; } = [];
        public Task<ApiKeyAuthenticationLookup> LookupAsync(Guid id,CancellationToken ct)
        {
            Ids.Add(id);
            return Task.FromResult(id==material.Id
                ? new ApiKeyAuthenticationLookup(ApiKeyAuthenticationStatus.Success,new(Guid.NewGuid(),id,DateTimeOffset.UtcNow.AddDays(1)),material.CopyDigest())
                : new ApiKeyAuthenticationLookup(ApiKeyAuthenticationStatus.Invalid));
        }
        public Task<bool> IsCurrentAsync(AuthenticatedApiKey identity,CancellationToken ct) => Task.FromResult(true);
    }
}
