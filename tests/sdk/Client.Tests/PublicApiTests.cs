using System.Text.RegularExpressions;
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

    private static string Output(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, file));

    [Fact]
    public void Every_error_code_has_its_number_written_so_that_a_new_one_moves_none()
    {
        var body = Regex.Match(Output("LibraryErrors.cs.txt"), @"public enum RystemErrorCode\s*\{(.*?)\n\}",
            RegexOptions.Singleline).Groups[1].Value;
        var members = body.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0 && !x.StartsWith('/')).ToArray();
        Assert.All(members, x => Assert.Matches(@"^\w+ = \d+,?$", x));
        // No number twice and none left out: a new code takes the next one, wherever it is written.
        Assert.Equal(Enumerable.Range(0, members.Length), Enum.GetValues<RystemErrorCode>().Select(x => (int)x));
    }

    [Theory]
    [InlineData(nameof(RystemApiException))]
    [InlineData(nameof(RystemOperationCanceledException))]
    public void What_is_said_of_doubt_is_said_of_one_call_only(string type)
    {
        var text = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Rystem.CommunicationServices.Client.xml"))
            .Descendants("member").Single(x => x.Attribute("name")!.Value ==
                $"P:Rystem.CommunicationServices.Client.{type}.MayHaveBeenAccepted").Value;
        Assert.Contains("this call", text, StringComparison.Ordinal);
        Assert.Contains("earlier call", text, StringComparison.Ordinal);
        Assert.DoesNotContain("has not been accepted", text, StringComparison.Ordinal);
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
