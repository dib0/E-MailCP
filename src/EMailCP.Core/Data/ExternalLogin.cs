namespace EMailCP.Core.Data;

/// <summary>
/// A sign-in at Google or Microsoft, used instead of a password. The tokens are encrypted like passwords, and never
/// shown in the portal or over MCP.
/// </summary>
public sealed class ExternalLogin
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public AppUser? User { get; set; }

    /// <summary>Key of the provider, for example google.</summary>
    public string Provider { get; set; } = "";

    /// <summary>True for calendars and contacts, false for mail. They are separate, so neither gets more than it needs.</summary>
    public bool IsForCalendars { get; set; }
    public string EmailAddress { get; set; } = "";
    public string RefreshTokenProtected { get; set; } = "";
    public string AccessTokenProtected { get; set; } = "";
    public DateTime AccessExpiresUtc { get; set; }
}
