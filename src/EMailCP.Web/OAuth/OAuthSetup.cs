using System.Security.Cryptography;
using EMailCP.Core.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace EMailCP.Web.OAuth;

/// <summary>Something a client only gets when the user ticks its box on the permission page.</summary>
/// <param name="Field">Name of the box in the form.</param>
/// <param name="Includes">Another permission that is useless to leave out.</param>
public sealed record OptionalScope(string Name, string Field, string Label, string Badge, string? Includes = null);

/// <summary>The OAuth 2.1 authorization server (OpenIddict) and the protection of the MCP endpoint.</summary>
public static class OAuthSetup
{
    public const string ReadScope = "mail.read";
    public const string SendScope = "mail.send";
    public const string DraftScope = "mail.draft";
    public const string CalendarReadScope = "calendar.read";
    public const string CalendarWriteScope = "calendar.write";
    public const string ContactsScope = "contacts.read";
    public const string McpPolicy = "mcp";

    public static IReadOnlyList<OptionalScope> Optional { get; } =
    [
        new(DraftScope, "allow_draft", "Also allow saving drafts, in accounts where I turned drafts on", "Save drafts"),
        new(SendScope, "allow_send", "Also allow sending mail, from accounts where I turned sending on", "Send mail"),
        new(CalendarReadScope, "allow_calendar", "Also allow reading the calendars that I share with AI clients", "Read calendars"),
        new(CalendarWriteScope, "allow_calendar_write", "Also allow changing calendars, where I turned changing on",
            "Change calendars", CalendarReadScope),
        new(ContactsScope, "allow_contacts", "Also allow reading the address books that I share with AI clients", "Read contacts"),
    ];

    public static IReadOnlyList<string> AllScopes { get; } = [ReadScope, .. Optional.Select(o => o.Name)];

    public static IServiceCollection AddOAuthServer(this IServiceCollection services, AppOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        services.AddScoped<ClientRegistration>();
        services.AddOpenIddict()
            .AddServer(o =>
            {
                o.SetIssuer(new Uri(options.Origin));
                o.SetAuthorizationEndpointUris("connect/authorize")
                    .SetTokenEndpointUris("connect/token")
                    .SetRevocationEndpointUris("connect/revoke");

                // Only the code flow with PKCE. Refresh tokens are single use (OpenIddict's default).
                o.AllowAuthorizationCodeFlow().RequireProofKeyForCodeExchange().AllowRefreshTokenFlow();

                // The "plain" method shows the secret in the browser address, which defeats the purpose of PKCE.
                o.Configure(c => c.CodeChallengeMethods.Remove(CodeChallengeMethods.Plain));
                o.SetAccessTokenLifetime(TimeSpan.FromHours(1)).SetRefreshTokenLifetime(TimeSpan.FromDays(30));
                o.RegisterScopes([.. AllScopes, Scopes.OfflineAccess]);

                // The user decides at the permission page. Without this, clients that registered before a new kind of
                // access existed could never ask for it.
                o.IgnoreScopePermissions();

                // Clients differ in how they write the resource (RFC 8707). All of these mean this one server, and
                // the consent page always issues tokens for the canonical MCP address.
                o.RegisterResources(options.McpUrl, options.McpUrl + "/", options.Origin, options.Origin + "/");
                o.IgnoreResourcePermissions();

                o.AddSigningKey(LoadKey(options.KeyPath, "oauth-signing.pem"));
                o.AddEncryptionKey(LoadKey(options.KeyPath, "oauth-encryption.pem"));

                // Advertise dynamic registration, and that public clients (no secret) are welcome.
                o.AddEventHandler<HandleConfigurationRequestContext>(b => b.UseInlineHandler(context =>
                {
                    context.Metadata["registration_endpoint"] = options.Origin + ClientRegistration.Path;
                    context.TokenEndpointAuthenticationMethods.Add(ClientRegistration.NoSecret);
                    return default;
                }));

                // TLS ends at the reverse proxy. AppOptions already refuses a public http:// address.
                o.UseAspNetCore().EnableAuthorizationEndpointPassthrough().DisableTransportSecurityRequirement();
            })
            .AddValidation(o =>
            {
                o.UseLocalServer();
                o.UseAspNetCore();
                o.AddAudiences(options.McpUrl);

                // Looks tokens up in the database on every call, so revoking access works immediately.
                o.EnableAuthorizationEntryValidation();
                o.EnableTokenEntryValidation();
            });

        services.AddAuthentication().AddMcp(o =>
        {
            // This scheme answers 401 with the metadata address that MCP clients need; OpenIddict checks the token.
            o.ForwardAuthenticate = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
            o.ResourceMetadata = new ProtectedResourceMetadata
            {
                Resource = options.McpUrl,
                ResourceName = "E-MailCP",

                // With the slash: clients compare this with the issuer, character by character (RFC 8414).
                AuthorizationServers = { options.Origin + "/" },
                ScopesSupported = [.. AllScopes],
                BearerMethodsSupported = ["header"],
            };
        });

        services.AddScoped<IAuthorizationHandler, ActiveUserHandler>();
        services.AddAuthorizationBuilder().AddPolicy(McpPolicy, p => p
            .AddAuthenticationSchemes(McpAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser()
            .AddRequirements(new ActiveUserRequirement()));
        return services;
    }

    /// <summary>Loads an RSA key, or creates it at the first start. Losing it only means clients must sign in again.</summary>
    internal static RsaSecurityKey LoadKey(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        var rsa = RSA.Create(3072);
        if (File.Exists(path))
        {
            rsa.ImportFromPem(File.ReadAllText(path));
        }
        else
        {
            // Write to a temporary file first, so a crash cannot leave half a key behind.
            var temporary = path + ".tmp";
            var stream = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                stream.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var writer = new StreamWriter(temporary, stream))
            {
                writer.Write(rsa.ExportPkcs8PrivateKeyPem());
            }

            File.Move(temporary, path);
        }

        return new RsaSecurityKey(rsa);
    }
}

/// <summary>The token must allow reading, and its user must still exist and not be disabled.</summary>
public sealed class ActiveUserRequirement : IAuthorizationRequirement;

public sealed class ActiveUserHandler(AppDbContext db) : AuthorizationHandler<ActiveUserRequirement>
{
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context, ActiveUserRequirement requirement)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.User.HasScope(OAuthSetup.ReadScope)
            && Guid.TryParse(context.User.GetClaim(Claims.Subject), out var id)
            && await db.Users.FindAsync(id) is { IsDisabled: false })
        {
            context.Succeed(requirement);
        }
    }
}
