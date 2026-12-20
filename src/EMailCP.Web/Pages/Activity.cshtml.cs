using EMailCP.Core.Data;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace EMailCP.Web.Pages;

public sealed class ActivityModel(AppDbContext db) : PageModel
{
    public IReadOnlyList<SentMailLog> Items { get; private set; } = [];
    public IReadOnlyList<ChangeLog> Changes { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var userId = User.UserId();
        Items = await db.SentMail.AsNoTracking().Where(s => s.UserId == userId)
            .OrderByDescending(s => s.CreatedUtc).ThenByDescending(s => s.Id).Take(100).ToListAsync(ct);
        Changes = await db.Changes.AsNoTracking().Where(c => c.UserId == userId)
            .OrderByDescending(c => c.CreatedUtc).ThenByDescending(c => c.Id).Take(100).ToListAsync(ct);
    }
}
