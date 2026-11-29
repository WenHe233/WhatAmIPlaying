namespace WhatAmIPlaying.Core.Rules;

using System.Text.Json;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Serialization;

/// <summary>
/// Loads and validates the embedded built-in preset catalog (Presets/presets_v1.json) using reflection-free STJ source gen.
/// Enforces the strict lowercase invariant on every PresetRule.TargetPlatformId.
/// </summary>
public static class PresetCatalog
{
    private const string ResourceName = "WhatAmIPlaying.Core.Presets.presets_v1.json";

    private static readonly Lazy<IReadOnlyList<PresetRule>> CachedPresets = new(LoadAndValidate);

    public static IReadOnlyList<PresetRule> BuiltIn => CachedPresets.Value;

    public static PresetRule? FindByPlatformId(PlatformKind platform, string? platformId)
    {
        if (string.IsNullOrWhiteSpace(platformId))
            return null;

        string normalized = platformId.ToLowerInvariant();
        foreach (PresetRule preset in BuiltIn)
        {
            if (preset.Platform == platform && string.Equals(preset.TargetPlatformId, normalized, StringComparison.Ordinal))
                return preset;
        }
        return null;
    }

    private static IReadOnlyList<PresetRule> LoadAndValidate()
    {
        using Stream? stream = typeof(PresetCatalog).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null)
            throw new InvalidOperationException($"Embedded resource '{ResourceName}' was not found.");

        IReadOnlyList<PresetRule>? presets = JsonSerializer.Deserialize(
            stream,
            WaipConfigJsonContext.Default.IReadOnlyListPresetRule);

        if (presets is null)
            throw new InvalidOperationException($"Embedded resource '{ResourceName}' deserialized to null.");

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (PresetRule preset in presets)
        {
            if (string.IsNullOrWhiteSpace(preset.PresetId) || !seenIds.Add(preset.PresetId))
                throw new InvalidOperationException($"Duplicate or empty PresetId '{preset.PresetId}' in presets_v1.json.");

            if (string.IsNullOrWhiteSpace(preset.TargetPlatformId)
                || preset.TargetPlatformId != preset.TargetPlatformId.ToLowerInvariant())
            {
                throw new InvalidOperationException(
                    $"Preset '{preset.PresetId}' targetPlatformId '{preset.TargetPlatformId}' violates lowercase invariant.");
            }

            if (preset.PathContains is not null && preset.PathContains != preset.PathContains.ToLowerInvariant())
            {
                throw new InvalidOperationException(
                    $"Preset '{preset.PresetId}' pathContains '{preset.PathContains}' violates lowercase invariant.");
            }

            if (string.IsNullOrWhiteSpace(preset.Category)
                || !string.Equals(preset.Category, PresetCategories.Normalize(preset.Category), StringComparison.Ordinal)
                || !PresetCategories.IsKnown(preset.Category))
            {
                throw new InvalidOperationException(
                    $"Preset '{preset.PresetId}' category '{preset.Category}' must be a known lowercase category.");
            }
        }

        return presets;
    }
}
