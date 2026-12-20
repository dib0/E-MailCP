using EMailCP.Core.Dav;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace EMailCP.Web.Pages.Calendars;

public sealed class EditModel(DavAccountService accounts) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public Guid? Id { get; set; }

    [BindProperty]
    public DavAccountInput Input { get; set; } = new();

    public bool IsNew => Id is null;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (Id is { } id)
        {
            var account = await accounts.FindAsync(User.UserId(), id, ct);
            if (account is null)
            {
                return NotFound();
            }

            Input = DavAccountInput.From(account);
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var (id, errors) = await accounts.SaveAsync(User.UserId(), Id, Input, ct);
        foreach (var error in errors)
        {
            ModelState.AddModelError(error.Field.Length == 0 ? "" : $"{nameof(Input)}.{error.Field}", error.Message);
        }

        if (id is null)
        {
            return Page();
        }

        if (!IsNew)
        {
            TempData["Message"] = "The calendar account has been saved.";
            return RedirectToPage("/Calendars/Index");
        }

        TempData["Message"] = "The account has been added. Choose what AI clients may do with each calendar.";
        return RedirectToPage(new { id });
    }
}
