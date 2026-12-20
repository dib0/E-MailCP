using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using EMailCP.Core.Data;
using EMailCP.Core.Mail;
using EMailCP.Core.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EMailCP.Core.SignIn;

/// <summary>What the token endpoint of a provider answers (RFC 6749 and OpenID Connect).</summary>
internal sealed record TokenAnswer
{
    [JsonPropertyName("access_token")] public string? AccessToken { get; init; }
    [JsonPropertyName("refresh_token")] public string? RefreshToken { get; init; }
    [JsonPropertyName("expires_in")] public int ExpiresIn { get; init; }
    [JsonPropertyName("scope")] public string? Scope { get; init; }
    [JsonPropertyName("id_token")] public string? IdToken { get; init; }
    [JsonPropertyName("error")] public string? Error { get; init; }
}

/// <summary>Gives valid access tokens and renews them. The only place where stored tokens are decrypted.</summary>
public sealed partial class AccessTokens(IServiceScopeFactory scopes, IHttpClientFactory clients, ISecretProtector protector,
    IOptions<ProviderSignInOptions> options, TimeProvider time, ILogger<AccessTokens> logger)
{
    public const string HttpClientName = "signin";
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(2);

    // Microsoft gives a new refresh token each time, so two renewals at once could leave the wrong one behind.
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

    /// <exception cref="RuleException">The user has to sign in again, or the provider does not answer.</exception>
    public async Task<string> GetAsync(Guid loginId, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(loginId, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(ct);
        try
        {
            // A database context of its own, because several calendars are read at the same time.
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var login = await db.ExternalLogins.AsNoTracking().FirstOrDefaultAsync(l => l.Id == loginId, ct)
                ?? throw new RuleException("The sign-in of this account no longer exists.");
            var now = time.GetUtcNow().UtcDateTime;
            if (login.AccessExpiresUtc > now + Margin)
            {
                return protector.Unprotect(login.AccessTokenProtected);
            }

            var provider = options.Value.Find(login.Provider)
                ?? throw new RuleException($"Signing in with {ProviderSignInOptions.NameOf(login.Provider)} is turned off on this server.");
            var answer = await RequestAsync(provider, new()
            {
                ["grant_type"] = "refresh_token", ["refresh_token"] = protector.Unprotect(login.RefreshTokenProtected),
            }, ct);
            var access = protector.Protect(answer.AccessToken!);
            var refresh = answer.RefreshToken is { Length: > 0 } rotated ? protector.Protect(rotated) : login.RefreshTokenProtected;

            // Not cancellable: the old refresh token may not work any more.
            await db.ExternalLogins.Where(l => l.Id == loginId).ExecuteUpdateAsync(s => s
                .SetProperty(l => l.AccessTokenProtected, access)
                .SetProperty(l => l.RefreshTokenProtected, refresh)
                .SetProperty(l => l.AccessExpiresUtc, now.AddSeconds(answer.ExpiresIn)), CancellationToken.None);
            return answer.AccessToken!;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Asks the provider for tokens. An answer always has an access token.</summary>
    internal async Task<TokenAnswer> RequestAsync(ProviderOptions provider, Dictionary<string, string> fields, CancellationToken ct)
    {
        fields["client_id"] = provider.ClientId;
        fields["client_secret"] = provider.ClientSecret;
        TokenAnswer? answer;
        try
        {
            using var client = clients.CreateClient(HttpClientName);
            using var content = new FormUrlEncodedContent(fields);
            using var response = await client.PostAsync(new Uri(provider.WithTenant(provider.TokenUrl)), content, ct);
            answer = JsonSerializer.Deserialize<TokenAnswer>(await response.Content.ReadAsStringAsync(ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            LogFailed(logger, ex, provider.Name, "no usable answer");
            throw new RuleException($"{provider.Name} could not be reached to sign in. Try again later.");
        }

        if (answer is { AccessToken.Length: > 0, Error: null })
        {
            return answer;
        }

        LogFailed(logger, null, provider.Name, answer?.Error ?? "no token");
        throw new RuleException(answer?.Error == "invalid_grant"
            ? $"The permission from {provider.Name} has expired or was withdrawn. Sign in again at this account in the portal."
            : $"{provider.Name} refused the sign-in. The administrator can find the reason in the server log.");
    }

    /// <summary>Removes tokens that no account uses any more.</summary>
    internal static Task RemoveUnusedAsync(AppDbContext db, CancellationToken ct) =>
        db.ExternalLogins.Where(l => !db.MailAccounts.Any(a => a.LoginId == l.Id) && !db.DavAccounts.Any(a => a.LoginId == l.Id))
            .ExecuteDeleteAsync(ct);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Getting a token from {Provider} failed: {Reason}")]
    private static partial void LogFailed(ILogger logger, Exception? exception, string provider, string reason);
}
