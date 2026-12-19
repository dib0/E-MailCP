using EMailCP.Core.Data;
using EMailCP.Core.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using QRCoder;

namespace EMailCP.Web.Pages;

public sealed class SecurityModel(UserManager<AppUser> users, SignInManager<AppUser> signIn,
    UserAdminService admin, SignInThrottle throttle) : PageModel
{
    public bool TwoFactorEnabled { get; private set; }
    public string? QrCode { get; private set; }
    public string? ManualKey { get; private set; }

    public async Task OnGetAsync(bool setup = false) => await LoadAsync(await CurrentAsync(), setup);

    public async Task<IActionResult> OnPostSetupTotpAsync()
    {
        var user = await CurrentAsync();
        if (!user.TwoFactorEnabled)
        {
            await users.ResetAuthenticatorKeyAsync(user);
            await signIn.RefreshSignInAsync(user);
        }

        return RedirectToPage(new { setup = true });
    }

    public async Task<IActionResult> OnPostEnableTotpAsync(string? code)
    {
        var user = await CurrentAsync();

        // Only switch on after a correct code, so a failed scan cannot lock the user out.
        if (user.TwoFactorEnabled
            || !await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, code ?? ""))
        {
            return await FailAsync(user, "This code is not valid. Check the clock of your phone and try the next code.", setup: true);
        }

        await users.SetTwoFactorEnabledAsync(user, true);
        await signIn.RefreshSignInAsync(user);
        TempData["Message"] = "Two-factor authentication is on.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDisableTotpAsync(string? password)
    {
        var user = await CurrentAsync();
        if (!await ConfirmPasswordAsync(user, password))
        {
            return await FailAsync(user, "The password is not correct.");
        }

        await users.SetTwoFactorEnabledAsync(user, false);
        await signIn.RefreshSignInAsync(user);
        TempData["Message"] = "Two-factor authentication is off.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostPasswordAsync(
        string? current, string? replacement, string? repeat, bool disconnect)
    {
        var user = await CurrentAsync();
        if (string.IsNullOrEmpty(replacement) || replacement != repeat)
        {
            return await FailAsync(user, "Enter the new password twice, exactly the same.");
        }

        if (!await ConfirmPasswordAsync(user, current))
        {
            return await FailAsync(user, "The current password is not correct.");
        }

        var result = await users.ChangePasswordAsync(user, current!, replacement);
        if (!result.Succeeded)
        {
            return await FailAsync(user, string.Join(' ', result.Errors.Select(e => e.Description)));
        }

        if (disconnect)
        {
            // Somebody who had the password may have connected a client of their own.
            await admin.RevokeClientsAsync(user);
        }

        await signIn.RefreshSignInAsync(user);
        TempData["Message"] = "Your password has been changed.";
        return RedirectToPage();
    }

    /// <summary>Counts failures like the login page does, so an open session cannot be used to guess the password.</summary>
    private async Task<bool> ConfirmPasswordAsync(AppUser user, string? password) =>
        !string.IsNullOrEmpty(password)
        && throttle.TryEnter(HttpContext, "confirm", user.UserName)
        && (await signIn.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true)).Succeeded;

    private async Task<IActionResult> FailAsync(AppUser user, string message, bool setup = false)
    {
        ModelState.AddModelError("", message);
        await LoadAsync(user, setup);
        return Page();
    }

    private async Task LoadAsync(AppUser user, bool setup)
    {
        TwoFactorEnabled = user.TwoFactorEnabled;
        var key = setup && !TwoFactorEnabled ? await users.GetAuthenticatorKeyAsync(user) : null;
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        ManualKey = string.Join(' ', key.Chunk(4).Select(c => new string(c)));
        var uri = $"otpauth://totp/E-MailCP:{Uri.EscapeDataString(user.UserName!)}?secret={key}&issuer=E-MailCP";
        using var data = QRCodeGenerator.GenerateQrCode(uri, QRCodeGenerator.ECCLevel.M);
        using var image = new PngByteQRCode(data);
        QrCode = "data:image/png;base64," + Convert.ToBase64String(image.GetGraphic(6));
    }

    private async Task<AppUser> CurrentAsync() =>
        await users.GetUserAsync(User) ?? throw new InvalidOperationException("The signed-in user no longer exists.");
}
