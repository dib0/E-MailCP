using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EMailCP.Core.Data;
using EMailCP.Core.Dav;
using EMailCP.Core.Mail;
using EMailCP.Core.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EMailCP.Core.SignIn;

/// <summary>What has to be remembered while the user is at the provider. Never leaves this server unencrypted.</summary>
public sealed record SignInAttempt(Guid UserId, string Provider, bool ForCalendars, string State, string Verifier);

/// <summary>Adds accounts by signing in at the provider (OAuth 2.0 authorization code with PKCE).</summary>
public sealed class SignInService(AppDbContext db, AccessTokens tokens, ISecretProtector protector,
    MailAccountService mail, DavAccountService calendars, IOptions<ProviderSignInOptions> options, TimeProvider time)
{
    // Accounts of persons at Microsoft all belong to this one "organization".
    private const string PersonalTenant = "9188040d-6c67-4c5b-b112-36a304b66dad";

    /// <summary>The address to send the browser to, and what to remember. Null when this provider cannot be used.</summary>
    public (Uri Address, SignInAttempt Attempt)? Start(Guid userId, string? key, bool forCalendars, string redirectUri)
    {
        if (options.Value.Find(key) is not { } provider || (forCalendars && provider.CalendarUrl.Length == 0))
        {
            return null;
        }

        var attempt = new SignInAttempt(userId, key!, forCalendars, Random(), Random());
        var query = new Dictionary<string, string>
        {
            ["client_id"] = provider.ClientId,
            ["redirect_uri"] = redirectUri,
            ["response_type"] = "code",
            ["scope"] = "openid email profile " + (forCalendars ? provider.CalendarScopes : provider.MailScopes),
            ["state"] = attempt.State,
            ["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(attempt.Verifier))),
            ["code_challenge_method"] = "S256",
        };
        if (key == ProviderSignInOptions.GoogleKey)
        {
            // Without these, Google only gives a refresh token the very first time.
            (query["access_type"], query["prompt"]) = ("offline", "consent");
        }
        else
        {
            query["prompt"] = "select_account";
        }

        var text = string.Join('&', query.Select(q => $"{q.Key}={Uri.EscapeDataString(q.Value)}"));
        return (new Uri(provider.WithTenant(provider.AuthorizeUrl) + "?" + text), attempt);
    }

    /// <summary>Uses the code from the provider. Adds an account, or gives an existing one new tokens.</summary>
    /// <returns>The id of the mail or calendar account.</returns>
    /// <exception cref="RuleException">It did not work; the message says why.</exception>
    public async Task<Guid> FinishAsync(SignInAttempt attempt, string code, string redirectUri, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        var provider = options.Value.Find(attempt.Provider) ?? throw new RuleException("This way to sign in is turned off.");
        var answer = await tokens.RequestAsync(provider, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = redirectUri, ["code_verifier"] = attempt.Verifier,
        }, ct);

        // Users can refuse a part of what was asked.
        var required = attempt.ForCalendars ? provider.RequiredCalendarScope : provider.RequiredMailScope;
        if (answer.Scope is { } granted && !granted.Contains(required, StringComparison.OrdinalIgnoreCase))
        {
            throw new RuleException($"{provider.Name} did not give the needed permission. Sign in again and tick all boxes.");
        }

        var (email, isPersonal) = ReadIdentity(answer.IdToken, attempt.Provider);
        if (!CalendarPeople.IsAddress(email))
        {
            throw new RuleException($"{provider.Name} did not tell which e-mail address this is.");
        }

        var login = await StoreAsync(attempt, provider, email!, answer, ct);
        try
        {
            return attempt.ForCalendars
                ? await calendars.AddSignedInAsync(login, provider, ct)
                : await mail.AddSignedInAsync(login, provider, isPersonal, ct);
        }
        finally
        {
            await AccessTokens.RemoveUnusedAsync(db, CancellationToken.None);
        }
    }

    private async Task<ExternalLogin> StoreAsync(
        SignInAttempt attempt, ProviderOptions provider, string email, TokenAnswer answer, CancellationToken ct)
    {
        var login = await db.ExternalLogins.FirstOrDefaultAsync(l => l.UserId == attempt.UserId && l.Provider == attempt.Provider
            && l.IsForCalendars == attempt.ForCalendars && l.EmailAddress == email, ct);
        if (login is null)
        {
            login = new ExternalLogin
            {
                Id = Guid.NewGuid(), UserId = attempt.UserId, Provider = attempt.Provider, IsForCalendars = attempt.ForCalendars, EmailAddress = email,
            };
            db.ExternalLogins.Add(login);
        }

        if (answer.RefreshToken is { Length: > 0 } refresh)
        {
            login.RefreshTokenProtected = protector.Protect(refresh);
        }
        else if (login.RefreshTokenProtected.Length == 0)
        {
            throw new RuleException($"{provider.Name} did not give lasting access. Remove this server at your {provider.Name} account and try again.");
        }

        login.AccessTokenProtected = protector.Protect(answer.AccessToken!);
        login.AccessExpiresUtc = time.GetUtcNow().UtcDateTime.AddSeconds(answer.ExpiresIn);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return login;
    }

    /// <summary>
    /// The signature is not checked: the token came straight from the provider over TLS, which OpenID Connect accepts
    /// as proof (Core 1.0, section 3.1.3.7).
    /// </summary>
    private static (string? Email, bool IsPersonal) ReadIdentity(string? idToken, string key)
    {
        try
        {
            var payload = (idToken ?? "").Split('.')[1].Replace('-', '+').Replace('_', '/');
            using var json = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight((payload.Length + 3) / 4 * 4, '=')));
            string? Get(string name) =>
                json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

            // At Microsoft the mailbox goes by the sign-in name. The address can be something else.
            var email = key == ProviderSignInOptions.MicrosoftKey ? Get("preferred_username") ?? Get("email") : Get("email");
            return (email?.ToLowerInvariant(), Get("tid") == PersonalTenant);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or IndexOutOfRangeException or InvalidOperationException)
        {
            return (null, false);
        }
    }

    private static string Random() => Base64Url(RandomNumberGenerator.GetBytes(32));

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
