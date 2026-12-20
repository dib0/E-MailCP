using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace EMailCP.Tests.Fakes;

public sealed record FakeImapMail(uint Uid, DateTimeOffset Received, string Subject)
{
    public bool Seen { get; set; }
    public string Body { get; init; } = "Hello from IMAP";
    public bool Html { get; init; }
    public bool Attachment { get; init; }
    public string FileName { get; init; } = "invoice.pdf";
    public string FileType { get; init; } = "application/pdf";
    public string FileContent { get; init; } = "%PDF-fake";
    public int FileOctets { get; init; } = 1234;
    public bool Empty { get; init; }
    public bool Damaged { get; init; }
    public int? ClaimedOctets { get; init; }

    public string Structure()
    {
        var text = $"(\"TEXT\" \"{(Html ? "HTML" : "PLAIN")}\" (\"CHARSET\" \"utf-8\") NIL NIL \"8BIT\" {ClaimedOctets ?? Body.Length} 1 NIL NIL NIL NIL)";
        if (Empty)
        {
            return "(\"APPLICATION\" \"PDF\" (\"NAME\" \"only.pdf\") NIL NIL \"BASE64\" 10 NIL (\"ATTACHMENT\" (\"FILENAME\" \"only.pdf\")) NIL NIL)";
        }

        return Attachment
            ? $"({text}(\"{FileType.Split('/')[0]}\" \"{FileType.Split('/')[1]}\" (\"NAME\" \"{FileName}\") NIL NIL \"BASE64\" {FileOctets} {(FileType.StartsWith("text/", StringComparison.Ordinal) ? "1 " : "")}NIL (\"ATTACHMENT\" (\"FILENAME\" \"{FileName}\")) NIL NIL) \"MIXED\" (\"BOUNDARY\" \"x\") NIL NIL NIL)"
            : text;
    }
}

/// <summary>Understands just enough IMAP for a read-only client, and refuses every command that could change existing mail.</summary>
public sealed partial class FakeImapServer : FakeServer
{
    public Dictionary<string, List<FakeImapMail>> Folders { get; } =
        new(StringComparer.OrdinalIgnoreCase) { ["INBOX"] = [] };

    /// <summary>Tells the purpose of a folder (RFC 6154), by folder name. Empty: the server does not support that.</summary>
    public Dictionary<string, string> SpecialUse { get; } = [];
    public ConcurrentQueue<(string Folder, string Flags, string Message)> Appended { get; } = new();

    private string Capabilities => "IMAP4rev1 AUTH=PLAIN AUTH=XOAUTH2 SASL-IR" + (SpecialUse.Count > 0 ? " SPECIAL-USE" : "");

    public uint UidValidity { get; set; } = 7;
    public List<FakeImapMail> Inbox => Folders["INBOX"];

    protected override async Task ServeAsync(StreamReader reader, StreamWriter writer)
    {
        List<FakeImapMail> open = [];
        await writer.WriteLineAsync($"* OK [CAPABILITY {Capabilities}] ready");
        while (await ReadAsync(reader) is { } line)
        {
            var split = line.Split(' ', 3);
            var (tag, verb, rest) = (split[0], split[1].ToUpperInvariant(), split.Length > 2 ? split[2] : "");
            if (verb == "UID")
            {
                var sub = rest.Split(' ', 2);
                (verb, rest) = ("UID " + sub[0].ToUpperInvariant(), sub[1]);
            }

            switch (verb)
            {
                case "CAPABILITY":
                    await writer.WriteLineAsync($"* CAPABILITY {Capabilities}");
                    break;
                case "AUTHENTICATE":
                    if (!IsValidPlainLogin(rest.Split(' ')[1]))
                    {
                        await writer.WriteLineAsync($"{tag} NO [AUTHENTICATIONFAILED] refused");
                        continue;
                    }

                    break;
                case "LIST":
                    var pattern = rest.Split(' ')[^1].Trim('"');
                    foreach (var name in Folders.Keys.Where(k => pattern is "*" or "%" || k.Equals(pattern, StringComparison.OrdinalIgnoreCase)))
                    {
                        await writer.WriteLineAsync($"* LIST (\\HasNoChildren{(SpecialUse.TryGetValue(name, out var use) ? " " + use : "")}) \"/\" \"{name}\"");
                    }

                    break;
                case "APPEND":
                    var append = AppendArguments().Match(rest);
                    await writer.WriteLineAsync("+ go ahead");
                    var content = new char[int.Parse(append.Groups[3].Value, CultureInfo.InvariantCulture)];
                    await reader.ReadBlockAsync(content);
                    await reader.ReadLineAsync();
                    Appended.Enqueue((append.Groups[1].Value, append.Groups[2].Value, new string(content)));
                    break;
                case "EXAMINE":
                    open = Folders[rest.Split(" (")[0].Trim('"')];
                    await writer.WriteLineAsync($"* FLAGS (\\Seen)\r\n* {open.Count} EXISTS\r\n* 0 RECENT\r\n* OK [UIDVALIDITY {UidValidity}] ok\r\n* OK [UIDNEXT 999] ok");
                    await writer.WriteLineAsync($"{tag} OK [READ-ONLY] done");
                    continue;
                case "UID SEARCH":
                    var since = DateTime.ParseExact(SinceDate().Match(rest).Groups[1].Value, "d-MMM-yyyy", CultureInfo.InvariantCulture);
                    var hits = open.Where(m => m.Received.UtcDateTime.Date >= since).Select(m => m.Uid);
                    await writer.WriteLineAsync($"* SEARCH {string.Join(' ', hits)}".TrimEnd());
                    break;
                case "UID FETCH":
                    var set = rest.Split(' ', 2);
                    foreach (var mail in open.Where(m => InSet(set[0], m.Uid)).ToList())
                    {
                        await writer.WriteAsync($"* {open.IndexOf(mail) + 1} FETCH ({Items(mail, set[1])})\r\n");
                    }

                    break;
                case "CLOSE" or "UNSELECT" or "NOOP":
                    break;
                case "LOGOUT":
                    await writer.WriteLineAsync($"* BYE\r\n{tag} OK bye");
                    return;
                default:
                    await writer.WriteLineAsync($"{tag} BAD not supported: {verb}");
                    continue;
            }

            await writer.WriteLineAsync($"{tag} OK done");
        }
    }

    private static string Items(FakeImapMail mail, string request)
    {
        var items = new List<string> { $"UID {mail.Uid}" };
        if (request.Contains("FLAGS", StringComparison.Ordinal))
        {
            items.Add(mail.Seen ? "FLAGS (\\Seen)" : "FLAGS ()");
        }

        if (request.Contains("INTERNALDATE", StringComparison.Ordinal))
        {
            items.Add($"INTERNALDATE \"{mail.Received.UtcDateTime.ToString("dd-MMM-yyyy HH:mm:ss", CultureInfo.InvariantCulture)} +0000\"");
        }

        if (request.Contains("RFC822.SIZE", StringComparison.Ordinal))
        {
            items.Add("RFC822.SIZE 2048");
        }

        if (request.Contains("ENVELOPE", StringComparison.Ordinal))
        {
            const string ann = "((\"Ann\" NIL \"ann\" \"example.org\"))";
            items.Add($"ENVELOPE (\"{mail.Received:r}\" \"{mail.Subject}\" {ann} {ann} ((NIL NIL \"replies\" \"example.org\")) "
                + $"((NIL NIL \"user\" \"example.com\")) NIL NIL NIL \"<{mail.Uid}@example.org>\")");
        }

        if (request.Contains("BODYSTRUCTURE", StringComparison.Ordinal))
        {
            items.Add("BODYSTRUCTURE " + mail.Structure());
        }

        foreach (var section in BodySections().Matches(request).Select(m => m.Groups[1].Value))
        {
            var mime = mail.Damaged ? "no headers here" : $"Content-Type: text/{(mail.Html ? "html" : "plain")}; charset=utf-8\r\n\r\n";
            var text = Latin1.GetString(Encoding.UTF8.GetBytes(mail.Body));
            var content = section switch
            {
                "2.MIME" => $"Content-Type: {mail.FileType}; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n",
                "2" => Convert.ToBase64String(Encoding.UTF8.GetBytes(mail.FileContent)),
                "" => mime + text,
                _ when section.StartsWith("HEADER.FIELDS", StringComparison.Ordinal) => "References: <root@example.org>\r\n\r\n",
                _ when section.EndsWith("MIME", StringComparison.Ordinal) || section == "HEADER" => mime,
                _ => text,
            };
            items.Add($"BODY[{section}] {{{content.Length}}}\r\n{content}");
        }

        return string.Join(' ', items);
    }

    private static bool InSet(string set, uint uid) => set.Split(',').Any(range =>
    {
        var ends = range.Split(':').Select(uint.Parse).ToArray();
        return uid >= ends.Min() && uid <= ends.Max();
    });

    [GeneratedRegex("^\"?([^\"]+?)\"? \\(([^)]*)\\).*\\{(\\d+)\\}$")]
    private static partial Regex AppendArguments();

    [GeneratedRegex("SINCE \"?([0-9]+-[A-Za-z]+-[0-9]+)")]
    private static partial Regex SinceDate();

    [GeneratedRegex(@"BODY(?:\.PEEK)?\[([^\]]*)\]")]
    private static partial Regex BodySections();
}
