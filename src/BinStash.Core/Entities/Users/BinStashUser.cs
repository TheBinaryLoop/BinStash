using Microsoft.AspNetCore.Identity;

namespace BinStash.Core.Entities;

public class BinStashUser : IdentityUser<Guid>
{
    public string FirstName { get; set; } = null!;
    public string? MiddleName { get; set; }
    public string LastName { get; set; } = null!;
    public bool OnboardingCompleted { get; set; }
    public UserStatus Status { get; set; } = UserStatus.Active;
    
}

public enum UserStatus
{
    Active,

    /// <summary>
    /// Offboarded by an instance admin: no sign-in of any kind, and existing sessions, refresh
    /// tokens and API keys stop working. Reversible.
    /// </summary>
    Disabled,

    /// <summary>
    /// Personal data erased. The row is kept so that audit entries, invitations and tenants that
    /// reference the id stay valid, but it can never sign in or be re-enabled.
    /// </summary>
    Anonymized
}