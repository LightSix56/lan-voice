using System.Text;
using System.Text.RegularExpressions;

namespace LanVoice.Core.Protocol;

public enum MarkupKind
{
    Text,
    Bold,
    Italic,
    Underline,
    Strike,
    Code,
    CodeBlock,
    Spoiler,
    Link,
    Mention
}

public sealed record MarkupSpan(MarkupKind Kind, string Text);

/// <summary>
/// Discord-style chat formatting (no nesting): **bold**, *italic* / _italic_, __underline__, ~~strike~~,
/// `code`, ```code block```, ||spoiler||, http(s) links and @mentions of room participants.
/// </summary>
public static partial class ChatMarkup
{
    [GeneratedRegex(@"```(?:[a-zA-Z0-9+#-]{0,20}\n)?(?<cb>[\s\S]+?)```|`(?<c>[^`\n]+)`|\|\|(?<sp>[\s\S]+?)\|\||\*\*(?<b>[^\n]+?)\*\*|__(?<u>[^\n]+?)__|~~(?<s>[^\n]+?)~~|(?<![\w*])\*(?<i>[^\s*][^*\n]*?)\*(?![\w*])|(?<![\w_])_(?<i2>[^\s_][^_\n]*?)_(?![\w_])|(?<url>https?://[^\s<>""']+[^\s<>""'.,;:!?)\]])", RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();

    public static IReadOnlyList<MarkupSpan> Parse(string? text, IEnumerable<string>? mentionableNames = null)
    {
        var result = new List<MarkupSpan>();
        if (string.IsNullOrEmpty(text))
            return result;

        var names = (mentionableNames ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(n => n.Length) // longest first: "@Аня Петрова" before "@Аня"
            .ToList();

        int pos = 0;
        foreach (Match m in TokenRegex().Matches(text))
        {
            if (m.Index > pos)
                AddTextWithMentions(result, text[pos..m.Index], names);

            if (m.Groups["cb"].Success) result.Add(new(MarkupKind.CodeBlock, m.Groups["cb"].Value.TrimEnd('\n')));
            else if (m.Groups["c"].Success) result.Add(new(MarkupKind.Code, m.Groups["c"].Value));
            else if (m.Groups["sp"].Success) result.Add(new(MarkupKind.Spoiler, m.Groups["sp"].Value));
            else if (m.Groups["b"].Success) result.Add(new(MarkupKind.Bold, m.Groups["b"].Value));
            else if (m.Groups["u"].Success) result.Add(new(MarkupKind.Underline, m.Groups["u"].Value));
            else if (m.Groups["s"].Success) result.Add(new(MarkupKind.Strike, m.Groups["s"].Value));
            else if (m.Groups["i"].Success) result.Add(new(MarkupKind.Italic, m.Groups["i"].Value));
            else if (m.Groups["i2"].Success) result.Add(new(MarkupKind.Italic, m.Groups["i2"].Value));
            else if (m.Groups["url"].Success) result.Add(new(MarkupKind.Link, m.Groups["url"].Value));

            pos = m.Index + m.Length;
        }

        if (pos < text.Length)
            AddTextWithMentions(result, text[pos..], names);

        return result;
    }

    /// <summary>True if the text mentions <paramref name="nickname"/> (@nick, case-insensitive) or @everyone/@все.</summary>
    public static bool Mentions(string? text, string nickname)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        if (text.Contains("@everyone", StringComparison.OrdinalIgnoreCase) || text.Contains("@все", StringComparison.OrdinalIgnoreCase))
            return true;
        return !string.IsNullOrWhiteSpace(nickname) && Parse(text, [nickname]).Any(s =>
            s.Kind == MarkupKind.Mention && string.Equals(s.Text, "@" + nickname, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Plain text without markup characters (for reply previews and notifications).</summary>
    public static string ToPlainText(string? text, int maxLength = 120)
    {
        var sb = new StringBuilder();
        foreach (var span in Parse(text))
            sb.Append(span.Kind == MarkupKind.Spoiler ? "▒▒▒" : span.Text);
        string plain = sb.ToString().Replace('\n', ' ').Trim();
        return plain.Length <= maxLength ? plain : plain[..maxLength].TrimEnd() + "…";
    }

    private static void AddTextWithMentions(List<MarkupSpan> result, string text, List<string> names)
    {
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '@' || (i > 0 && char.IsLetterOrDigit(text[i - 1])))
                continue;

            string? hit = null;
            foreach (var special in new[] { "everyone", "все" })
            {
                if (MatchesAt(text, i + 1, special))
                {
                    hit = special;
                    break;
                }
            }
            hit ??= names.FirstOrDefault(n => MatchesAt(text, i + 1, n));
            if (hit == null)
                continue;

            if (i > start)
                result.Add(new(MarkupKind.Text, text[start..i]));
            result.Add(new(MarkupKind.Mention, "@" + text.Substring(i + 1, hit.Length)));
            start = i + 1 + hit.Length;
            i = start - 1;
        }

        if (start < text.Length)
            result.Add(new(MarkupKind.Text, text[start..]));
    }

    private static bool MatchesAt(string text, int index, string name)
    {
        if (index + name.Length > text.Length)
            return false;
        if (string.Compare(text, index, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) != 0)
            return false;
        int end = index + name.Length;
        return end == text.Length || !char.IsLetterOrDigit(text[end]);
    }
}
