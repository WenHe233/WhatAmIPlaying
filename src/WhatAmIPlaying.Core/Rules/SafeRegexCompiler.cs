namespace WhatAmIPlaying.Core.Rules;

using System.Text.RegularExpressions;

public enum RegexValidationError : byte
{
    None = 0,
    PatternTooLong = 1,
    TooManyCaptureGroups = 2,
    UnsupportedNonBacktracking = 3,
    InvalidSyntax = 4
}

/// <summary>
/// Linear-time ReDoS-immune regex compiler backed by .NET RegexOptions.NonBacktracking + 50ms timeout
/// (&gt;3x Windows 15.625ms Environment.TickCount quantum to prevent spurious timeout false positives).
/// Enforces pattern length &lt;= 256 and capture group count &lt;= 5.
/// </summary>
public sealed class SafeRegexCompiler
{
    public const int MaxPatternLength = 256;
    public const int MaxCaptureGroups = 5;
    public const int MaxInputLength = 512;
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(50);

    private readonly Lock _cacheLock = new();
    private readonly Dictionary<(string Pattern, bool IgnoreCase), Regex> _cache = new();
    private const int MaxCacheEntries = 256;

    public (Regex? Compiled, RegexValidationError Error, string? UserMessage) TryCompile(string pattern, bool ignoreCase = true)
    {
        if (string.IsNullOrEmpty(pattern) || pattern.Length > MaxPatternLength)
            return (null, RegexValidationError.PatternTooLong, $"Pattern must be 1..{MaxPatternLength} characters.");

        var key = (pattern, ignoreCase);
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out Regex? hit))
                return (hit, RegexValidationError.None, null);
        }

        try
        {
            var options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant
                          | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
            var regex = new Regex(pattern, options, MatchTimeout);

            if (regex.GetGroupNumbers().Length - 1 > MaxCaptureGroups)
            {
                return (null, RegexValidationError.TooManyCaptureGroups,
                    $"At most {MaxCaptureGroups} capture groups are allowed.");
            }

            lock (_cacheLock)
            {
                if (_cache.Count >= MaxCacheEntries)
                    _cache.Clear();
                _cache[key] = regex;
            }

            return (regex, RegexValidationError.None, null);
        }
        catch (NotSupportedException)
        {
            return (null, RegexValidationError.UnsupportedNonBacktracking,
                "Lookarounds, backreferences, and atomic groups are disabled to guarantee ReDoS safety.");
        }
        catch (RegexParseException ex)
        {
            return (null, RegexValidationError.InvalidSyntax, ex.Message);
        }
        catch (ArgumentException ex)
        {
            return (null, RegexValidationError.UnsupportedNonBacktracking, ex.Message);
        }
    }

    public static bool TryMatchSafe(Regex regex, string input, out Match? match)
        => TryMatchSafe(regex, input, out match, out _);

    public static bool TryMatchSafe(Regex regex, string input, out Match? match, out bool timedOut)
    {
        timedOut = false;
        string bounded = input.Length > MaxInputLength ? input[..MaxInputLength] : input;
        try
        {
            match = regex.Match(bounded);
            return match.Success;
        }
        catch (RegexMatchTimeoutException)
        {
            match = null;
            timedOut = true;
            return false;
        }
    }
}
