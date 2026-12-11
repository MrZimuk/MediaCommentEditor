using System.Text;
using System.Text.RegularExpressions;
using MediaCommentEditor.Core.Metadata;

namespace MediaCommentEditor.Core.Services;

public sealed record FindReplaceOptions(
    string FindText,
    string ReplaceText,
    bool MatchCase = false,
    bool WholeWord = false,
    bool UseRegex = false);

public sealed record FindReplaceMatchResult(
    int MatchCount,
    string OriginalComment,
    string ReplacedComment,
    string BeforeSnippet,
    string AfterSnippet);

public static class CommentFindReplaceEngine
{
    private const int SnippetRadius = 36;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    public static bool TryCompile(
        FindReplaceOptions options,
        out Regex? regex,
        out string? errorMessage)
    {
        regex = null;
        errorMessage = null;

        string? normalizedFind = TiffExifCodec.NormalizeLineEndings(options.FindText);
        if (string.IsNullOrEmpty(normalizedFind))
        {
            errorMessage = "Enter text to find.";
            return false;
        }

        string core = options.UseRegex ? normalizedFind : Regex.Escape(normalizedFind);
        if (options.WholeWord)
        {
            core = $@"(?<!\w)(?:{core})(?!\w)";
        }

        RegexOptions regexOptions = RegexOptions.Multiline | RegexOptions.CultureInvariant;
        if (!options.MatchCase)
        {
            regexOptions |= RegexOptions.IgnoreCase;
        }

        try
        {
            regex = new Regex(core, regexOptions, RegexTimeout);
            return true;
        }
        catch (ArgumentException ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    public static FindReplaceMatchResult? Evaluate(
        string? comment,
        Regex regex,
        FindReplaceOptions options)
    {
        if (string.IsNullOrEmpty(comment))
        {
            return null;
        }

        string normalized = TiffExifCodec.NormalizeLineEndings(comment)!;
        MatchCollection matches = regex.Matches(normalized);
        if (matches.Count == 0)
        {
            return null;
        }

        string normalizedReplace = TiffExifCodec.NormalizeLineEndings(options.ReplaceText) ?? string.Empty;
        string replaced;
        if (options.UseRegex)
        {
            string unescapedReplace = UnescapeRegexReplacement(normalizedReplace);
            replaced = regex.Replace(normalized, unescapedReplace);
        }
        else
        {
            replaced = regex.Replace(normalized, _ => normalizedReplace);
        }

        Match first = matches[0];
        string firstReplacement = options.UseRegex
            ? first.Result(UnescapeRegexReplacement(normalizedReplace))
            : normalizedReplace;

        string beforeSnippet = BuildSnippet(normalized, first.Index, first.Length);
        string afterSnippet = BuildAfterSnippet(normalized, first.Index, first.Length, firstReplacement);

        return new FindReplaceMatchResult(
            matches.Count,
            normalized,
            replaced,
            beforeSnippet,
            afterSnippet);
    }

    private static string UnescapeRegexReplacement(string text)
    {
        if (!text.Contains('\\', StringComparison.Ordinal))
        {
            return text;
        }

        StringBuilder sb = new(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < text.Length)
            {
                char next = text[i + 1];
                switch (next)
                {
                    case 'n':
                        sb.Append('\n');
                        i++;
                        continue;
                    case 'r':
                        sb.Append('\n');
                        i++;
                        continue;
                    case 't':
                        sb.Append('\t');
                        i++;
                        continue;
                    case '\\':
                        sb.Append('\\');
                        i++;
                        continue;
                }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string BuildSnippet(string text, int matchIndex, int matchLength)
    {
        int start = Math.Max(0, matchIndex - SnippetRadius);
        int end = Math.Min(text.Length, matchIndex + matchLength + SnippetRadius);
        return FormatSnippetWindow(text[start..end], start > 0, end < text.Length);
    }

    private static string BuildAfterSnippet(
        string original,
        int firstMatchIndex,
        int firstMatchLength,
        string firstReplacement)
    {
        int prefixStart = Math.Max(0, firstMatchIndex - SnippetRadius);
        string prefix = original[prefixStart..firstMatchIndex];

        int suffixStart = firstMatchIndex + firstMatchLength;
        int suffixLen = Math.Min(SnippetRadius, original.Length - suffixStart);
        string suffix = suffixLen > 0 ? original.Substring(suffixStart, suffixLen) : string.Empty;

        string window = string.Concat(prefix, firstReplacement, suffix);
        return FormatSnippetWindow(window, prefixStart > 0, suffixStart + suffixLen < original.Length);
    }

    private static string FormatSnippetWindow(string window, bool hasLeadingEllipsis, bool hasTrailingEllipsis)
    {
        string singleLine = window.Replace('\n', '↵');
        return string.Concat(
            hasLeadingEllipsis ? "…" : string.Empty,
            singleLine,
            hasTrailingEllipsis ? "…" : string.Empty);
    }
}
