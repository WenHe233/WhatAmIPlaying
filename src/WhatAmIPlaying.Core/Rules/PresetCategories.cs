namespace WhatAmIPlaying.Core.Rules;

using System.Collections.Frozen;

/// <summary>
/// Single source of truth for canonical built-in preset categories and normalization helpers.
/// </summary>
public static class PresetCategories
{
    public const string AnimeGame = "anime_game";
    public const string Game = "game";
    public const string Emulator = "emulator";
    public const string Creative = "creative";
    public const string Dev = "dev";

    public static IReadOnlyList<string> OrderedAll { get; } =
    [
        AnimeGame,
        Game,
        Emulator,
        Creative,
        Dev
    ];

    private static readonly FrozenSet<string> KnownSet = OrderedAll.ToFrozenSet(StringComparer.Ordinal);

    public static string Normalize(string? category)
        => string.IsNullOrWhiteSpace(category) ? string.Empty : category.Trim().ToLowerInvariant();

    public static bool IsKnown(string? category)
    {
        string normalized = Normalize(category);
        return normalized.Length > 0 && KnownSet.Contains(normalized);
    }

    public static IReadOnlyList<string> NormalizeCategoryList(IReadOnlyList<string>? categories)
    {
        if (categories is null || categories.Count == 0)
            return [];

        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? item in categories)
        {
            string normalized = Normalize(item);
            if (normalized.Length > 0)
                unique.Add(normalized);
        }

        if (unique.Count == 0)
            return [];

        var sorted = new List<string>(unique);
        sorted.Sort(StringComparer.Ordinal);
        return sorted;
    }
}
