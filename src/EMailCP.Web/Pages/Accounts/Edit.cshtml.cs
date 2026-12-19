using EMailCP.Core.Mail;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace EMailCP.Web.Pages.Accounts;

public sealed class EditModel(MailAccountService accounts) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public Guid? Id { get; set; }

    [BindProperty]
    public MailAccountInput Input { get; set; } = new();

    public bool IsNew => Id is null;
    public bool TestSucceeded { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (Id is { } id)
        {
            var account = await accounts.FindAsync(User.UserId(), id, ct);
            if (account is null)
            {
                return NotFound();
            }

            Input = MailAccountInput.From(account);
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid || !Accept(await accounts.SaveAsync(User.UserId(), Id, Input, ct)))
        {
            return Page();
        }

        TempData["Message"] = "The account has been saved. New mail appears within a minute.";
        return RedirectToPage("/Index");
    }

    public async Task<IActionResult> OnPostTestAsync(CancellationToken ct)
    {
        TestSucceeded = ModelState.IsValid && Accept(await accounts.TestAsync(User.UserId(), Id, Input, ct));
        return Page();
    }

    private bool Accept(IReadOnlyList<FieldError> errors)
    {
        foreach (var error in errors)
        {
            ModelState.AddModelError(error.Field.Length == 0 ? "" : $"{nameof(Input)}.{error.Field}", error.Message);
        }

        return errors.Count == 0;
    }
}
