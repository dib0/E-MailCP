using System.ComponentModel.DataAnnotations;
using EMailCP.Core.Data;
using EMailCP.Core.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace EMailCP.Web.Pages;

public sealed class LoginModel(
    SignInManager<AppUser> signIn, UserManager<AppUser> users, IPasswordHasher<AppUser> hasher,
    SignInThrottle throttle) : PageModel
{
    // One message for every cause, so nobody can find out which user names exist.
    private const string Refused = "The user name or password is not correct, or the account is blocked.";

    [BindProperty, Required(ErrorMessage = "Enter your user name."), StringLength(64)]
    public string UserName { get; set; } = "";

    [BindProperty, Required(ErrorMessage = "Enter your password."), StringLength(Argon2PasswordHasher.MaxPasswordLength)]
    public string Password { get; set; } = "";

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    public IActionResult OnGet() => User.Identity?.IsAuthenticated == true ? this.ToLocal(ReturnUrl) : Page();

    public async Task<IActionResult> OnPostAsync()
    {
        if (!ModelState.IsValid)
        {
            return Page();
        }

        // The same for existing and unknown names, so this gives nothing away either.
        if (!throttle.TryEnter(HttpContext, "password", UserName))
        {
            ModelState.AddModelError("", SignInThrottle.Message);
            return Page();
        }

        var user = await users.FindByNameAsync(UserName);
        if (user is null)
        {
            // Do the same expensive work as for an existing user, otherwise the response time gives it away.
            hasher.HashPassword(new AppUser(), Password);
            ModelState.AddModelError("", Refused);
            return Page();
        }

        var result = await signIn.PasswordSignInAsync(user, Password, isPersistent: false, lockoutOnFailure: true);
        if (result.RequiresTwoFactor)
        {
            return RedirectToPage("/LoginTotp", new { ReturnUrl });
        }

        if (!result.Succeeded)
        {
            if (result.IsLockedOut || result.IsNotAllowed)
            {
                // Refused without looking at the password, which would be noticeably faster.
                hasher.HashPassword(user, Password);
            }

            ModelState.AddModelError("", Refused);
            return Page();
        }

        return this.ToLocal(ReturnUrl);
    }
}

internal static class PageExtensions
{
    /// <summary>Only follows addresses inside this site, so a link cannot send users elsewhere after signing in.</summary>
    public static IActionResult ToLocal(this PageModel page, string? returnUrl) =>
        page.Url.IsLocalUrl(returnUrl) ? page.LocalRedirect(returnUrl!) : page.RedirectToPage("/Index");
}
