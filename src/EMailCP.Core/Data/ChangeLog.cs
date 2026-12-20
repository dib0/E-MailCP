namespace EMailCP.Core.Data;

/// <summary>Audit record for each change an AI client tries to make, other than sending mail.</summary>
public sealed class ChangeLog
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    public AppUser? User { get; set; }

    /// <summary>The account the change belongs to. No foreign key: the record must outlive the account.</summary>
    public Guid AccountId { get; set; }
    public string ClientName { get; set; } = "";

    /// <summary>For example "Event created".</summary>
    public string Action { get; set; } = "";

    /// <summary>Where, for example the name of the calendar.</summary>
    public string Target { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public bool Succeeded { get; set; }
    public string? Error { get; set; }
}
