using System.ComponentModel.DataAnnotations;

namespace EMailCP.Core.Dav;

/// <summary>Server wide safety limits for calendars (configuration section "Calendar").</summary>
public sealed class DavOptions
{
    public const string Section = "Calendar";

    [Range(1, 600)] public int TimeoutSeconds { get; set; } = 30;
    [Range(1024, 200 * 1024 * 1024)] public int MaxResponseBytes { get; set; } = 20 * 1024 * 1024;

    /// <summary>Longest period for one question.</summary>
    [Range(1, 3660)] public int MaxRangeDays { get; set; } = 366;

    /// <summary>Most events in one answer. A repeating event counts once for every time it takes place.</summary>
    [Range(1, 5000)] public int MaxEvents { get; set; } = 500;

    /// <summary>Most contacts that are searched in one address book.</summary>
    [Range(1, 100_000)] public int MaxContacts { get; set; } = 5000;

    /// <summary>For each calendar account.</summary>
    [Range(1, 10_000)] public int MaxChangesPerHour { get; set; } = 60;

    /// <summary>A change that may send mail is refused after this many changes in an hour.</summary>
    [Range(1, 10_000)] public int MaxInvitationsPerHour { get; set; } = 20;

    /// <summary>For each event that an AI client adds or changes.</summary>
    [Range(1, 1000)] public int MaxParticipants { get; set; } = 20;
}
