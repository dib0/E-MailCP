using System.Globalization;
using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace EMailCP.Web.Pages;

public sealed class IndexModel(MailAccountService accounts, MailSyncService sync, AppOptions options, TimeProvider time)
    : PageModel
{
    public IReadOnlyList<MailAccount> Accounts { get; private set; } = [];
    public IReadOnlyDictionary<Guid, int> Counts { get; private set; } = new Dictionary<Guid, int>();
    public string McpUrl => options.McpUrl;

    public async Task OnGetAsync(CancellationToken ct)
    {
        Accounts = await accounts.ListAsync(User.UserId(), ct);
        Counts = await accounts.MessageCountsAsync(User.UserId(), ct);
    }

    public async Task<IActionResult> OnPostCheckAsync(Guid id, CancellationToken ct)
    {
        // The sync service knows no owners, so ownership is checked here.
        if (await accounts.FindAsync(User.UserId(), id, ct) is null)
        {
            return NotFound();
        }

        TempData["Message"] = await sync.SyncAsync(id, ct) switch
        {
            SyncOutcome.Success => "The account has been checked.",
            SyncOutcome.AlreadyRunning => "This account is already being checked.",
            _ => "The check failed. See the message at the account.",
        };
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(Guid id, CancellationToken ct)
    {
        if (!await accounts.DeleteAsync(User.UserId(), id, ct))
        {
            return NotFound();
        }

        TempData["Message"] = "The account and its cached mail have been removed.";
        return RedirectToPage();
    }

    public string When(DateTime? utc)
    {
        if (utc is null)
        {
            return "not yet";
        }

        var minutes = (int)(time.GetUtcNow().UtcDateTime - utc.Value).TotalMinutes;
        return minutes switch
        {
            < 1 => "just now",
            < 60 => $"{minutes} min ago",
            _ => utc.Value.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
        };
    }
}
