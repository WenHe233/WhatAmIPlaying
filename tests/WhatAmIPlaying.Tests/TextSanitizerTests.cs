namespace WhatAmIPlaying.Tests;

using System.Globalization;
using System.Text;
using WhatAmIPlaying.Core.Sanitization;
using Xunit;

public sealed class TextSanitizerTests
{
    [Fact]
    public void SanitizeForSteam_Cjk3ByteTruncation_StaysWithin128Utf8BytesWithEllipsis()
    {
        // 50 CJK chars = 150 UTF-8 bytes (> 128 bytes) even though grapheme count (50) <= 64
        string longCjk = new('原', 50);

        string sanitized = TextSanitizer.SanitizeForSteam(longCjk);
        int utf8Bytes = Encoding.UTF8.GetByteCount(sanitized);

        Assert.True(utf8Bytes <= TextSanitizer.MaxUtf8Bytes, $"Expected <= 128 bytes, got {utf8Bytes}.");
        Assert.EndsWith("...", sanitized, StringComparison.Ordinal);
        // Max prefix bytes = 125; floor(125 / 3) = 41 CJK chars (123 bytes) + 3 bytes "..." = 126 bytes
        Assert.Equal(new string('原', 41) + "...", sanitized);
        Assert.Equal(126, utf8Bytes);
    }

    [Fact]
    public void SanitizeForSteam_AsciiLongString_Enforces64GraphemeLimit()
    {
        string longAscii = new('A', 80);

        string sanitized = TextSanitizer.SanitizeForSteam(longAscii);

        Assert.Equal(new string('A', 61) + "...", sanitized);
        Assert.Equal(64, CountGraphemes(sanitized));
        Assert.Equal(64, TextSanitizer.GetUtf8ByteCount(sanitized));
    }

    [Fact]
    public void SanitizeForSteam_PreservesZwjCompositeEmojisWithoutBrokenSurrogates()
    {
        // Family emoji 👨‍👩‍👧‍👦 is 25 UTF-8 bytes, 1 grapheme cluster (4 emoji code points + 3 ZWJ)
        const string familyEmoji = "👨\u200D👩\u200D👧\u200D👦";
        const string rainbowFlag = "🏳\uFE0F\u200D🌈";
        string shortInput = $"🎵 {familyEmoji} {rainbowFlag} Playing";

        string shortResult = TextSanitizer.SanitizeForSteam(shortInput);
        Assert.Equal(shortInput, shortResult);
        Assert.Contains('\u200D', shortResult);
        Assert.Contains('\uFE0F', shortResult);

        // Repeat 6 family emojis = 6 * 25 = 150 UTF-8 bytes (> 128 bytes)
        string repeated = string.Concat(Enumerable.Repeat(familyEmoji, 6));
        string truncated = TextSanitizer.SanitizeForSteam(repeated);

        Assert.True(Encoding.UTF8.GetByteCount(truncated) <= TextSanitizer.MaxUtf8Bytes);
        Assert.EndsWith("...", truncated, StringComparison.Ordinal);
        // 5 * 25 = 125 bytes + 3 bytes "..." = 128 bytes exact! Zero split clusters!
        Assert.Equal(string.Concat(Enumerable.Repeat(familyEmoji, 5)) + "...", truncated);
        Assert.Equal(128, Encoding.UTF8.GetByteCount(truncated));
        AssertAllSurrogatesBalanced(truncated);
    }

    [Fact]
    public void SanitizeForSteam_StripsControlAndBidiCharsAndCollapsesWhitespace()
    {
        string raw = "  \t\0Hello\r\n\u202EWorld\u0007\u200F  \t  Test\uFEFF\n  ";

        string sanitized = TextSanitizer.SanitizeForSteam(raw);

        Assert.Equal("Hello World Test", sanitized);
        Assert.DoesNotContain('\0', sanitized);
        Assert.DoesNotContain('\r', sanitized);
        Assert.DoesNotContain('\n', sanitized);
        Assert.DoesNotContain('\t', sanitized);
        Assert.DoesNotContain('\u202E', sanitized);
        Assert.DoesNotContain('\u200F', sanitized);
        Assert.DoesNotContain('\uFEFF', sanitized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \t\r\n  ")]
    [InlineData("\0\u202E\uFEFF")]
    public void SanitizeForSteam_NullWhitespaceOrControlOnly_ReturnsEmpty(string? input)
    {
        Assert.Equal(string.Empty, TextSanitizer.SanitizeForSteam(input));
    }

    private static int CountGraphemes(string text)
    {
        int count = 0;
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
            count++;
        return count;
    }

    private static void AssertAllSurrogatesBalanced(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                Assert.True(i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]),
                    $"Unpaired high surrogate at index {i}.");
                i++;
            }
            else
            {
                Assert.False(char.IsLowSurrogate(text[i]), $"Unpaired low surrogate at index {i}.");
            }
        }
    }
}
