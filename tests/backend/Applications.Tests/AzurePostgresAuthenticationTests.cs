using Azure.Core;
using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class AzurePostgresAuthenticationTests
{
    private const string Connection="Host=synthetic.postgres.database.azure.com;Database=rystem;Username=synthetic;Search Path=rystem;SSL Mode=VerifyFull";

    [Fact]
    public void StrictConnectionSettings()
    {
        Assert.Equal("synthetic",AzurePostgresAuthentication.ValidateConnection(Connection).Username);
        foreach(var invalid in new[]{Connection.Replace("VerifyFull","Require"),Connection+";Password=secret",
            Connection+";Trust Server Certificate=true",Connection+";Passfile=/tmp/secret",
            Connection.Replace("synthetic.postgres.database.azure.com","localhost"),
            Connection+";Include Error Detail=true",Connection.Replace(";Search Path=rystem","")})
        {
            var failure=Assert.Throws<InvalidOperationException>(()=>AzurePostgresAuthentication.ValidateConnection(invalid));
            Assert.DoesNotContain("secret",failure.Message);
        }
    }

    [Fact]
    public void IdentitiesMustBeDistinctAndExplicit()
    {
        var values=new Dictionary<string,string?>
        {
            ["ConnectionStrings:Postgres"]=Connection,
            ["ConnectionStrings:PostgresTenant"]=Connection,
            ["DatabaseAuthentication:ManagedIdentityClientIds:Postgres"]="11111111-1111-4111-8111-111111111111",
            ["DatabaseAuthentication:ManagedIdentityClientIds:PostgresTenant"]="22222222-2222-4222-8222-222222222222"
        };
        var config=new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        Assert.NotEqual(AzurePostgresAuthentication.IdentityFor(config,"Postgres"),AzurePostgresAuthentication.IdentityFor(config,"PostgresTenant"));
        Assert.Throws<InvalidOperationException>(()=>AzurePostgresAuthentication.IdentityFor(config,"PostgresDnsWorker"));
        config["DatabaseAuthentication:ManagedIdentityClientIds:PostgresTenant"]=values["DatabaseAuthentication:ManagedIdentityClientIds:Postgres"];
        Assert.Throws<InvalidOperationException>(()=>AzurePostgresAuthentication.IdentityFor(config,"Postgres"));
    }

    [Fact]
    public async Task TokenAcquisitionUsesDatabaseAudienceAndRejectsExpiry()
    {
        var credential=new Stub();
        Assert.Equal("synthetic-token",await AzurePostgresAuthentication.ReadTokenAsync(credential,default));
        Assert.Equal("https://ossrdbms-aad.database.windows.net/.default",credential.Scope);
        credential.Expired=true;
        var failure=await Assert.ThrowsAsync<InvalidOperationException>(async()=>{await AzurePostgresAuthentication.ReadTokenAsync(credential,default);});
        Assert.DoesNotContain("synthetic-token",failure.Message);
    }

    private sealed class Stub:TokenCredential
    {
        public string? Scope {get;private set;}
        public bool Expired {get;set;}
        public override AccessToken GetToken(TokenRequestContext requestContext,CancellationToken cancellationToken)
        {
            Scope=Assert.Single(requestContext.Scopes);
            return new("synthetic-token",DateTimeOffset.UtcNow.AddMinutes(Expired?-1:10));
        }
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext,CancellationToken cancellationToken)
            =>ValueTask.FromResult(GetToken(requestContext,cancellationToken));
    }
}
