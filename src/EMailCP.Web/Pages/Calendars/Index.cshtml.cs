using EMailCP.Core.Data;
using EMailCP.Core.Dav;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace EMailCP.Web.Pages.Calendars;

public sealed class IndexModel(DavAccountService accounts) : PageModel
{
    public IReadOnlyList<DavAccount> Accounts { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct) => Accounts = await accounts.ListAsync(User.UserId(), ct);

    public async Task<IActionResult> OnPostRefreshAsync(Guid id, CancellationToken ct)
    {
        TempData["Message"] = await accounts.RefreshAsync(User.UserId(), id, ct)
            ?? "The list of calendars is up to date. New calendars are off until you turn them on.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(Guid id, CancellationToken ct)
    {
        if (!await accounts.DeleteAsync(User.UserId(), id, ct))
        {
            return NotFound();
        }

        TempData["Message"] = "The calendar account has been removed.";
        return RedirectToPage();
    }

    internal static string Access(DavCollection item) => item switch
    {
        { ReadEnabled: false } => "Hidden from AI",
        { WriteEnabled: true } => "AI can read and change",
        _ => "AI can only read",
    };
}
