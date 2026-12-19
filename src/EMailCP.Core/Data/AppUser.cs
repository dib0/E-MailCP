using Microsoft.AspNetCore.Identity;

namespace EMailCP.Core.Data;

/// <summary>A portal user. Created from the command line only; there is no self-registration.</summary>
public sealed class AppUser : IdentityUser<Guid>
{
    /// <summary>Disabled users cannot sign in, and their OAuth tokens stop working at once.</summary>
    public bool IsDisabled { get; set; }

    public DateTime CreatedUtc { get; set; }

    /// <summary>Last accepted TOTP time step. Codes at or before this step are refused (replay protection).</summary>
    public long LastTotpStep { get; set; }
}
