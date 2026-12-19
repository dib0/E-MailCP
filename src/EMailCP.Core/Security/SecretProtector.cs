using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace EMailCP.Core.Security;

/// <summary>Encrypts secrets that must be readable again: mailbox passwords and TOTP keys.</summary>
public interface ISecretProtector
{
    string Protect(string secret);

    /// <exception cref="SecretUnreadableException">The encryption keys no longer match the stored value.</exception>
    string Unprotect(string protectedSecret);
}

public sealed class SecretUnreadableException(Exception? inner = null) : Exception(
    "A stored secret could not be decrypted. The key folder was probably lost or replaced; enter the password again.", inner);

public sealed class SecretProtector : ISecretProtector
{
    private readonly IDataProtector _protector;

    public SecretProtector(IDataProtectionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _protector = provider.CreateProtector("EMailCP.Secrets.v1");
    }

    public string Protect(string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        return _protector.Protect(secret);
    }

    public string Unprotect(string protectedSecret)
    {
        ArgumentNullException.ThrowIfNull(protectedSecret);
        try
        {
            return _protector.Unprotect(protectedSecret);
        }
        catch (CryptographicException ex)
        {
            throw new SecretUnreadableException(ex);
        }
    }
}
