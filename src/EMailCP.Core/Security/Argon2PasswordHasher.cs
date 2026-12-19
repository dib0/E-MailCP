using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using EMailCP.Core.Data;
using Konscious.Security.Cryptography;
using Microsoft.AspNetCore.Identity;

namespace EMailCP.Core.Security;

/// <summary>
/// Hashes portal passwords with Argon2id and stores them in the standard PHC format
/// ($argon2id$v=19$m=...,t=...,p=...$salt$hash), so parameters can be raised later without breaking old hashes.
/// </summary>
public sealed class Argon2PasswordHasher : IPasswordHasher<AppUser>
{
    public const int MemoryKib = 64 * 1024;
    public const int Iterations = 3;
    public const int Parallelism = 4;
    public const int MaxPasswordLength = 256;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    // Every hash takes 64 MiB. The gate keeps a flood of sign-ins from exhausting the container's memory.
    private static readonly SemaphoreSlim Gate = new(4);

    public string HashPassword(AppUser user, string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(password.Length, MaxPasswordLength);

        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Compute(password, salt, MemoryKib, Iterations, Parallelism, HashBytes);
        return string.Create(CultureInfo.InvariantCulture,
            $"$argon2id$v=19$m={MemoryKib},t={Iterations},p={Parallelism}${Encode(salt)}${Encode(hash)}");
    }

    public PasswordVerificationResult VerifyHashedPassword(AppUser user, string hashedPassword, string providedPassword)
    {
        if (string.IsNullOrEmpty(providedPassword)
            || providedPassword.Length > MaxPasswordLength
            || !TryParse(hashedPassword, out var p))
        {
            return PasswordVerificationResult.Failed;
        }

        var actual = Compute(providedPassword, p.Salt, p.Memory, p.Iterations, p.Parallelism, p.Hash.Length);
        if (!CryptographicOperations.FixedTimeEquals(actual, p.Hash))
        {
            return PasswordVerificationResult.Failed;
        }

        return p.Memory < MemoryKib || p.Iterations < Iterations
            ? PasswordVerificationResult.SuccessRehashNeeded
            : PasswordVerificationResult.Success;
    }

    private static byte[] Compute(string password, byte[] salt, int memory, int iterations, int parallelism, int length)
    {
        Gate.Wait();
        try
        {
            using var argon = new Argon2id(Encoding.UTF8.GetBytes(password))
            {
                Salt = salt,
                MemorySize = memory,
                Iterations = iterations,
                DegreeOfParallelism = parallelism,
            };
            return argon.GetBytes(length);
        }
        finally
        {
            Gate.Release();
        }
    }

    private readonly record struct Parsed(int Memory, int Iterations, int Parallelism, byte[] Salt, byte[] Hash);

    private static bool TryParse(string? encoded, out Parsed parsed)
    {
        parsed = default;
        var parts = (encoded ?? "").Split('$');
        if (parts.Length != 6 || parts[1] != "argon2id" || parts[2] != "v=19")
        {
            return false;
        }

        var costs = parts[3].Split(',');
        if (costs.Length != 3
            || !TryCost(costs[0], "m=", 8, 1024 * 1024, out var m)
            || !TryCost(costs[1], "t=", 1, 20, out var t)
            || !TryCost(costs[2], "p=", 1, 16, out var p))
        {
            return false;
        }

        try
        {
            var salt = Decode(parts[4]);
            var hash = Decode(parts[5]);
            if (salt.Length < 8 || hash.Length is < 16 or > 64)
            {
                return false;
            }

            parsed = new Parsed(m, t, p, salt, hash);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryCost(string text, string prefix, int min, int max, out int value)
    {
        value = 0;
        return text.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(text.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && value >= min && value <= max;
    }

    private static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=');

    private static byte[] Decode(string value) =>
        Convert.FromBase64String(value.PadRight((value.Length + 3) / 4 * 4, '='));
}
