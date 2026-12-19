namespace EMailCP.Tests.Fakes;

public sealed class FakePop3Server : FakeServer
{
    public List<(string Uid, string Raw)> Mails { get; } = [];
    public bool SupportsTop { get; set; } = true;
    public bool SupportsUidl { get; set; } = true;

    public void Add(string uid, DateTimeOffset received, string subject, string body = "Hello from POP3", string extra = "") =>
        Mails.Add((uid, $"Received: from a by b; {received:r}\r\nDate: {received:r}\r\nFrom: Ann <ann@example.org>\r\n"
            + $"To: {User}\r\nSubject: {subject}\r\nMessage-ID: <{uid}@example.org>\r\n{extra}\r\n{body}\r\n"));

    protected override async Task ServeAsync(StreamReader reader, StreamWriter writer)
    {
        await writer.WriteLineAsync("+OK ready");
        while (await ReadAsync(reader) is { } line)
        {
            var parts = line.Split(' ');
            switch (parts[0].ToUpperInvariant())
            {
                case "CAPA":
                    await writer.WriteLineAsync("+OK\r\nUSER" + (SupportsTop ? "\r\nTOP" : "") + (SupportsUidl ? "\r\nUIDL" : "") + "\r\n.");
                    break;
                case "USER":
                    await writer.WriteLineAsync("+OK");
                    break;
                case "PASS":
                    await writer.WriteLineAsync(parts[1] == Password ? "+OK" : "-ERR wrong password");
                    break;
                case "STAT":
                    await writer.WriteLineAsync($"+OK {Mails.Count} {Mails.Sum(m => m.Raw.Length)}");
                    break;
                case "UIDL" when SupportsUidl:
                    await ListAsync(writer, parts, m => m.Uid);
                    break;
                case "LIST":
                    await ListAsync(writer, parts, m => $"{m.Raw.Length}");
                    break;
                case "TOP" when SupportsTop:
                    var raw = Mails[int.Parse(parts[1]) - 1].Raw;
                    await writer.WriteLineAsync("+OK\r\n" + raw[..(raw.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)] + ".");
                    break;
                case "RETR":
                    await writer.WriteLineAsync("+OK\r\n" + Mails[int.Parse(parts[1]) - 1].Raw + ".");
                    break;
                case "QUIT":
                    await writer.WriteLineAsync("+OK bye");
                    return;
                default:
                    await writer.WriteLineAsync("-ERR unknown");
                    break;
            }
        }
    }

    private async Task ListAsync(StreamWriter writer, string[] parts, Func<(string Uid, string Raw), string> value)
    {
        if (parts.Length > 1)
        {
            await writer.WriteLineAsync($"+OK {parts[1]} {value(Mails[int.Parse(parts[1]) - 1])}");
            return;
        }

        await writer.WriteLineAsync("+OK");
        for (var i = 0; i < Mails.Count; i++)
        {
            await writer.WriteLineAsync($"{i + 1} {value(Mails[i])}");
        }

        await writer.WriteLineAsync(".");
    }
}
