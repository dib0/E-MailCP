using System.ComponentModel.DataAnnotations;
using EMailCP.Core.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace EMailCP.Web.Pages;

public sealed class LoginTotpModel(
    SignInManager<AppUser> signIn, UserManager<AppUser> users, SignInThrottle throttle) : PageModel
{
    // There are only a million codes, and only somebody who knows the password gets here. So a wrong code weighs as
    // much as five wrong passwords: the account locks after 20.
    private const int FailureWeight = 5;

    [BindProperty, Required(ErrorMessage = "Enter the code."), StringLength(10)]
    public string Code { get; set; } = "";

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    public async Task<IActionResult> OnGetAsync() =>
        await signIn.GetTwoFactorAuthenticationUserAsync() is null ? RedirectToPage("/Login", new { ReturnUrl }) : Page();

    public async Task<IActionResult> OnPostAsync()
    {
        if (await signIn.GetTwoFactorAuthenticationUserAsync() is not { } user)
        {
            return RedirectToPage("/Login", new { ReturnUrl });
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        if (!throttle.TryEnter(HttpContext, "code", user.UserName))
        {
            ModelState.AddModelError("", SignInThrottle.Message);
            return Page();
        }

        var result = await signIn.TwoFactorAuthenticatorSignInAsync(Code, isPersistent: false, rememberClient: false);
        if (!result.Succeeded)
        {
            // The first failure has been counted already.
            for (var i = 1; i < FailureWeight && !result.IsLockedOut && !await users.IsLockedOutAsync(user); i++)
            {
                await users.AccessFailedAsync(user);
            }

            ModelState.AddModelError("", "This code is not valid. Each code works only once; wait for the next one.");
            return Page();
        }

        return this.ToLocal(ReturnUrl);
    }
}
