using System.Text;

namespace EMailCP.Core.Dav;

/// <param name="Label">For example home, work or cell. Empty when the card does not say.</param>
public sealed record ContactDetail(string Label, string Value);

public sealed record Contact
{
    public string AddressBook { get; init; } = "";
    public string Name { get; init; } = "";
    public string Organization { get; init; } = "";
    public string JobTitle { get; init; } = "";
    public string Birthday { get; init; } = "";
    public string Note { get; init; } = "";
    public IReadOnlyList<ContactDetail> Emails { get; init; } = [];
    public IReadOnlyList<ContactDetail> Phones { get; init; } = [];
    public IReadOnlyList<ContactDetail> Addresses { get; init; } = [];
}

/// <summary>Reads the useful part of a vCard (RFC 2426 and 6350). Everything else, such as photos, is skipped.</summary>
internal static class VCard
{
    private const int MaxDetails = 50;

    /// <summary>Null when there is no card in the text.</summary>
    public static Contact? TryParse(string text)
    {
        var (emails, phones, addresses) = (new List<ContactDetail>(), new List<ContactDetail>(), new List<ContactDetail>());
        var single = new Dictionary<string, string>();
        var inCard = false;
        foreach (var line in Unfold(text))
        {
            if (Split(line) is not { } property)
            {
                continue;
            }

            var (name, label, value) = property;
            switch (name)
            {
                case "BEGIN":
                    inCard = true;
                    break;
                case "EMAIL":
                    Add(emails, label, Plain(value));
                    break;
                case "TEL":
                    Add(phones, label, Plain(value.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) ? value[4..] : value));
                    break;
                case "ADR":
                    Add(addresses, label, Join(value, ", "));
                    break;
                case "N":
                    single.TryAdd(name, PersonName(value));
                    break;
                case "ORG":
                    single.TryAdd(name, Join(value, ", "));
                    break;
                case "FN" or "TITLE" or "BDAY" or "NOTE":
                    single.TryAdd(name, Plain(value));
                    break;
            }
        }

        string Get(string name) => single.GetValueOrDefault(name, "");
        return !inCard ? null : new Contact
        {
            Name = Get("FN").Length > 0 ? Get("FN") : Get("N").Length > 0 ? Get("N") : Get("ORG"),
            Organization = Get("ORG"),
            JobTitle = Get("TITLE"),
            Birthday = Get("BDAY"),
            Note = Get("NOTE"),
            Emails = emails,
            Phones = phones,
            Addresses = addresses,
        };
    }

    private static void Add(List<ContactDetail> list, string label, string value)
    {
        if (value.Length > 0 && list.Count < MaxDetails)
        {
            list.Add(new ContactDetail(label, value));
        }
    }

    /// <summary>A line that starts with white space continues the line before it.</summary>
    private static List<string> Unfold(string text)
    {
        var lines = new List<StringBuilder>();
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.Length > 0 && line[0] is ' ' or '\t' && lines.Count > 0)
            {
                lines[^1].Append(line, 1, line.Length - 1);
            }
            else
            {
                lines.Add(new StringBuilder(line));
            }
        }

        return lines.ConvertAll(l => l.ToString());
    }

    /// <summary>Takes "item1.TEL;TYPE=home,voice:123" apart into TEL, home and 123.</summary>
    private static (string Name, string Label, string Value)? Split(string line)
    {
        var quoted = false;
        var colon = -1;
        for (var i = 0; i < line.Length && colon < 0; i++)
        {
            quoted ^= line[i] == '"';
            colon = line[i] == ':' && !quoted ? i : -1;
        }

        if (colon < 1)
        {
            return null;
        }

        var parts = line[..colon].Split(';');
        var types = parts.Skip(1)
            .Where(p => p.StartsWith("TYPE=", StringComparison.OrdinalIgnoreCase))
            .SelectMany(p => p[5..].Trim('"').Split(',')).Select(t => t.ToLowerInvariant())
            .Where(t => t is "home" or "work" or "cell" or "fax").Distinct();
        return (parts[0][(parts[0].LastIndexOf('.') + 1)..].ToUpperInvariant(), string.Join(' ', types), line[(colon + 1)..]);
    }

    /// <summary>The parts are: family name, first name, other names, prefix, suffix.</summary>
    private static string PersonName(string value)
    {
        var parts = Fields(value);
        return string.Join(' ', new[] { 3, 1, 2, 0, 4 }.Where(i => i < parts.Count).Select(i => parts[i]).Where(p => p.Length > 0));
    }

    private static string Join(string value, string separator) => string.Join(separator, Fields(value).Where(p => p.Length > 0));

    private static string Plain(string value) => Read(value, splits: false)[0];

    private static List<string> Fields(string value) => Read(value, splits: true);

    private static List<string> Read(string value, bool splits)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                i++;
                current.Append(value[i] is 'n' or 'N' ? '\n' : value[i]);
            }
            else if (splits && value[i] == ';')
            {
                fields.Add(current.ToString().Trim());
                current.Clear();
            }
            else
            {
                current.Append(value[i]);
            }
        }

        fields.Add(current.ToString().Trim());
        return fields;
    }
}
