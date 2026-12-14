using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rystem.CommunicationServices.Applications.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class DatabaseSourcesTests
{
    [Fact]
    public async Task CapabilityPoolsAreDistinctAndMissingDoesNotFallback()
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["ConnectionStrings:Postgres"]="Host=localhost;Database=synthetic;Username=auth",
            ["ConnectionStrings:PostgresTenant"]="Host=localhost;Database=synthetic;Username=tenant"
        }).Build();
        await using var services=new ServiceCollection().AddSingleton<IConfiguration>(config)
            .AddSingleton(sp=>DatabaseSources.Create(sp,"Postgres")).BuildServiceProvider();
        await using var a=DatabaseSources.Create(services,"PostgresTenant");
        await using var b=DatabaseSources.Create(services,"PostgresTenant");
        Assert.NotSame(a,b);
        Assert.Throws<InvalidOperationException>(()=>DatabaseSources.Create(services,"PostgresApiKeyIngress"));
        await using var tenant=DatabaseSources.CreateTenant(services);
        Assert.True(tenant.IsDedicated);
    }

    [Fact]
    public async Task LegacyTenantFallbackRemainsExplicitlyNondedicated()
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["ConnectionStrings:Postgres"]="Host=localhost;Database=synthetic;Username=auth"
        }).Build();
        await using var services=new ServiceCollection().AddSingleton<IConfiguration>(config)
            .AddSingleton(sp=>DatabaseSources.Create(sp,"Postgres")).BuildServiceProvider();
        await using var tenant=DatabaseSources.CreateTenant(services);
        Assert.False(tenant.IsDedicated);
    }
}
