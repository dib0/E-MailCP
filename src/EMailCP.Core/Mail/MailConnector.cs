using EMailCP.Core.Data;
using EMailCP.Core.Security;
using EMailCP.Core.SignIn;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace EMailCP.Core.Mail;

/// <summary>Opens authenticated connections. The only place where mailbox passwords are decrypted.</summary>
public sealed class MailConnector(ISecretProtector protector, AccessTokens tokens)
{
    private const int NetworkTimeoutMs = 30_000;

    public Task<ImapClient> ImapAsync(MailAccount account, CancellationToken ct) =>
        IncomingAsync(new ImapClient(), account, ct);

    public Task<Pop3Client> Pop3Async(MailAccount account, CancellationToken ct) =>
        IncomingAsync(new Pop3Client(), account, ct);

    public Task<SmtpClient> SmtpAsync(MailAccount account, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (string.IsNullOrWhiteSpace(account.SmtpHost))
        {
            throw new MailRuleException("No outgoing (SMTP) server is configured for this account.");
        }

        // Without separate SMTP credentials, most providers use the same login for both directions.
        var useIncoming = string.IsNullOrWhiteSpace(account.SmtpUsername);
        return OpenAsync(new SmtpClient(), account.SmtpHost, account.SmtpPort, account.SmtpSecurity, account.LoginId,
            useIncoming ? account.IncomingUsername : account.SmtpUsername!,
            useIncoming ? account.IncomingPasswordProtected : account.SmtpPasswordProtected ?? "", ct);
    }

    /// <summary>Signs in to the incoming server and, when configured, the outgoing server. Throws on failure.</summary>
    public async Task TestAsync(MailAccount account, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        using (IMailService incoming = account.Protocol == IncomingProtocol.Pop3
            ? await Pop3Async(account, ct)
            : await ImapAsync(account, ct))
        {
            await incoming.DisconnectAsync(true, ct);
        }

        if (!string.IsNullOrWhiteSpace(account.SmtpHost))
        {
            using var smtp = await SmtpAsync(account, ct);
            await smtp.DisconnectAsync(true, ct);
        }
    }

    private Task<T> IncomingAsync<T>(T client, MailAccount account, CancellationToken ct)
        where T : MailService
    {
        ArgumentNullException.ThrowIfNull(account);
        return OpenAsync(client, account.IncomingHost, account.IncomingPort, account.IncomingSecurity, account.LoginId,
            account.IncomingUsername, account.IncomingPasswordProtected, ct);
    }

    private async Task<T> OpenAsync<T>(T client, string host, int port, ConnectionSecurity security, Guid? loginId,
        string username, string passwordProtected, CancellationToken ct)
        where T : MailService
    {
        try
        {
            client.Timeout = NetworkTimeoutMs;
            var secret = loginId is { } id ? await tokens.GetAsync(id, ct) : protector.Unprotect(passwordProtected);

            // Never "Auto" or "StartTlsWhenAvailable": those silently fall back to plain text.
            var options = security switch
            {
                ConnectionSecurity.Tls => SecureSocketOptions.SslOnConnect,
                ConnectionSecurity.StartTls => SecureSocketOptions.StartTls,
                ConnectionSecurity.None => SecureSocketOptions.None,
                _ => throw new ArgumentOutOfRangeException(nameof(security)),
            };
            await client.ConnectAsync(host, port, options, ct);
            if (loginId is null)
            {
                await client.AuthenticateAsync(username, secret, ct);
            }
            else
            {
                await client.AuthenticateAsync(new SaslMechanismOAuth2(username, secret), ct);
            }

            return client;
        }
        catch (AuthenticationException) when (loginId is not null)
        {
            client.Dispose();
            throw new MailRuleException("The mail server refused the sign-in. Check that IMAP is turned on for this mailbox, or sign in again.");
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}
