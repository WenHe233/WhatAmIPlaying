namespace WhatAmIPlaying.Core.Sanitization;

using System.Globalization;
using System.Text;

/// <summary>
/// Formats user-visible presence strings for Steam game_extra_info.
/// Enforces &lt;= 64 grapheme clusters and &lt;= 128 UTF-8 bytes without splitting CJK chars, surrogate pairs, or ZWJ emojis.
/// </summary>
public static class TextSanitizer
{
    public const int MaxGraphemeClusters = 64;
    public const int MaxUtf8Bytes = 128;
    private const string Ellipsis = "...";
    private const int EllipsisGraphemeCount = 3;
    private const int EllipsisUtf8Bytes = 3;

    public static string SanitizeForSteam(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string normalized = CleanControlAndWhitespace(raw);
        if (normalized.Length == 0)
            return string.Empty;

        int totalGraphemes = 0;
        int totalUtf8Bytes = Encoding.UTF8.GetByteCount(normalized);
        var counter = StringInfo.GetTextElementEnumerator(normalized);
        while (counter.MoveNext())
            totalGraphemes++;

        if (totalGraphemes <= MaxGraphemeClusters && totalUtf8Bytes <= MaxUtf8Bytes)
            return normalized;

        int maxPrefixGraphemes = MaxGraphemeClusters - EllipsisGraphemeCount;
        int maxPrefixBytes = MaxUtf8Bytes - EllipsisUtf8Bytes;

        var builder = new StringBuilder(Math.Min(normalized.Length, MaxUtf8Bytes));
        int graphemeCount = 0;
        int utf8Bytes = 0;

        var enumerator = StringInfo.GetTextElementEnumerator(normalized);
        while (enumerator.MoveNext())
        {
            string element = enumerator.GetTextElement();
            int elementBytes = Encoding.UTF8.GetByteCount(element);

            if (graphemeCount + 1 > maxPrefixGraphemes || utf8Bytes + elementBytes > maxPrefixBytes)
                break;

            builder.Append(element);
            graphemeCount++;
            utf8Bytes += elementBytes;
        }

        string prefix = builder.ToString().TrimEnd();
        return prefix.Length == 0 ? string.Empty : prefix + Ellipsis;
    }

    public static int GetUtf8ByteCount(string? text)
        => string.IsNullOrEmpty(text) ? 0 : Encoding.UTF8.GetByteCount(text);

    private static string CleanControlAndWhitespace(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        bool previousWasSpace = true; // Trim leading whitespace automatically

        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];

            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 < raw.Length && char.IsLowSurrogate(raw[i + 1]))
                {
                    int codePoint = char.ConvertToUtf32(ch, raw[i + 1]);
                    UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(codePoint);
                    if (cat is UnicodeCategory.Control or UnicodeCategory.Format)
                    {
                        i++;
                        continue;
                    }

                    sb.Append(ch);
                    sb.Append(raw[i + 1]);
                    previousWasSpace = false;
                    i++;
                }
                continue;
            }

            if (char.IsLowSurrogate(ch))
                continue;

            // Preserve ZWJ (U+200D) and Variation Selectors (U+FE0E, U+FE0F) for composite emoji rendering
            if (ch is '\u200D' or '\uFE0E' or '\uFE0F')
            {
                sb.Append(ch);
                previousWasSpace = false;
                continue;
            }

            // Strip BiDi override/isolate format characters outright to prevent spoofing
            if (ch is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069') or '\u200E' or '\u200F' or '\uFEFF')
                continue;

            if (ch is '\0' or '\r' or '\n' or '\t' || char.IsWhiteSpace(ch))
            {
                if (!previousWasSpace)
                {
                    sb.Append(' ');
                    previousWasSpace = true;
                }
                continue;
            }

            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                if (!previousWasSpace)
                {
                    sb.Append(' ');
                    previousWasSpace = true;
                }
                continue;
            }

            sb.Append(ch);
            previousWasSpace = false;
        }

        if (sb.Length > 0 && sb[^1] == ' ')
            sb.Length--;

        return sb.ToString();
    }
}
