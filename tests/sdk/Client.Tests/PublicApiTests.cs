using System.Xml.Linq;
using PublicApiGenerator;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

public sealed class PublicApiTests
{
    /// <summary>A change of the public surface is approved by copying the received file over PublicApi.approved.txt.</summary>
    [Fact]
    public void The_public_surface_is_the_approved_one()
    {
        var received = typeof(RystemEmailClient).Assembly.GeneratePublicApi(new ApiGeneratorOptions
        {
            IncludeAssemblyAttributes = false
        }).ReplaceLineEndings("\n").TrimEnd() + "\n";
        var folder = AppContext.BaseDirectory;
        var approved = File.ReadAllText(Path.Combine(folder, "PublicApi.approved.txt")).ReplaceLineEndings("\n");
        var target = Path.Combine(folder, "PublicApi.received.txt");
        if (received != approved) File.WriteAllText(target, received);
        Assert.True(received == approved, $"The public surface changed. Review {target} and, if intended, copy it over " +
            "tests/sdk/Client.Tests/PublicApi.approved.txt.");
    }

    [Fact]
    public void The_library_depends_on_no_server_project()
    {
        var project = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "LibraryProject.xml"));
        Assert.Empty(project.Descendants("ProjectReference"));
        Assert.Equal(["Microsoft.Extensions.Http"], project.Descendants("PackageReference")
            .Select(x => x.Attribute("Include")!.Value));
        Assert.DoesNotContain(typeof(RystemEmailClient).Assembly.GetReferencedAssemblies(), x =>
            x.Name is "Domains" or "Business" or "Infrastructures" or "Applications" or "MailHost" ||
            x.Name!.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal));
    }
}
