using System.Net.Sockets;
using EMailCP.Core.Security;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace EMailCP.Core.Mail;

/// <summary>A refused request. The message is written for the end user and contains no internals.</summary>
public class RuleException(string message) : Exception(message);

/// <inheritdoc/>
public sealed class MailRuleException(string message) : RuleException(message);

public static class MailErrors
{
    /// <summary>Turns a low level failure into a short message that is safe to show and store.</summary>
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            RuleException or SecretUnreadableException => exception.Message,
            AuthenticationException => "The mail server refused the user name or password.",
            SslHandshakeException => "No secure connection: the server certificate is not trusted or TLS is not supported on this port.",
            FolderNotFoundException f => $"Folder \"{f.FolderName}\" does not exist on the server.",
            SocketException or IOException => "The mail server could not be reached. Check the host name and port.",
            OperationCanceledException or TimeoutException => "The mail server did not answer in time.",
            NotSupportedException => "The mail server does not support a required feature (for example STARTTLS or UIDL).",
            SmtpCommandException { ErrorCode: SmtpErrorCode.RecipientNotAccepted } s =>
                $"The mail server refused the recipient {s.Mailbox?.Address}.",
            CommandException or ProtocolException => "The mail server rejected the request.",
            _ => "Unexpected error. See the server log for details.",
        };
    }
}
