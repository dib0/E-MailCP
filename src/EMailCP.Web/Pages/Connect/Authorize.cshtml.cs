using System.Collections.Immutable;
using System.Globalization;
using System.Security.Claims;
using EMailCP.Web.OAuth;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace EMailCP.Web.Pages.Connect;

/// <summary>
/// The consent page. OpenIddict has already validated the client, redirect address, scopes and PKCE. Permission is
/// asked every time: a client is only a name that anyone can register.
/// </summary>
public sealed class AuthorizeModel(
    IOpenIddictApplicationManager applications, IOpenIddictAuthorizationManager authorizations, AppOptions options) : PageModel
{
    private static readonly string[] OwnFields =
        ["decision", "__RequestVerificationToken", .. OAuthSetup.Optional.Select(o => o.Field)];

    public string ClientName { get; private set; } = "";
    public string RedirectTarget { get; private set; } = "";
    public IReadOnlyList<OptionalScope> Offered { get; private set; } = [];
    public IReadOnlyList<(string Name, string Value)> Parameters { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        var request = Current();
        if (request.HasPromptValue(PromptValues.None))
        {
            return Refuse(Errors.ConsentRequired, "The user must give permission.");
        }

        var client = await ClientAsync(request, ct);
        ClientName = await applications.GetDisplayNameAsync(client, ct) ?? "Unnamed client";
        RedirectTarget = Uri.TryCreate(request.RedirectUri, UriKind.Absolute, out var uri)
            ? Readable(uri)
            : "";
        Offered = Asked(request).ToList();
        Parameters = request.GetParameters()
            .Where(p => !OwnFields.Contains(p.Key, StringComparer.OrdinalIgnoreCase))
            .SelectMany(p => ((ImmutableArray<string?>?)p.Value ?? []).Select(v => (p.Key, v ?? "")))
            .ToList();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(string? decision, CancellationToken ct)
    {
        var request = Current();
        if (decision != "allow")
        {
            return Refuse(Errors.AccessDenied, "The user did not give permission.");
        }

        var client = await ClientAsync(request, ct);
        var identity = new ClaimsIdentity("consent", Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Subject, User.UserId().ToString());

        // Read access is the point of connecting, so it is granted even if a client forgets to ask. The rest is
        // only granted when the client asked for it and the user ticked the box.
        var scopes = new List<string> { OAuthSetup.ReadScope, Scopes.OfflineAccess };
        foreach (var scope in Asked(request).Where(s => Request.Form[s.Field] == "true"))
        {
            scopes.Add(scope.Name);
            if (scope.Includes is not null)
            {
                scopes.Add(scope.Includes);
            }
        }

        identity.SetScopes(scopes.Distinct());
        identity.SetResources(request.GetResources().Add(options.McpUrl).Distinct());
        var authorization = await authorizations.CreateAsync(identity, User.UserId().ToString(),
            (await applications.GetIdAsync(client, ct))!, AuthorizationTypes.Permanent, identity.GetScopes(), ct);
        identity.SetAuthorizationId(await authorizations.GetIdAsync(authorization, ct));
        identity.SetDestinations(static _ => [Destinations.AccessToken]);
        return SignIn(new ClaimsPrincipal(identity), OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    /// <summary>International names in their xn-- form, because some letters look exactly like others.</summary>
    internal static string Readable(Uri uri) =>
        uri.HostNameType == UriHostNameType.Dns
            ? $"{uri.Scheme}://{uri.IdnHost}{(uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(CultureInfo.InvariantCulture))}"
            : uri.GetLeftPart(UriPartial.Authority);

    private OpenIddictRequest Current() =>
        HttpContext.GetOpenIddictServerRequest() ?? throw new InvalidOperationException("Not an OAuth request.");

    private async Task<object> ClientAsync(OpenIddictRequest request, CancellationToken ct) =>
        await applications.FindByClientIdAsync(request.ClientId ?? "", ct)
            ?? throw new InvalidOperationException("The client does not exist.");

    /// <summary>A client that names no scopes gets offered everything this server has.</summary>
    private static IEnumerable<OptionalScope> Asked(OpenIddictRequest request) =>
        OAuthSetup.Optional.Where(s => string.IsNullOrWhiteSpace(request.Scope) || request.HasScope(s.Name));

    private ForbidResult Refuse(string error, string description) => Forbid(
        new AuthenticationProperties(new Dictionary<string, string?>
        {
            [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
            [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
        }),
        OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
}
