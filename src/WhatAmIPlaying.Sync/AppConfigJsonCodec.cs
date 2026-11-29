namespace WhatAmIPlaying.Sync;

using System.Text.Json;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Rules;
using WhatAmIPlaying.Core.Serialization;

/// <summary>
/// NativeAOT-safe serialization helpers using strictly source-generated STJ contexts
/// with mandatory pre-deserialization forward-schema inspection.
/// </summary>
internal static class AppConfigJsonCodec
{
    public static int? PeekIntProperty(string json, string propertyName)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return null;

        if (doc.RootElement.TryGetProperty(propertyName, out JsonElement exact)
            && exact.ValueKind == JsonValueKind.Number
            && exact.TryGetInt32(out int exactVal))
        {
            return exactVal;
        }

        foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.Number
                && prop.Value.TryGetInt32(out int val))
            {
                return val;
            }
        }

        return null;
    }

    public static bool HasObjectProperty(string json, string propertyName)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if (doc.RootElement.TryGetProperty(propertyName, out _))
                return true;

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static void ValidateAppConfigSchemaVersion(int schemaVersion)
    {
        if (schemaVersion > AppConfig.CurrentSchemaVersion)
            throw new FutureSchemaVersionException(schemaVersion, AppConfig.CurrentSchemaVersion, "waip-config");
        if (schemaVersion < 1)
            throw new InvalidDataException($"Invalid waip-config schemaVersion: {schemaVersion}.");
    }

    public static void ValidateLocalDeviceSchemaVersion(int localSchemaVersion)
    {
        if (localSchemaVersion > LocalDeviceConfig.CurrentLocalSchemaVersion)
            throw new FutureSchemaVersionException(localSchemaVersion, LocalDeviceConfig.CurrentLocalSchemaVersion, "local-device");
        if (localSchemaVersion < 1)
            throw new InvalidDataException($"Invalid local-device localSchemaVersion: {localSchemaVersion}.");
    }

    public static AppConfig DeserializeAppConfig(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        // Pre-inspect schemaVersion BEFORE full deserialization so v2+ payloads with unknown fields/enums
        // cleanly trigger REJECTED_FUTURE_SCHEMA instead of a generic JsonException.
        int? peekedVersion = PeekIntProperty(json, "schemaVersion");
        if (peekedVersion is int v && v > AppConfig.CurrentSchemaVersion)
            throw new FutureSchemaVersionException(v, AppConfig.CurrentSchemaVersion, "waip-config");

        AppConfig config = JsonSerializer.Deserialize(json, WaipConfigJsonContext.Default.AppConfig)
            ?? throw new InvalidDataException("Deserialized waip-config.json payload was null.");

        ValidateAppConfigSchemaVersion(config.SchemaVersion);
        return NormalizeDeserializedAppConfig(config);
    }

    public static LocalDeviceConfig DeserializeLocalDeviceConfig(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        int? peekedVersion = PeekIntProperty(json, "localSchemaVersion");
        if (peekedVersion is int v && v > LocalDeviceConfig.CurrentLocalSchemaVersion)
            throw new FutureSchemaVersionException(v, LocalDeviceConfig.CurrentLocalSchemaVersion, "local-device");

        LocalDeviceConfig config = JsonSerializer.Deserialize(json, WaipLocalDeviceJsonContext.Default.LocalDeviceConfig)
            ?? throw new InvalidDataException("Deserialized local-device.json payload was null.");

        ValidateLocalDeviceSchemaVersion(config.LocalSchemaVersion);
        return config.WithClampedTimings();
    }

    public static string SerializeAppConfig(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ValidateAppConfigSchemaVersion(config.SchemaVersion);
        return JsonSerializer.Serialize(config.WithClampedTimings(), WaipConfigJsonContext.Default.AppConfig);
    }

    public static byte[] SerializeAppConfigUtf8(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ValidateAppConfigSchemaVersion(config.SchemaVersion);
        return JsonSerializer.SerializeToUtf8Bytes(config.WithClampedTimings(), WaipConfigJsonContext.Default.AppConfig);
    }

    public static byte[] SerializeLocalDeviceConfigUtf8(LocalDeviceConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ValidateLocalDeviceSchemaVersion(config.LocalSchemaVersion);
        return JsonSerializer.SerializeToUtf8Bytes(config.WithClampedTimings(), WaipLocalDeviceJsonContext.Default.LocalDeviceConfig);
    }

    private static AppConfig NormalizeDeserializedAppConfig(AppConfig config)
    {
        // Guard against manually crafted JSON omitting optional collection fields.
        AppConfig normalized = config with
        {
            BroadcastLanguage = string.IsNullOrWhiteSpace(config.BroadcastLanguage) ? "zh-CN" : config.BroadcastLanguage,
            MusicTemplate = string.IsNullOrEmpty(config.MusicTemplate) ? "🎵 {title} - {artist}" : config.MusicTemplate,
            MusicStaticTemplate = string.IsNullOrEmpty(config.MusicStaticTemplate) ? "🎵 Listening on {source}" : config.MusicStaticTemplate,
            AllowedMediaSources = config.AllowedMediaSources ?? [],
            CustomRules = config.CustomRules ?? [],
            PresetOverrides = config.PresetOverrides ?? [],
            Tombstones = config.Tombstones ?? [],
            LastModifiedByTag = string.IsNullOrWhiteSpace(config.LastModifiedByTag) ? "unknown" : config.LastModifiedByTag,
            DisabledPresetCategories = PresetCategories.NormalizeCategoryList(config.DisabledPresetCategories)
        };

        return normalized.WithClampedTimings();
    }
}
