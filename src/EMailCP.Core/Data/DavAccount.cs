namespace EMailCP.Core.Data;

/// <summary>A calendar server (CalDAV) that belongs to one user. Its content is never stored here.</summary>
public sealed class DavAccount
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public AppUser? User { get; set; }

    public string DisplayName { get; set; } = "";
    public string ServerUrl { get; set; } = "";

    /// <summary>Only for providers that keep contacts at another address (CardDAV). It gets the same password.</summary>
    public string? ContactsUrl { get; set; }
    public string Username { get; set; } = "";

    /// <summary>Encrypted with the data protection keys; never shown in the portal or over MCP.</summary>
    public string PasswordProtected { get; set; } = "";

    /// <summary>Set when the user signed in at the provider. There is no password then, and the servers are fixed.</summary>
    public Guid? LoginId { get; set; }
    public ExternalLogin? Login { get; set; }

    /// <summary>IANA name, for example Europe/Amsterdam. Used when a time comes without a zone.</summary>
    public string TimeZone { get; set; } = "UTC";

    /// <summary>
    /// Off by default. Lets AI clients invite people and answer invitations, after which the calendar server may send
    /// mail to them. Also needs permission to send mail.
    /// </summary>
    public bool InvitationsEnabled { get; set; }

    /// <summary>The address that stands for the user in the list of participants.</summary>
    public string EmailAddress { get; set; } = "";

    /// <summary>When false the account is invisible to AI clients.</summary>
    public bool IsEnabled { get; set; } = true;

    public List<DavCollection> Collections { get; } = [];
}

/// <summary>One calendar or address book of an account, with what the user allows AI clients to do with it.</summary>
public sealed class DavCollection
{
    public Guid Id { get; set; }
    public Guid DavAccountId { get; set; }
    public DavAccount? Account { get; set; }

    /// <summary>Absolute address, always with a slash at the end.</summary>
    public string Url { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>What the server accepts in it.</summary>
    public bool HasEvents { get; set; } = true;
    public bool HasTasks { get; set; }

    /// <summary>It is an address book. Those can only be read.</summary>
    public bool HasContacts { get; set; }

    public bool ReadEnabled { get; set; }

    /// <summary>Off by default. Also needs <see cref="ReadEnabled"/>, and permission for the AI client.</summary>
    public bool WriteEnabled { get; set; }
}
