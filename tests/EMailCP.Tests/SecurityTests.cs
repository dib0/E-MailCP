using EMailCP.Core.Data;
using EMailCP.Core.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using OtpNet;

namespace EMailCP.Tests;

public sealed class Argon2PasswordHasherTests
{
    private readonly Argon2PasswordHasher _hasher = new();
    private readonly AppUser _user = new();

    [Fact]
    public void Hash_is_salted_argon2id_and_verifies()
    {
        var first = _hasher.HashPassword(_user, "correct horse battery");
        var second = _hasher.HashPassword(_user, "correct horse battery");

        Assert.StartsWith("$argon2id$v=19$m=65536,t=3,p=4$", first, StringComparison.Ordinal);
        Assert.NotEqual(first, second);
        Assert.Equal(PasswordVerificationResult.Success, _hasher.VerifyHashedPassword(_user, first, "correct horse battery"));
        Assert.Equal(PasswordVerificationResult.Failed, _hasher.VerifyHashedPassword(_user, first, "Correct horse battery"));
        Assert.Equal(PasswordVerificationResult.Failed, _hasher.VerifyHashedPassword(_user, first, ""));
        Assert.Equal(PasswordVerificationResult.Failed, _hasher.VerifyHashedPassword(_user, first, new string('x', 257)));
    }

    [Fact]
    public void Hash_with_lower_cost_asks_for_a_rehash()
    {
        // Made by the reference library: argon2id, m=64 KiB, t=1, p=1.
        using var weak = new Konscious.Security.Cryptography.Argon2id("password"u8.ToArray())
        {
            Salt = "saltsaltsaltsalt"u8.ToArray(), MemorySize = 64, Iterations = 1, DegreeOfParallelism = 1,
        };
        var stored = $"$argon2id$v=19$m=64,t=1,p=1${Encode("saltsaltsaltsalt"u8.ToArray())}${Encode(weak.GetBytes(32))}";

        Assert.Equal(PasswordVerificationResult.SuccessRehashNeeded, _hasher.VerifyHashedPassword(_user, stored, "password"));

        static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=');
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain text")]
    [InlineData("$argon2i$v=19$m=65536,t=3,p=4$c2FsdHNhbHQ$aGFzaGhhc2hoYXNoaGFzaA")]
    [InlineData("$argon2id$v=16$m=65536,t=3,p=4$c2FsdHNhbHQ$aGFzaGhhc2hoYXNoaGFzaA")]
    [InlineData("$argon2id$v=19$m=65536,t=3$c2FsdHNhbHQ$aGFzaGhhc2hoYXNoaGFzaA")]
    [InlineData("$argon2id$v=19$m=999999999,t=3,p=4$c2FsdHNhbHQ$aGFzaGhhc2hoYXNoaGFzaA")]
    [InlineData("$argon2id$v=19$m=65536,t=0,p=4$c2FsdHNhbHQ$aGFzaGhhc2hoYXNoaGFzaA")]
    [InlineData("$argon2id$v=19$m=65536,t=3,p=x$c2FsdHNhbHQ$aGFzaGhhc2hoYXNoaGFzaA")]
    [InlineData("$argon2id$v=19$m=65536,t=3,p=4$!!!$aGFzaGhhc2hoYXNoaGFzaA")]
    [InlineData("$argon2id$v=19$m=65536,t=3,p=4$c2FsdHNhbHQ$aGFz")]
    public void Damaged_hash_never_verifies(string stored) =>
        Assert.Equal(PasswordVerificationResult.Failed, _hasher.VerifyHashedPassword(_user, stored, "password"));

    [Fact]
    public void Refuses_empty_and_oversized_passwords()
    {
        Assert.Throws<ArgumentException>(() => _hasher.HashPassword(_user, ""));
        Assert.Throws<ArgumentOutOfRangeException>(() => _hasher.HashPassword(_user, new string('x', 257)));
    }
}

public sealed class SecretProtectorTests
{
    [Fact]
    public void Round_trips_and_reports_lost_keys()
    {
        var protector = new SecretProtector(new EphemeralDataProtectionProvider());
        var stored = protector.Protect("secret");

        Assert.DoesNotContain("secret", stored, StringComparison.Ordinal);
        Assert.Equal("secret", protector.Unprotect(stored));
        Assert.Throws<SecretUnreadableException>(
            () => new SecretProtector(new EphemeralDataProtectionProvider()).Unprotect(stored));
    }
}

public sealed class TotpTests
{
    private const string Provider = "Authenticator";

    [Fact]
    public async Task Accepts_a_code_once_and_tolerates_one_step_of_clock_difference()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var users = fixture.Get<UserManager<AppUser>>();
        var user = (await users.FindByNameAsync("bas"))!;
        await users.ResetAuthenticatorKeyAsync(user);
        var key = (await users.GetAuthenticatorKeyAsync(user))!;
        string Code(int seconds) => new Totp(Base32Encoding.ToBytes(key)).ComputeTotp(fixture.Clock.Now.UtcDateTime.AddSeconds(seconds));

        Assert.False(await users.VerifyTwoFactorTokenAsync(user, Provider, Code(-90)));
        Assert.True(await users.VerifyTwoFactorTokenAsync(user, Provider, Code(-30)));
        Assert.True(await users.VerifyTwoFactorTokenAsync(user, Provider, Code(0).Insert(3, " ")));
        Assert.False(await users.VerifyTwoFactorTokenAsync(user, Provider, Code(0)));
        Assert.False(await users.VerifyTwoFactorTokenAsync(user, Provider, Code(-30)));

        // A later save must not bring the old step back.
        await users.UpdateAsync(user);
        Assert.False(await users.VerifyTwoFactorTokenAsync(user, Provider, Code(0)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("abcdef")]
    [InlineData("1234567")]
    public async Task Refuses_malformed_codes(string code)
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var users = fixture.Get<UserManager<AppUser>>();
        var user = (await users.FindByNameAsync("bas"))!;

        Assert.False(await users.VerifyTwoFactorTokenAsync(user, Provider, code));
    }

    [Fact]
    public async Task Without_a_key_nothing_is_valid_and_with_one_it_is_stored_encrypted()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var users = fixture.Get<UserManager<AppUser>>();
        var provider = fixture.Get<TotpTokenProvider>();
        var user = (await users.FindByNameAsync("bas"))!;

        Assert.False(await users.VerifyTwoFactorTokenAsync(user, Provider, "123456"));
        Assert.False(await provider.CanGenerateTwoFactorTokenAsync(users, user));
        Assert.Equal("", await provider.GenerateAsync("x", users, user));

        await users.ResetAuthenticatorKeyAsync(user);
        Assert.True(await provider.CanGenerateTwoFactorTokenAsync(users, user));
        var stored = await fixture.Db.UserTokens.AsNoTracking().SingleAsync();
        Assert.NotEqual(await users.GetAuthenticatorKeyAsync(user), stored.Value);
    }
}

public sealed class UserAdminServiceTests
{
    private const string Good = "a long enough password";

    [Fact]
    public async Task Adds_lists_and_deletes_users()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var service = fixture.Get<UserAdminService>();

        Assert.Null(await service.AddAsync("anna", Good));
        Assert.NotNull(await service.AddAsync("ANNA", Good));
        Assert.NotNull(await service.AddAsync("x", Good));
        Assert.NotNull(await service.AddAsync("white space", Good));
        Assert.NotNull(await service.AddAsync("carl", "short"));
        Assert.NotNull(await service.AddAsync("carl", new string('x', 250) + "abcdefg"));
        Assert.Equal(["anna", "bas"], (await service.ListAsync(fixture.Ct)).Select(u => u.UserName));

        Assert.Null(await service.DeleteAsync("anna"));
        Assert.NotNull(await service.DeleteAsync("anna"));
        Assert.NotNull(await service.DeleteAsync(""));
    }

    [Fact]
    public async Task Reset_password_replaces_hash_unlocks_and_ends_sessions()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var service = fixture.Get<UserAdminService>();
        var users = fixture.Get<UserManager<AppUser>>();
        await service.AddAsync("anna", Good);
        var user = (await users.FindByNameAsync("anna"))!;
        await users.SetLockoutEndDateAsync(user, fixture.Clock.Now.AddYears(1));
        var stamp = user.SecurityStamp;

        Assert.NotNull(await service.ResetPasswordAsync("anna", "short"));
        Assert.True(await users.CheckPasswordAsync(user, Good));
        Assert.Null(await service.ResetPasswordAsync("anna", "another good password"));

        Assert.True(await users.CheckPasswordAsync(user, "another good password"));
        Assert.Null(user.LockoutEnd);
        Assert.NotEqual(stamp, user.SecurityStamp);
    }

    [Fact]
    public async Task Disables_enables_and_turns_off_two_factor()
    {
        await using var fixture = await CoreFixture.CreateAsync();
        var service = fixture.Get<UserAdminService>();
        var users = fixture.Get<UserManager<AppUser>>();
        var user = (await users.FindByNameAsync("bas"))!;
        await users.SetTwoFactorEnabledAsync(user, true);

        Assert.Null(await service.DisableTwoFactorAsync("bas"));
        Assert.False(user.TwoFactorEnabled);
        Assert.Null(await service.SetDisabledAsync("bas", true));
        Assert.True(user.IsDisabled);
        Assert.Null(await service.SetDisabledAsync("bas", false));
        Assert.False(user.IsDisabled);
    }
}
