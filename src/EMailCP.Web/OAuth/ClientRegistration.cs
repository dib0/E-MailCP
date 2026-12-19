using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace EMailCP.Web.OAuth;

/// <summary>
/// Dynamic client registration (RFC 7591), which lets AI clients introduce themselves. Registering gives no access
/// at all: that only happens when a signed-in user approves the client on the consent page.
/// </summary>
public sealed class ClientRegistration(
    IOpenIddictApplicationManager applications,
    IOpenIddictAuthorizationManager authorizations,
    AppOptions options,
    TimeProvider time)
{
    public const string Path = "/connect/register";
    public const string NoSecret = "none";
    private const string CreatedProperty = "registered_at";
    private const int MaxRedirects = 10;
    private const int MaxNameLength = 80;
    private static readonly TimeSpan UnusedLifetime = TimeSpan.FromDays(1);

    public sealed record Request
    {
        [JsonPropertyName("client_name")] public string? Name { get; init; }
        [JsonPropertyName("redirect_uris")] public IReadOnlyList<string?>? RedirectUris { get; init; }
        [JsonPropertyName("token_endpoint_auth_method")] public string? AuthMethod { get; init; }
    }

    public sealed record Response
    {
        [JsonPropertyName("client_id")] public required string ClientId { get; init; }

        [JsonPropertyName("client_secret"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ClientSecret { get; init; }

        [JsonPropertyName("client_secret_expires_at"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? SecretExpiresAt { get; init; }

        [JsonPropertyName("client_id_issued_at")] public required long IssuedAt { get; init; }
        [JsonPropertyName("client_name")] public required string Name { get; init; }
        [JsonPropertyName("redirect_uris")] public required IReadOnlyList<string> RedirectUris { get; init; }
        [JsonPropertyName("token_endpoint_auth_method")] public required string AuthMethod { get; init; }
        [JsonPropertyName("grant_types")] public required IReadOnlyList<string> GrantTypes { get; init; }
        [JsonPropertyName("response_types")] public required IReadOnlyList<string> ResponseTypes { get; init; }
        [JsonPropertyName("scope")] public required string Scope { get; init; }
    }

    public sealed record Failure(
        [property: JsonPropertyName("error")] string Error,
        [property: JsonPropertyName("error_description")] string Description);

    public async Task<(Response? Response, Failure? Failure)> RegisterAsync(Request? request, CancellationToken ct)
    {
        var redirects = request?.RedirectUris ?? [];
        if (redirects.Count is 0 or > MaxRedirects)
        {
            return (null, new Failure("invalid_redirect_uri", $"Give between 1 and {MaxRedirects} redirect URIs."));
        }

        var uris = new HashSet<Uri>();
        foreach (var redirect in redirects)
        {
            if (!IsAllowedRedirect(redirect, out var uri))
            {
                return (null, new Failure("invalid_redirect_uri",
                    "Redirect URIs must use https, http on localhost, or an allowed application scheme."));
            }

            uris.Add(uri);
        }

        // RFC 7591: the default is client_secret_basic.
        var method = request!.AuthMethod ?? ClientAuthenticationMethods.ClientSecretBasic;
        if (method is not (NoSecret or ClientAuthenticationMethods.ClientSecretBasic or ClientAuthenticationMethods.ClientSecretPost))
        {
            return (null, new Failure("invalid_client_metadata", "Unsupported token_endpoint_auth_method."));
        }

        var secret = method == NoSecret ? null : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var now = time.GetUtcNow();
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = Guid.NewGuid().ToString("N"),
            ClientSecret = secret,
            ClientType = secret is null ? ClientTypes.Public : ClientTypes.Confidential,

            // For native clients OpenIddict ignores the port of localhost redirects (RFC 8252).
            ApplicationType = uris.All(u => u.Scheme == Uri.UriSchemeHttps) ? ApplicationTypes.Web : ApplicationTypes.Native,
            ConsentType = ConsentTypes.Explicit,
            DisplayName = CleanName(request.Name),
            Permissions =
            {
                Permissions.Endpoints.Authorization,
                Permissions.Endpoints.Token,
                Permissions.Endpoints.Revocation,
                Permissions.GrantTypes.AuthorizationCode,
                Permissions.GrantTypes.RefreshToken,
                Permissions.ResponseTypes.Code,
                Permissions.Prefixes.Scope + OAuthSetup.ReadScope,
                Permissions.Prefixes.Scope + OAuthSetup.SendScope,
            },
            Requirements = { Requirements.Features.ProofKeyForCodeExchange },
        };
        descriptor.RedirectUris.UnionWith(uris);
        descriptor.Properties[CreatedProperty] = JsonSerializer.SerializeToElement(now.ToUnixTimeSeconds());
        await applications.CreateAsync(descriptor, ct);

        return (new Response
        {
            ClientId = descriptor.ClientId,
            ClientSecret = secret,
            SecretExpiresAt = secret is null ? null : 0,
            IssuedAt = now.ToUnixTimeSeconds(),
            Name = descriptor.DisplayName,
            RedirectUris = redirects.Select(r => r!).ToList(),
            AuthMethod = method,
            GrantTypes = [GrantTypes.AuthorizationCode, GrantTypes.RefreshToken],
            ResponseTypes = [ResponseTypes.Code],
            Scope = $"{OAuthSetup.ReadScope} {OAuthSetup.SendScope}",
        }, null);
    }

    /// <summary>Anyone can register, so clients that nobody approved within a day are removed again.</summary>
    public async Task<int> RemoveUnusedAsync(CancellationToken ct)
    {
        var threshold = (time.GetUtcNow() - UnusedLifetime).ToUnixTimeSeconds();
        var unused = new List<object>();
        await foreach (var application in applications.ListAsync(cancellationToken: ct))
        {
            var properties = await applications.GetPropertiesAsync(application, ct);
            if (properties.TryGetValue(CreatedProperty, out var created) && created.GetInt64() < threshold)
            {
                unused.Add(application);
            }
        }

        var removed = 0;
        foreach (var application in unused)
        {
            var id = await applications.GetIdAsync(application, ct);
            if (!await authorizations.FindByApplicationIdAsync(id!, ct).AnyAsync(ct))
            {
                await applications.DeleteAsync(application, ct);
                removed++;
            }
        }

        return removed;
    }

    private bool IsAllowedRedirect(string? value, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2000
            || !Uri.TryCreate(value, UriKind.Absolute, out var parsed)
            || parsed.Fragment.Length > 0 || parsed.UserInfo.Length > 0)
        {
            return false;
        }

        uri = parsed;
        return parsed.Scheme == Uri.UriSchemeHttps
            || (parsed.Scheme == Uri.UriSchemeHttp && parsed.IsLoopback)
            || options.AllowedRedirectSchemes
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Contains(parsed.Scheme, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The name is chosen by the client and shown on the consent page: no control or invisible characters.</summary>
    private static string CleanName(string? name)
    {
        var clean = new string((name ?? "").Where(c => !char.IsControl(c)
            && CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.Surrogate)).ToArray()).Trim();
        return clean.Length switch
        {
            0 => "Unnamed client",
            > MaxNameLength => clean[..MaxNameLength],
            _ => clean,
        };
    }
}

public static class ClientRegistrationEndpoint
{
    private const int MaxBodyBytes = 32 * 1024;

    public static void MapClientRegistration(this IEndpointRouteBuilder app) =>
        app.MapPost(ClientRegistration.Path, async (HttpRequest http, ClientRegistration service, CancellationToken ct) =>
        {
            ClientRegistration.Request? request = null;
            if (http.ContentLength is null or <= MaxBodyBytes && http.HasJsonContentType())
            {
                try
                {
                    request = await http.ReadFromJsonAsync<ClientRegistration.Request>(ct);
                }
                catch (Exception ex) when (ex is JsonException or BadHttpRequestException)
                {
                    // Handled below, together with a missing body.
                }
            }

            if (request is null)
            {
                return Results.Json(new ClientRegistration.Failure(
                    "invalid_client_metadata", "Send a JSON document."), statusCode: StatusCodes.Status400BadRequest);
            }

            var (response, failure) = await service.RegisterAsync(request, ct);
            return response is null
                ? Results.Json(failure, statusCode: StatusCodes.Status400BadRequest)
                : Results.Json(response, statusCode: StatusCodes.Status201Created);
        }).AllowAnonymous().WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes));
}
