using System.ComponentModel.DataAnnotations;
using System.Net;

namespace EMailCP.Web;

/// <summary>Deployment settings (configuration section "App", or environment variables such as App__PublicUrl).</summary>
public sealed class AppOptions
{
    public const string Section = "App";

    /// <summary>The address users and AI clients use, for example https://mail.example.com. No path.</summary>
    [Required] public string PublicUrl { get; set; } = "http://localhost:8080";

    /// <summary>Folder for the database and the encryption keys.</summary>
    [Required] public string DataPath { get; set; } = "data";

    /// <summary>Allows http:// on other hosts than localhost. Passwords and tokens then travel unencrypted.</summary>
    public bool AllowInsecureHttp { get; set; }

    /// <summary>Reverse proxies (IP address or CIDR, comma separated) whose X-Forwarded-For header is trusted.</summary>
    public string TrustedProxies { get; set; } = "";

    /// <summary>URL schemes of desktop AI clients that may receive a sign-in result, comma separated.</summary>
    public string AllowedRedirectSchemes { get; set; } = "cursor,vscode,vscode-insiders";

    [Range(1, 10_000)] public int LoginAttemptsPerMinute { get; set; } = 10;
    [Range(1, 10_000)] public int ClientRegistrationsPerHour { get; set; } = 30;

    public string KeyPath => Path.Combine(Path.GetFullPath(DataPath), "keys");
    public string DatabasePath => Path.Combine(Path.GetFullPath(DataPath), "emailcp.db");

    /// <summary>Validated public address without a trailing slash.</summary>
    public string Origin => new Uri(PublicUrl).GetLeftPart(UriPartial.Authority);

    /// <summary>Address of the MCP endpoint, which is also the OAuth resource (token audience).</summary>
    public string McpUrl => Origin + "/mcp";

    public bool IsHttps => new Uri(PublicUrl).Scheme == Uri.UriSchemeHttps;

    public IReadOnlyList<IPNetwork> ProxyNetworks => TrustedProxies
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(p => p.Contains('/', StringComparison.Ordinal)
            ? IPNetwork.Parse(p)
            : new IPNetwork(IPAddress.Parse(p), IPAddress.Parse(p).GetAddressBytes().Length * 8))
        .ToList();

    public static AppOptions Load(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = configuration.GetSection(Section).Get<AppOptions>() ?? new AppOptions();
        options.Validate();
        return options;
    }

    /// <summary>Refuses to start with a configuration that is wrong or silently unsafe.</summary>
    private void Validate()
    {
        Validator.ValidateObject(this, new ValidationContext(this), validateAllProperties: true);

        if (!Uri.TryCreate(PublicUrl, UriKind.Absolute, out var url)
            || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp)
            || url.AbsolutePath != "/" || url.Query.Length > 0 || url.Fragment.Length > 0 || url.UserInfo.Length > 0)
        {
            throw new InvalidOperationException(
                "App__PublicUrl must look like https://mail.example.com, without a path.");
        }

        if (url.Scheme == Uri.UriSchemeHttp && !url.IsLoopback && !AllowInsecureHttp)
        {
            throw new InvalidOperationException(
                "App__PublicUrl uses http://. Use https:// behind a reverse proxy, or set App__AllowInsecureHttp=true "
                + "if you accept that passwords and tokens can be intercepted.");
        }

        try
        {
            _ = ProxyNetworks;
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException(
                "App__TrustedProxies must contain IP addresses or CIDR ranges, separated by commas.", ex);
        }
    }
}
