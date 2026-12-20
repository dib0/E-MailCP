using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Sockets;
using EMailCP.Core.Data;
using NodaTime;

namespace EMailCP.Core.Dav;

/// <summary>What the user can fill in for a calendar account. Validated by the portal and again by the service.</summary>
public sealed class DavAccountInput : IValidatableObject
{
    [Required, StringLength(100)]
    [Display(Name = "Name")]
    public string DisplayName { get; set; } = "";

    [Required, StringLength(1000)]
    [Display(Name = "Server address")]
    public string ServerUrl { get; set; } = "";

    [StringLength(1000)]
    [Display(Name = "Contacts address")]
    public string? ContactsUrl { get; set; }

    [Required, StringLength(254)]
    [Display(Name = "User name")]
    public string Username { get; set; } = "";

    /// <summary>Empty when editing means: keep the stored password.</summary>
    [StringLength(1024), DataType(DataType.Password)]
    [Display(Name = "Password")]
    public string? Password { get; set; }

    [Required, StringLength(100)]
    [Display(Name = "Time zone")]
    public string TimeZone { get; set; } = "UTC";

    [Display(Name = "Allow AI clients to invite people and to answer invitations")]
    public bool InvitationsEnabled { get; set; }

    [StringLength(254)]
    [Display(Name = "Your e-mail address in invitations")]
    public string? EmailAddress { get; set; }

    [Display(Name = "Account is active")]
    public bool IsEnabled { get; set; } = true;

    /// <summary>The provider where the user signed in. Only shown, never stored.</summary>
    public string? SignedInWith { get; set; }

    /// <summary>What AI clients may do with each calendar. Only used when editing.</summary>
    public List<CollectionInput> Collections { get; set; } = [];

    public static IReadOnlyList<string> TimeZones { get; } = DateTimeZoneProviders.Tzdb.Ids
        .Where(id => id == "UTC" || (id.Contains('/', StringComparison.Ordinal) && !id.StartsWith("Etc/", StringComparison.Ordinal)))
        .Order(StringComparer.Ordinal).ToList();

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Problem(ServerUrl) is { } problem)
        {
            yield return new ValidationResult(problem, [nameof(ServerUrl)]);
        }

        if (!string.IsNullOrWhiteSpace(ContactsUrl) && Problem(ContactsUrl) is { } contactsProblem)
        {
            yield return new ValidationResult(contactsProblem, [nameof(ContactsUrl)]);
        }

        if (DateTimeZoneProviders.Tzdb.GetZoneOrNull(TimeZone) is null)
        {
            yield return new ValidationResult("Choose a time zone from the list.", [nameof(TimeZone)]);
        }

        var hasAddress = !string.IsNullOrWhiteSpace(EmailAddress);
        if (InvitationsEnabled ? !CalendarPeople.IsAddress(EmailAddress?.Trim()) : hasAddress && !CalendarPeople.IsAddress(EmailAddress!.Trim()))
        {
            yield return new ValidationResult("Enter the e-mail address on which you are invited.", [nameof(EmailAddress)]);
        }

        if (Username.Contains(':', StringComparison.Ordinal))
        {
            yield return new ValidationResult("A user name cannot contain a colon.", [nameof(Username)]);
        }
    }

    private static string? Problem(string address) =>
        !TryParseServer(address, out var server) ? "Enter an address that starts with https://, without a user name or question mark."
        : server.Scheme == Uri.UriSchemeHttp && !IsLocal(server) ? "Use https://. Only servers on the local network may use http://."
        : null;

    internal static bool TryParseServer(string? value, out Uri server) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out server!)
        && (server.Scheme == Uri.UriSchemeHttps || server.Scheme == Uri.UriSchemeHttp)
        && server.Query.Length == 0 && server.Fragment.Length == 0 && server.UserInfo.Length == 0;

    /// <summary>Addresses that only exist on a local network, including the short names of Docker containers.</summary>
    private static bool IsLocal(Uri uri)
    {
        if (!IPAddress.TryParse(uri.DnsSafeHost, out var ip))
        {
            return !uri.Host.Contains('.', StringComparison.Ordinal)
                || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase);
        }

        var b = ip.GetAddressBytes();
        return IPAddress.IsLoopback(ip) || (ip.AddressFamily == AddressFamily.InterNetwork
            ? b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and < 32) || (b[0] == 192 && b[1] == 168)
            : ip.IsIPv6UniqueLocal);
    }

    public static DavAccountInput From(DavAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return new DavAccountInput
        {
            DisplayName = account.DisplayName,
            ServerUrl = account.ServerUrl,
            ContactsUrl = account.ContactsUrl,
            Username = account.Username,
            TimeZone = account.TimeZone,
            SignedInWith = account.Login?.Provider,
            InvitationsEnabled = account.InvitationsEnabled,
            EmailAddress = account.EmailAddress,
            IsEnabled = account.IsEnabled,
            Collections = account.Collections.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(c => new CollectionInput
                {
                    Id = c.Id,
                    Name = c.Name,
                    IsContacts = c.HasContacts,
                    ReadEnabled = c.ReadEnabled,
                    WriteEnabled = c.WriteEnabled,
                }).ToList(),
        };
    }
}

public sealed class CollectionInput
{
    public Guid Id { get; set; }

    /// <summary>Only shown, never stored.</summary>
    public string? Name { get; set; }
    public bool IsContacts { get; set; }
    public bool ReadEnabled { get; set; }
    public bool WriteEnabled { get; set; }
}
