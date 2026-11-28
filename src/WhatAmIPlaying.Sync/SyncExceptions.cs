namespace WhatAmIPlaying.Sync;

/// <summary>
/// Thrown when an incoming configuration or encrypted envelope declares a schema version newer than supported.
/// Guarantees hard forward-version refusal (<c>REJECTED_FUTURE_SCHEMA</c>) without mutating local files.
/// </summary>
public sealed class FutureSchemaVersionException : InvalidOperationException
{
    public const string CanonicalStatusCode = "REJECTED_FUTURE_SCHEMA";

    public int ObservedSchemaVersion { get; }
    public int MaxSupportedSchemaVersion { get; }
    public string StatusCode => CanonicalStatusCode;

    public FutureSchemaVersionException(int observedSchemaVersion, int maxSupportedSchemaVersion, string? schemaKind = null)
        : base(
            schemaKind is null
                ? $"Unsupported future schemaVersion {observedSchemaVersion} (maximum supported: {maxSupportedSchemaVersion})."
                : $"Unsupported future {schemaKind} schemaVersion {observedSchemaVersion} (maximum supported: {maxSupportedSchemaVersion}).")
    {
        ObservedSchemaVersion = observedSchemaVersion;
        MaxSupportedSchemaVersion = maxSupportedSchemaVersion;
    }
}

/// <summary>
/// Thrown when outgoing plaintext configuration fails <see cref="SecretLeakScanner"/>.
/// Carries strictly rule IDs and never echoes matched secret text.
/// </summary>
public sealed class SecretLeakBlockedException : InvalidOperationException
{
    public const string CanonicalStatusCode = "BLOCKED_SECRET_LEAK";

    public IReadOnlyList<string> MatchedRuleIds { get; }
    public string StatusCode => CanonicalStatusCode;

    public SecretLeakBlockedException(IReadOnlyList<string> matchedRuleIds)
        : base($"Blocked outgoing configuration due to secret leak rules: {string.Join(", ", matchedRuleIds)}")
    {
        MatchedRuleIds = matchedRuleIds;
    }
}
