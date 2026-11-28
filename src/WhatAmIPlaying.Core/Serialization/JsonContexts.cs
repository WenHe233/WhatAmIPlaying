namespace WhatAmIPlaying.Core.Serialization;

using System.Text.Json.Serialization;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(Rule))]
[JsonSerializable(typeof(PresetRule))]
[JsonSerializable(typeof(IReadOnlyList<PresetRule>))]
[JsonSerializable(typeof(List<PresetRule>))]
[JsonSerializable(typeof(RuleOverride))]
[JsonSerializable(typeof(DeletionTombstone))]
public sealed partial class WaipConfigJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(LocalDeviceConfig))]
[JsonSerializable(typeof(DeviceIdentity))]
[JsonSerializable(typeof(SyncTargetConfig))]
[JsonSerializable(typeof(WindowBounds))]
public sealed partial class WaipLocalDeviceJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(SteamCredentials))]
[JsonSerializable(typeof(SyncSecret))]
[JsonSerializable(typeof(IReadOnlyList<SyncSecret>))]
[JsonSerializable(typeof(SecureVaultDocument))]
public sealed partial class WaipSecretJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(IpcRequestEnvelope))]
[JsonSerializable(typeof(IpcResponseEnvelope))]
[JsonSerializable(typeof(DashboardSnapshot))]
[JsonSerializable(typeof(AccountProfile))]
[JsonSerializable(typeof(PrivacyPauseState))]
[JsonSerializable(typeof(MatchExplanation))]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(LocalDeviceConfig))]
[JsonSerializable(typeof(DeviceIdentity))]
[JsonSerializable(typeof(WindowBounds))]
[JsonSerializable(typeof(SyncTargetConfig))]
[JsonSerializable(typeof(SyncSecret))]
[JsonSerializable(typeof(Rule))]
[JsonSerializable(typeof(PresetRule))]
[JsonSerializable(typeof(IReadOnlyList<PresetRule>))]
[JsonSerializable(typeof(List<PresetRule>))]
[JsonSerializable(typeof(SelectableApp))]
[JsonSerializable(typeof(IReadOnlyList<SelectableApp>))]
[JsonSerializable(typeof(List<SelectableApp>))]
[JsonSerializable(typeof(DiagnosticEvent))]
[JsonSerializable(typeof(IReadOnlyList<DiagnosticEvent>))]
[JsonSerializable(typeof(List<DiagnosticEvent>))]
[JsonSerializable(typeof(SyncOperationResult))]
[JsonSerializable(typeof(IpcCredentialLoginPayload))]
[JsonSerializable(typeof(UiAuthProgress))]
[JsonSerializable(typeof(UiAuthProgress.Connecting))]
[JsonSerializable(typeof(UiAuthProgress.QrCodeReady))]
[JsonSerializable(typeof(UiAuthProgress.WaitingForChallenge))]
[JsonSerializable(typeof(UiAuthProgress.Confirmed))]
[JsonSerializable(typeof(UiAuthProgress.Failed))]
[JsonSerializable(typeof(QuickAddRuleRequest))]
[JsonSerializable(typeof(SetPrivacyPauseRequest))]
[JsonSerializable(typeof(TestSyncTargetRequest))]
[JsonSerializable(typeof(ImportConfigJsonRequest))]
[JsonSerializable(typeof(SubmitAuthChallengeCodeRequest))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
public sealed partial class WaipIpcJsonContext : JsonSerializerContext;
