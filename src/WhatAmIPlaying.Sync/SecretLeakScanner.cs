namespace WhatAmIPlaying.Sync;

using System.Text.RegularExpressions;

/// <summary>
/// Outcome of scanning an outgoing configuration payload for potential secrets or local PII.
/// Carries strictly rule IDs and never echoes raw matched text.
/// </summary>
public sealed record SecretScanResult(
    bool HasLeaks,
    IReadOnlyList<string> MatchedRuleIds
)
{
    public static SecretScanResult Clean { get; } = new(false, []);
}

/// <summary>
/// Mandatory linear-time (<see cref="RegexOptions.NonBacktracking"/>) pre-push and pre-export secret scanner.
/// Aborts cloud pushes and manual JSON exports immediately upon matching any of the 6 secret/privacy rules.
/// </summary>
public static partial class SecretLeakScanner
{
    public const string RuleJwt = "JWT";
    public const string RuleVcsPat = "VCS_PAT";
    public const string RuleHttpAuth = "HTTP_AUTH";
    public const string RuleUrlCreds = "URL_CREDS";
    public const string RuleForbiddenKeys = "FORBIDDEN_KEYS";
    public const string RuleLocalPaths = "LOCAL_PATHS";

    [GeneratedRegex(
        @"eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(
        @"(github_pat_[A-Za-z0-9_]{20,}|gh[opusr]_[A-Za-z0-9]{20,}|glpat-[A-Za-z0-9_-]{20,})",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex VcsPatRegex();

    [GeneratedRegex(
        @"(basic\s+[A-Za-z0-9+/=]{16,}|bearer\s+[A-Za-z0-9._-]{20,})",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex HttpAuthRegex();

    [GeneratedRegex(
        @"https?://[^:@/\s""]+:[^@/\s""]+@",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex UrlCredsRegex();

    [GeneratedRegex(
        @"""(refreshToken|refresh_token|accessToken|access_token|loginId|machineId|deviceTag|steamId64|steam_id|password|client_secret|webdavUrl|webDavEndpointUrl|gistId|gitHubGistId|e2ePassphrase)""\s*:",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex ForbiddenKeysRegex();

    // Matches raw Windows paths (C:\Users\...), JSON-escaped paths (C:\\Users\\...), forward-slashed paths (C:/Users/...),
    // Unix /home/<user>, and JVM hsperfdata_<user> directories.
    [GeneratedRegex(
        @"([a-z]:(?:\\{1,2}|/)users(?:\\{1,2}|/)[^\\/\s""]+|/home/[^/\s""]+|hsperfdata_[^\\/\s""]+)",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex LocalPathsRegex();

    /// <summary>
    /// Scans the supplied plaintext payload against all 6 leak rules.
    /// Returns only matched rule IDs and never echoes raw secret values.
    /// </summary>
    public static SecretScanResult Scan(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
            return SecretScanResult.Clean;

        List<string>? matches = null;

        if (JwtRegex().IsMatch(payload))
            (matches ??= []).Add(RuleJwt);

        if (VcsPatRegex().IsMatch(payload))
            (matches ??= []).Add(RuleVcsPat);

        if (HttpAuthRegex().IsMatch(payload))
            (matches ??= []).Add(RuleHttpAuth);

        if (UrlCredsRegex().IsMatch(payload))
            (matches ??= []).Add(RuleUrlCreds);

        if (ForbiddenKeysRegex().IsMatch(payload))
            (matches ??= []).Add(RuleForbiddenKeys);

        if (LocalPathsRegex().IsMatch(payload))
            (matches ??= []).Add(RuleLocalPaths);

        return matches is null
            ? SecretScanResult.Clean
            : new SecretScanResult(true, matches);
    }

    public static bool ContainsPotentialSecret(string? payload)
        => Scan(payload).HasLeaks;
}
