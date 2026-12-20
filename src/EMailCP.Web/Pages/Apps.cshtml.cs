using EMailCP.Web.OAuth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace EMailCP.Web.Pages;

public sealed class AppsModel(IOpenIddictAuthorizationManager authorizations, IOpenIddictApplicationManager applications)
    : PageModel
{
    public sealed record Client(string ApplicationId, string Name, IReadOnlyList<string> Scopes, DateTimeOffset Since)
    {
        public IEnumerable<string> Badges => OAuthSetup.Optional.Where(o => Scopes.Contains(o.Name)).Select(o => o.Badge);
    }

    public IReadOnlyList<Client> Clients { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var found = new List<Client>();
        foreach (var authorization in await MineAsync(ct))
        {
            var id = await authorizations.GetApplicationIdAsync(authorization, ct);
            if (id is null || await applications.FindByIdAsync(id, ct) is not { } application)
            {
                continue;
            }

            var scopes = await authorizations.GetScopesAsync(authorization, ct);
            found.Add(new Client(id, await applications.GetDisplayNameAsync(application, ct) ?? "Unnamed client",
                scopes, await authorizations.GetCreationDateAsync(authorization, ct) ?? default));
        }

        // A client that signed in more than once is still one client to the user.
        Clients = found.GroupBy(c => c.ApplicationId)
            .Select(g => g.First() with { Scopes = g.SelectMany(c => c.Scopes).Distinct().ToList(), Since = g.Min(c => c.Since) })
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IActionResult> OnPostRevokeAsync(string id, CancellationToken ct)
    {
        foreach (var authorization in await MineAsync(ct))
        {
            if (await authorizations.GetApplicationIdAsync(authorization, ct) == id)
            {
                await authorizations.TryRevokeAsync(authorization, ct);
            }
        }

        TempData["Message"] = "Access has been withdrawn.";
        return RedirectToPage();
    }

    private async Task<List<object>> MineAsync(CancellationToken ct)
    {
        var mine = new List<object>();
        await foreach (var authorization in authorizations.FindBySubjectAsync(User.UserId().ToString(), ct))
        {
            if (await authorizations.HasStatusAsync(authorization, Statuses.Valid, ct))
            {
                mine.Add(authorization);
            }
        }

        return mine;
    }
}
