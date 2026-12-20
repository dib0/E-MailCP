using EMailCP.Core.Data;

namespace EMailCP.Core.SignIn;

/// <summary>
/// Sign-in at mail providers (configuration section "SignIn"). Off until the administrator registers this server with
/// the provider and fills in the id and the secret.
/// </summary>
public sealed class ProviderSignInOptions
{
    public const string Section = "SignIn";
    public const string GoogleKey = "google";
    public const string MicrosoftKey = "microsoft";

    public ProviderOptions Google { get; set; } = new()
    {
        Name = "Google",
        AuthorizeUrl = "https://accounts.google.com/o/oauth2/v2/auth",
        TokenUrl = "https://oauth2.googleapis.com/token",
        MailScopes = "https://mail.google.com/",
        RequiredMailScope = "https://mail.google.com/",
        CalendarScopes = "https://www.googleapis.com/auth/calendar https://www.googleapis.com/auth/carddav",
        RequiredCalendarScope = "https://www.googleapis.com/auth/calendar",
        ImapHost = "imap.gmail.com",
        SmtpHost = "smtp.gmail.com",
        SmtpPort = 465,
        CalendarUrl = "https://apidata.googleusercontent.com/caldav/v2/{email}/user",
        ContactsUrl = "https://www.googleapis.com/.well-known/carddav",
    };

    /// <summary>Only mail: Microsoft has no CalDAV.</summary>
    public ProviderOptions Microsoft { get; set; } = new()
    {
        Name = "Microsoft",
        AuthorizeUrl = "https://login.microsoftonline.com/{tenant}/oauth2/v2.0/authorize",
        TokenUrl = "https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token",
        MailScopes = "https://outlook.office.com/IMAP.AccessAsUser.All https://outlook.office.com/SMTP.Send offline_access",
        RequiredMailScope = "IMAP.AccessAsUser.All",
        ImapHost = "outlook.office365.com",
        SmtpHost = "smtp.office365.com",
        PersonalSmtpHost = "smtp-mail.outlook.com",
        SmtpPort = 587,
        SmtpSecurity = ConnectionSecurity.StartTls,
    };

    /// <summary>The provider, or null when it is unknown or not configured.</summary>
    public ProviderOptions? Find(string? key) => key switch
    {
        GoogleKey when Google.IsConfigured => Google,
        MicrosoftKey when Microsoft.IsConfigured => Microsoft,
        _ => null,
    };

    public IEnumerable<(string Key, ProviderOptions Provider)> Configured(bool forCalendars) =>
        new[] { GoogleKey, MicrosoftKey }.Select(k => (k, Find(k)!))
            .Where(p => p.Item2 is not null && (!forCalendars || p.Item2.CalendarUrl.Length > 0));

    public static string NameOf(string key) => key == GoogleKey ? "Google" : "Microsoft";
}

/// <summary>Only the first three are meant to be configured. The rest is fixed by the provider.</summary>
public sealed class ProviderOptions
{
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";

    /// <summary>Microsoft only: common, consumers, organizations, or the id of one organization.</summary>
    public string Tenant { get; set; } = "common";

    public string Name { get; set; } = "";
    public string AuthorizeUrl { get; set; } = "";
    public string TokenUrl { get; set; } = "";
    public string MailScopes { get; set; } = "";
    public string RequiredMailScope { get; set; } = "";
    public string CalendarScopes { get; set; } = "";
    public string RequiredCalendarScope { get; set; } = "";
    public string ImapHost { get; set; } = "";
    public int ImapPort { get; set; } = 993;
    public ConnectionSecurity ImapSecurity { get; set; } = ConnectionSecurity.Tls;
    public string SmtpHost { get; set; } = "";

    /// <summary>For accounts of persons, when those have another server than organizations.</summary>
    public string PersonalSmtpHost { get; set; } = "";
    public int SmtpPort { get; set; }
    public ConnectionSecurity SmtpSecurity { get; set; } = ConnectionSecurity.Tls;
    public string CalendarUrl { get; set; } = "";
    public string ContactsUrl { get; set; } = "";

    public bool IsConfigured => ClientId.Length > 0 && ClientSecret.Length > 0;

    /// <summary>Both or neither.</summary>
    public bool IsComplete => ClientId.Length > 0 == ClientSecret.Length > 0;

    internal string WithTenant(string url) => url.Replace("{tenant}", Uri.EscapeDataString(Tenant), StringComparison.Ordinal);
}
