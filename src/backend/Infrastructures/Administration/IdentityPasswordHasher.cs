using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

public sealed class IdentityPasswordHasher : IAdministratorPasswordHasher
{
    private static readonly object User = new();
    private readonly PasswordHasher<object> hasher = new(Options.Create(new PasswordHasherOptions
    {
        CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV3,
        IterationCount = 210_000
    }));

    public string Hash(string password) => hasher.HashPassword(User, password);

    public bool Verify(string hash, string password)
    {
        if (string.IsNullOrEmpty(hash) || string.IsNullOrEmpty(password) || password.Length > 128)
            return false;
        try
        {
            return hasher.VerifyHashedPassword(User, hash, password) != PasswordVerificationResult.Failed;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
