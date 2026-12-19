using System.Text;
using System.Text.RegularExpressions;
using MimeKit.Text;

namespace EMailCP.Core.Mail;

/// <summary>Reduces an HTML mail to readable text. The result is data for an AI model and is never rendered as HTML.</summary>
public static partial class HtmlToText
{
    public static string Convert(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return "";
        }

        var output = new StringBuilder();
        var tokenizer = new HtmlTokenizer(new StringReader(html)) { DecodeCharacterReferences = true };
        HtmlTagId? skipUntil = null;
        string? href = null;

        while (tokenizer.ReadNextToken(out var token))
        {
            if (token is HtmlTagToken tag)
            {
                if (skipUntil is not null)
                {
                    skipUntil = tag.IsEndTag && tag.Id == skipUntil ? null : skipUntil;
                    continue;
                }

                switch (tag.Id)
                {
                    case HtmlTagId.Script or HtmlTagId.Style or HtmlTagId.Title when !tag.IsEndTag && !tag.IsEmptyElement:
                        skipUntil = tag.Id;
                        break;
                    case HtmlTagId.Br or HtmlTagId.P or HtmlTagId.Div or HtmlTagId.TR or HtmlTagId.LI
                        or HtmlTagId.H1 or HtmlTagId.H2 or HtmlTagId.H3 or HtmlTagId.H4 or HtmlTagId.Table:
                        output.Append('\n');
                        break;
                    case HtmlTagId.TD or HtmlTagId.TH when tag.IsEndTag:
                        output.Append(' ');
                        break;
                    case HtmlTagId.A when !tag.IsEndTag:
                        href = tag.Attributes.FirstOrDefault(a => a.Id == HtmlAttributeId.Href)?.Value;
                        break;
                    case HtmlTagId.A:
                        if (href is not null && href.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        {
                            output.Append(" (").Append(href).Append(')');
                        }

                        href = null;
                        break;
                }
            }
            else if (skipUntil is null && token.Kind == HtmlTokenKind.Data && token is HtmlDataToken data)
            {
                output.Append(Whitespace().Replace(data.Data, " "));
            }
        }

        var lines = output.ToString().Split('\n').Select(l => Whitespace().Replace(l, " ").Trim());
        return BlankLines().Replace(string.Join('\n', lines), "\n\n").Trim();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankLines();
}
