using EMailCP.Core.Data;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;

namespace EMailCP.Core.Security;

/// <summary>Standard Identity store, except that the TOTP key is encrypted before it reaches the database.</summary>
public sealed class AppUserStore(AppDbContext db, ISecretProtector protector)
    : UserOnlyStore<AppUser, AppDbContext, Guid>(db)
{
    public override Task SetAuthenticatorKeyAsync(AppUser user, string key, CancellationToken cancellationToken) =>
        base.SetAuthenticatorKeyAsync(user, protector.Protect(key), cancellationToken);

    public override async Task<string?> GetAuthenticatorKeyAsync(AppUser user, CancellationToken cancellationToken)
    {
        var stored = await base.GetAuthenticatorKeyAsync(user, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrEmpty(stored) ? null : protector.Unprotect(stored);
    }
}
