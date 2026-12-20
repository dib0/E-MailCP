using System.Collections.Concurrent;
using System.Text;

namespace EMailCP.Tests.Fakes;

public sealed class FakeSmtpServer : FakeServer
{
    public ConcurrentQueue<string> Messages { get; } = new();
    public string RejectRecipient { get; set; } = "";
    public bool DropAfterData { get; set; }

    protected override async Task ServeAsync(StreamReader reader, StreamWriter writer)
    {
        await writer.WriteLineAsync("220 fake ESMTP");
        while (await ReadAsync(reader) is { } line)
        {
            var verb = line.Split(' ')[0].ToUpperInvariant();
            switch (verb)
            {
                case "EHLO":
                    await writer.WriteLineAsync("250-fake\r\n250-AUTH PLAIN XOAUTH2\r\n250 8BITMIME");
                    break;
                case "AUTH":
                    await writer.WriteLineAsync(IsValidPlainLogin(line.Split(' ')[2]) ? "235 ok" : "535 refused");
                    break;
                case "RCPT" when RejectRecipient.Length > 0 && line.Contains(RejectRecipient, StringComparison.Ordinal):
                    await writer.WriteLineAsync("550 unknown user");
                    break;
                case "DATA":
                    await writer.WriteLineAsync("354 go");
                    var text = new StringBuilder();
                    while (await reader.ReadLineAsync() is { } data && data != ".")
                    {
                        text.Append(data).Append('\n');
                    }

                    Messages.Enqueue(text.ToString());
                    await writer.WriteLineAsync("250 queued");
                    if (DropAfterData)
                    {
                        return;
                    }

                    break;
                case "QUIT":
                    await writer.WriteLineAsync("221 bye");
                    return;
                default:
                    await writer.WriteLineAsync("250 ok");
                    break;
            }
        }
    }
}
