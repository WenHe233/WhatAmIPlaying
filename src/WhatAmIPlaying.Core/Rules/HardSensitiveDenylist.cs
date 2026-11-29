namespace WhatAmIPlaying.Core.Rules;

using System.Collections.Frozen;
using System.Text.RegularExpressions;
using WhatAmIPlaying.Core.Domain;

/// <summary>
/// Non-overridable privacy hard denylist enforcing strict lowercase invariant validation ([P0-6], [P2-5]).
/// Decouples immediate session-lock clear surfaces (lockapp.exe / logonui.exe) from candidate-exclusion sensitive apps
/// (password managers, 2FA, banking/wallets) so background ProcessLifetime games are never dropped when opening 1Password.
/// </summary>
public static partial class HardSensitiveDenylist
{
    private static readonly string[] AndroidBankingWalletEntries =
    [
        "com.eg.android.alipaygphone",
        "com.bankcomm.bankcomm",
        "com.icbc",
        "com.chinamworld.main",
        "com.chinamworld.bocmbci",
        "com.abchina.abcbank",
        "cmb.pb",
        "com.unionpay",
        "com.google.android.apps.walletnfcrel",
        "com.samsung.android.spay",
        "com.paypal.android.p2pmobile",
        "com.venmo",
        "com.squareup.cash",
        "com.chase.sig.android",
        "com.coinbase.android",
        "com.binance.dev",
        "com.revolut.revolut"
    ];

    private static readonly string[] AndroidAuthSecurityEntries =
    [
        "com.google.android.apps.authenticator2",
        "com.azure.authenticator",
        "com.authy.authy",
        "com.yubico.yubioath",
        "com.duosecurity.duomobile",
        "com.okta.android.auth",
        "com.tencent.token",
        "com.onepassword.android",
        "com.x8bit.bitwarden",
        "keepass2android.keepass2android",
        "proton.android.pass",
        "com.android.settings",
        "com.android.systemui",
        "com.android.packageinstaller"
    ];

    private static readonly string[] AndroidCallDialerEntries =
    [
        "com.android.incallui",
        "com.android.dialer",
        "com.google.android.dialer",
        "com.samsung.android.incallui",
        "com.samsung.android.dialer",
        "com.miui.incallui",
        "com.oplus.dialer",
        "com.coloros.incallui",
        "com.vivo.dialer",
        "com.huawei.contacts",
        "com.android.phone",
        "com.android.server.telecom",
        "com.miui.voip"
    ];

    private static readonly string[] AndroidSmsEntries =
    [
        "com.google.android.apps.messaging",
        "com.android.mms",
        "com.samsung.android.messaging"
    ];

    private static readonly string[] WindowsSecurityEntries =
    [
        "1password.exe",
        "bitwarden.exe",
        "keepass.exe",
        "keepassxc.exe",
        "enpass.exe",
        "dashlane.exe",
        "protonpass.exe",
        "consent.exe",
        "credentialuibroker.exe",
        "lockapp.exe",
        "logonui.exe",
        "secpol.msc",
        "mmc.exe",
        "regedit.exe",
        "taskmgr.exe"
    ];

    private static readonly string[] WindowsLockScreenEntries =
    [
        "lockapp.exe",
        "logonui.exe"
    ];

    public static IReadOnlySet<string> AndroidBlockedPackages { get; }
    public static IReadOnlySet<string> AndroidCallDialerPackages { get; }
    public static IReadOnlySet<string> WindowsBlockedExecutables { get; }
    public static IReadOnlySet<string> WindowsSessionLockExecutables { get; }

    static HardSensitiveDenylist()
    {
        var allAndroid = new List<string>(
            AndroidBankingWalletEntries.Length +
            AndroidAuthSecurityEntries.Length +
            AndroidCallDialerEntries.Length +
            AndroidSmsEntries.Length);
        allAndroid.AddRange(AndroidBankingWalletEntries);
        allAndroid.AddRange(AndroidAuthSecurityEntries);
        allAndroid.AddRange(AndroidCallDialerEntries);
        allAndroid.AddRange(AndroidSmsEntries);

        AssertLowercase(allAndroid, nameof(AndroidBlockedPackages));
        AssertLowercase(AndroidCallDialerEntries, nameof(AndroidCallDialerPackages));
        AssertLowercase(WindowsSecurityEntries, nameof(WindowsBlockedExecutables));
        AssertLowercase(WindowsLockScreenEntries, nameof(WindowsSessionLockExecutables));

        AndroidBlockedPackages = allAndroid.ToFrozenSet(StringComparer.Ordinal);
        AndroidCallDialerPackages = AndroidCallDialerEntries.ToFrozenSet(StringComparer.Ordinal);
        WindowsBlockedExecutables = WindowsSecurityEntries.ToFrozenSet(StringComparer.Ordinal);
        WindowsSessionLockExecutables = WindowsLockScreenEntries.ToFrozenSet(StringComparer.Ordinal);
    }

    private static void AssertLowercase(IEnumerable<string> entries, string listName)
    {
        foreach (string entry in entries)
        {
            if (string.IsNullOrEmpty(entry) || entry != entry.ToLowerInvariant())
                throw new InvalidOperationException($"{listName} entry '{entry}' violates strict lowercase invariant.");
        }
    }

    [GeneratedRegex(
        @"(^|\.)(bank|banking|wallet\w*|s?pay|alipay|brokerage|authenticator|keychain|passman|password)(\.|$)",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 50)]
    private static partial Regex AndroidSensitivePackageHeuristicRegex();

    [GeneratedRegex(
        @"(incognito|inprivate|private\s+browsing|无痕|隐私|無痕|隱私瀏覽|隐身|小号窗口|シークレット|プライベート|시크릿|사생활\s*보호|navigation\s+privée|incógnito|инкогнито|privatmodus|webmail|gmail|outlook|proton\s*mail|netbank|网银|网上银行|支付宝|微信支付|mychart|patient\s+portal|1password|bitwarden|keepass)",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 50)]
    private static partial Regex UniversalSensitiveTitleRegex();

    public static bool IsBlockedApp(PlatformKind platform, string? platformId)
    {
        if (string.IsNullOrWhiteSpace(platformId))
            return false;

        string normalized = platformId.ToLowerInvariant();
        return platform switch
        {
            PlatformKind.Windows => WindowsBlockedExecutables.Contains(normalized),
            PlatformKind.Android => AndroidBlockedPackages.Contains(normalized) || MatchesAndroidPackageHeuristic(normalized),
            _ => WindowsBlockedExecutables.Contains(normalized)
                 || AndroidBlockedPackages.Contains(normalized)
                 || MatchesAndroidPackageHeuristic(normalized)
        };
    }

    public static bool IsSessionLockApp(PlatformKind platform, string? platformId)
    {
        if (platform != PlatformKind.Windows || string.IsNullOrWhiteSpace(platformId))
            return false;

        return WindowsSessionLockExecutables.Contains(platformId.ToLowerInvariant());
    }

    public static bool IsCallOrDialerPackage(string? packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName))
            return false;

        return AndroidCallDialerPackages.Contains(packageName.ToLowerInvariant());
    }

    /// <summary>
    /// Applied to ALL non-null window titles (not limited to browsers). Fails closed on timeout.
    /// </summary>
    public static bool ContainsSensitiveTitle(string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle))
            return false;

        string bounded = windowTitle.Length > 512 ? windowTitle[..512] : windowTitle;
        try
        {
            return UniversalSensitiveTitleRegex().IsMatch(bounded);
        }
        catch (RegexMatchTimeoutException)
        {
            return true; // Fail closed for privacy
        }
    }

    private static bool MatchesAndroidPackageHeuristic(string normalizedPackageName)
    {
        string bounded = normalizedPackageName.Length > 256 ? normalizedPackageName[..256] : normalizedPackageName;
        try
        {
            return AndroidSensitivePackageHeuristicRegex().IsMatch(bounded);
        }
        catch (RegexMatchTimeoutException)
        {
            return true; // Fail closed
        }
    }
}
