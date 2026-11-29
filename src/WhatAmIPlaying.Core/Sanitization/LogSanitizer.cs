namespace WhatAmIPlaying.Core.Sanitization;

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using WhatAmIPlaying.Core.Domain;

/// <summary>
/// Privacy-preserving diagnostic scrubber and text summarizer ([P1-7], [P1-9]).
/// Uses strictly linear-time RegexOptions.NonBacktracking with MatchEvaluator (zero lookaheads).
/// </summary>
public static partial class LogSanitizer
{
    private static readonly byte[] ProcessSalt = CreateProcessSalt();

    private static byte[] CreateProcessSalt()
    {
        byte[] salt = new byte[16];
        RandomNumberGenerator.Fill(salt);
        return salt;
    }

    /// <summary>
    /// Replaces user-visible game/song/window titles with a session-correlatable, non-reversible hash token.
    /// </summary>
    public static string SummarizePrivateText(PriorityTier tier, string? text)
    {
        if (string.IsNullOrEmpty(text))
            return $"<redacted:tier={(int)tier},len=0,sha8=00000000>";

        int utf8Len = Encoding.UTF8.GetByteCount(text);
        byte[] buffer = new byte[ProcessSalt.Length + utf8Len];
        Buffer.BlockCopy(ProcessSalt, 0, buffer, 0, ProcessSalt.Length);
        Encoding.UTF8.GetBytes(text, buffer.AsSpan(ProcessSalt.Length));

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(buffer, hash);
        string sha8 = Convert.ToHexStringLower(hash[..4]);

        return $"<redacted:tier={(int)tier},len={text.Length},sha8={sha8}>";
    }

    // All LogSanitizer patterns use RegexOptions.NonBacktracking (guaranteed linear-time O(n), immune to ReDoS).
    // Use a 2000ms timeout ceiling so cold-start Android Mono JIT/GC pauses (40-70ms) and large 500-event report
    // exports never trigger spurious RegexMatchTimeoutException.
    [GeneratedRegex(
        @"eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(
        @"(github_pat_[A-Za-z0-9_]{20,}|gh[opusr]_[A-Za-z0-9]{20,}|glpat-[A-Za-z0-9_-]{20,})",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex PatRegex();

    [GeneratedRegex(
        @"(authorization\s*[:=]\s*|basic\s+|bearer\s+)[A-Za-z0-9+/=._-]{12,}",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex AuthHeaderRegex();

    [GeneratedRegex(
        @"https?://[^:@/\s]+:[^@/\s]+@",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex EmbeddedUrlCredsRegex();

    [GeneratedRegex(
        @"gist\.github\.com/[^/\s]+/[0-9a-fA-F]{16,}",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex SecretGistUrlRegex();

    // [P1-9] NonBacktracking does not allow negative lookahead (?!...); filter public allowlist in MatchEvaluator!
    [GeneratedRegex(
        @"https://[^\s/""'<>]+/[^\s""'<>]*",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex HttpsUrlRegex();

    [GeneratedRegex(
        @"\b7656119\d{10}\b",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex SteamId64Regex();

    [GeneratedRegex(
        @"\b(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\b",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex Ipv4Regex();

    [GeneratedRegex(
        @"::ffff:(?:\d{1,3}\.){3}\d{1,3}|(?:[0-9a-fA-F]{1,4}:){1,7}:(?:[0-9a-fA-F]{1,4}(?::[0-9a-fA-F]{1,4})*)?|::(?:[0-9a-fA-F]{1,4}(?::[0-9a-fA-F]{1,4})*)\b|(?:[0-9a-fA-F]{1,4}:){3,7}[0-9a-fA-F]{1,4}",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex Ipv6Regex();

    [GeneratedRegex(
        @"([a-z]:\\users\\[^\\\s""']+|/home/[^/\s""']+|hsperfdata_[^\\/\s""']+)",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex UserPathRegex();

    public static string ScrubForExport(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        try
        {
            string s = raw;
            s = JwtRegex().Replace(s, "[REDACTED_JWT]");
            s = PatRegex().Replace(s, "[REDACTED_TOKEN]");
            s = AuthHeaderRegex().Replace(s, "[REDACTED_AUTH]");
            s = EmbeddedUrlCredsRegex().Replace(s, "https://[REDACTED_CRED]@");
            s = SecretGistUrlRegex().Replace(s, "gist.github.com/[REDACTED_GIST]");
            s = HttpsUrlRegex().Replace(s, static m => IsAllowlistedPublicUrl(m.Value) ? m.Value : "https://[REDACTED_HOST]/...");
            s = SteamId64Regex().Replace(s, "[REDACTED_STEAMID]");
            s = Ipv6Regex().Replace(s, "[REDACTED_IP]");
            s = Ipv4Regex().Replace(s, "[REDACTED_IP]");
            s = UserPathRegex().Replace(s, "[REDACTED_USER_PATH]");
            return s;
        }
        catch (RegexMatchTimeoutException)
        {
            // Fail closed: never expose unscrubbed input and never disrupt caller control flow.
            return "[REDACTED_SCRUB_TIMEOUT]";
        }
    }

    private static bool IsAllowlistedPublicUrl(string url)
    {
        return url.StartsWith("https://api.steampowered.com/", StringComparison.OrdinalIgnoreCase)
               || url.StartsWith("https://github.com/WhatAmIPlaying", StringComparison.OrdinalIgnoreCase)
               || url.StartsWith("https://github.com/WenHe233/WhatAmIPlaying", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Thread-safe bounded 500-entry structured diagnostic ring buffer.
/// </summary>
public sealed class DiagnosticRingBuffer
{
    public const int DefaultCapacity = 500;

    private readonly Lock _lock = new();
    private readonly DiagnosticEvent[] _entries;
    private readonly TimeProvider _time;
    private int _writeIndex;
    private int _count;

    public DiagnosticRingBuffer(TimeProvider time, int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _time = time;
        _entries = new DiagnosticEvent[capacity];
    }

    public void Record(
        DiagnosticLevel level,
        string category,
        string eventCode,
        string message,
        string? redactedTextSummary = null)
    {
        var entry = new DiagnosticEvent(
            TimestampUtc: _time.GetUtcNow(),
            Level: level,
            Category: category,
            EventCode: eventCode,
            SanitizedMessage: LogSanitizer.ScrubForExport(message),
            RedactedTextSummary: redactedTextSummary);

        lock (_lock)
        {
            _entries[_writeIndex] = entry;
            _writeIndex = (_writeIndex + 1) % _entries.Length;
            if (_count < _entries.Length)
                _count++;
        }
    }

    public IReadOnlyList<DiagnosticEvent> Snapshot()
    {
        lock (_lock)
        {
            if (_count == 0)
                return [];

            var result = new DiagnosticEvent[_count];
            int start = _count == _entries.Length ? _writeIndex : 0;
            for (int i = 0; i < _count; i++)
            {
                result[i] = _entries[(start + i) % _entries.Length];
            }
            return result;
        }
    }

    public string BuildSanitizedReport(string appVersion, PlatformKind platform, MatchExplanation? liveMatch = null)
    {
        var events = Snapshot();
        var sb = new StringBuilder(4096);
        sb.AppendLine("=== WhatAmIPlaying Sanitized Diagnostic Report ===");
        sb.Append("GeneratedUtc: ").AppendLine(_time.GetUtcNow().ToString("O"));
        sb.Append("AppVersion: ").AppendLine(appVersion);
        sb.Append("Platform: ").AppendLine(platform.ToString());
        if (liveMatch is not null)
        {
            sb.Append("ArbitrationState: ").AppendLine(liveMatch.ArbitrationState.ToString());
            sb.Append("SteamConnected: ").AppendLine(liveMatch.IsSteamConnected ? "true" : "false");
            sb.Append("ModIdEchoVerified: ").AppendLine(liveMatch.ModIdEchoVerified ? "true" : "false");
            sb.Append("IsFallbackMode: ").AppendLine(liveMatch.IsFallbackMode ? "true" : "false");
            sb.Append("ObservedPersona: ").AppendLine(liveMatch.ObservedPersona.ToString());
            sb.Append("ConfiguredPersonaMode: ").AppendLine(liveMatch.ConfiguredPersonaMode.ToString());
            sb.Append("CurrentVerdict: ").AppendLine(liveMatch.Verdict.ToString());
            sb.Append("IdleReason: ").AppendLine(liveMatch.CurrentIdleReason.ToString());
        }

        sb.AppendLine($"--- Events ({events.Count}) ---");
        foreach (var ev in events)
        {
            sb.Append(ev.TimestampUtc.ToString("O"))
              .Append(" [").Append(ev.Level).Append("] [").Append(ev.Category).Append("] ")
              .Append(ev.EventCode).Append(": ")
              .Append(ev.SanitizedMessage);
            if (!string.IsNullOrEmpty(ev.RedactedTextSummary))
                sb.Append(' ').Append(ev.RedactedTextSummary);
            sb.AppendLine();
        }

        return LogSanitizer.ScrubForExport(sb.ToString());
    }
}
