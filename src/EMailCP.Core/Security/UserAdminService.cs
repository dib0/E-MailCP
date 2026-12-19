using System.Text.RegularExpressions;
using EMailCP.Core.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace EMailCP.Core.Security;

/// <summary>User management for the command line. Returns an error text, or null on success.</summary>
public sealed partial class UserAdminService(
    UserManager<AppUser> users,
    IOpenIddictAuthorizationManager authorizations,
    IOpenIddictTokenManager tokens,
    TimeProvider time)
{
    public Task<List<AppUser>> ListAsync(CancellationToken ct) =>
        users.Users.AsNoTracking().OrderBy(u => u.UserName).ToListAsync(ct);

    public async Task<string?> AddAsync(string name, string password)
    {
        if (string.IsNullOrEmpty(name) || !ValidName().IsMatch(name))
        {
            return "A user name has 3 to 64 characters: letters, digits, dot, dash or underscore.";
        }

        var user = new AppUser { Id = Guid.NewGuid(), UserName = name, CreatedUtc = time.GetUtcNow().UtcDateTime };
        return Error(await users.CreateAsync(user, password));
    }

    public Task<string?> ResetPasswordAsync(string name, string password) => WithUserAsync(name, async user =>
    {
        // Validate first, so a rejected password changes nothing.
        foreach (var validator in users.PasswordValidators)
        {
            var check = await validator.ValidateAsync(users, user, password);
            if (!check.Succeeded)
            {
                return Error(check);
            }
        }

        user.PasswordHash = users.PasswordHasher.HashPassword(user, password);
        user.AccessFailedCount = 0;
        user.LockoutEnd = null;

        // This also saves the user, and signs out every browser session.
        var error = Error(await users.UpdateSecurityStampAsync(user));
        await RevokeClientsAsync(user);
        return error;
    });

    public Task<string?> DisableTwoFactorAsync(string name) => WithUserAsync(name, async user =>
        Error(await users.SetTwoFactorEnabledAsync(user, false)));

    public Task<string?> SetDisabledAsync(string name, bool disabled) => WithUserAsync(name, async user =>
    {
        user.IsDisabled = disabled;
        var error = Error(await users.UpdateSecurityStampAsync(user));
        if (disabled)
        {
            await RevokeClientsAsync(user);
        }

        return error;
    });

    public Task<string?> DeleteAsync(string name) => WithUserAsync(name, async user =>
    {
        await RevokeClientsAsync(user);
        return Error(await users.DeleteAsync(user));
    });

    /// <summary>Withdraws the access of every AI client of this user.</summary>
    public async Task RevokeClientsAsync(AppUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        await authorizations.RevokeBySubjectAsync(user.Id.ToString());
        await tokens.RevokeBySubjectAsync(user.Id.ToString());
    }

    private async Task<string?> WithUserAsync(string name, Func<AppUser, Task<string?>> action)
    {
        var user = string.IsNullOrEmpty(name) ? null : await users.FindByNameAsync(name);
        return user is null ? $"User \"{name}\" does not exist." : await action(user);
    }

    private static string? Error(IdentityResult result) =>
        result.Succeeded ? null : string.Join(' ', result.Errors.Select(e => e.Description));

    [GeneratedRegex(@"^[A-Za-z0-9._-]{3,64}\z")]
    private static partial Regex ValidName();
}
