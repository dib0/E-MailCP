using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EMailCP.Core.Mail;
using EMailCP.Core.SignIn;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace EMailCP.Web.Pages.SignIn;

/// <summary>Keeps the attempt in an encrypted cookie, so only the browser that started it can finish it.</summary>
internal static class AttemptCookie
{
    private const string Name = "emailcp.signin";
    private const string Purpose = "EMailCP.SignIn.v1";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    public static string RedirectUri(AppOptions options) => options.Origin + "/SignIn/Callback";

    public static void Write(HttpContext context, AppOptions options, IDataProtectionProvider protection, SignInAttempt attempt) =>
        context.Response.Cookies.Append(Name,
            Protector(protection).Protect(JsonSerializer.Serialize(attempt), Lifetime), Settings(options));

    /// <summary>Returns the attempt once. Null when there is none, or when it does not belong to this answer.</summary>
    public static SignInAttempt? Take(
        HttpContext context, AppOptions options, IDataProtectionProvider protection, Guid userId, string? state)
    {
        var cookie = context.Request.Cookies[Name];
        context.Response.Cookies.Delete(Name, Settings(options));
        try
        {
            var attempt = JsonSerializer.Deserialize<SignInAttempt>(Protector(protection).Unprotect(cookie ?? ""))!;
            return attempt.UserId == userId
                && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(attempt.State), Encoding.UTF8.GetBytes(state ?? ""))
                ? attempt : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static ITimeLimitedDataProtector Protector(IDataProtectionProvider provider) =>
        provider.CreateProtector(Purpose).ToTimeLimitedDataProtector();

    // Lax, because the provider sends the browser back from another site.
    private static CookieOptions Settings(AppOptions options) => new()
    {
        HttpOnly = true, Secure = options.IsHttps, SameSite = SameSiteMode.Lax, Path = "/SignIn", MaxAge = Lifetime, IsEssential = true,
    };
}

/// <summary>Sends the browser to the provider. A link and not a form, because the security policy blocks forms that leave this site.</summary>
public sealed class StartModel(SignInService signIn, AppOptions options, IDataProtectionProvider protection) : PageModel
{
    public IActionResult OnGet(string? provider, bool calendars)
    {
        if (signIn.Start(User.UserId(), provider, calendars, AttemptCookie.RedirectUri(options)) is not { } start)
        {
            return NotFound();
        }

        AttemptCookie.Write(HttpContext, options, protection, start.Attempt);
        return Redirect(start.Address.AbsoluteUri);
    }
}

/// <summary>The provider sends the browser back to this page.</summary>
public sealed class CallbackModel(SignInService signIn, AppOptions options, IDataProtectionProvider protection) : PageModel
{
    public async Task<IActionResult> OnGetAsync(string? code, string? state, CancellationToken ct)
    {
        var attempt = AttemptCookie.Take(HttpContext, options, protection, User.UserId(), state);
        if (attempt is null)
        {
            TempData["Message"] = "This sign-in is not valid any more. Start again.";
            return RedirectToPage("/Index");
        }

        var (overview, edit) = attempt.ForCalendars ? ("/Calendars/Index", "/Calendars/Edit") : ("/Index", "/Accounts/Edit");
        if (string.IsNullOrEmpty(code))
        {
            TempData["Message"] = "Signing in was cancelled.";
            return RedirectToPage(overview);
        }

        try
        {
            var id = await signIn.FinishAsync(attempt, code, AttemptCookie.RedirectUri(options), ct);
            TempData["Message"] = "Signed in. Check the settings of the account below.";
            return RedirectToPage(edit, new { id });
        }
        catch (RuleException ex)
        {
            TempData["Message"] = ex.Message;
            return RedirectToPage(overview);
        }
    }
}
