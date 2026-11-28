using System.Buffers;
using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text.Json;

[assembly: InternalsVisibleTo("WhatAmIPlaying.Tests")]

namespace WhatAmIPlaying.Steam;

/// <summary>
/// Zero-reflection NativeAOT-safe JWT payload parser for extracting Steam RefreshToken claims (<c>exp</c>, <c>sub</c>).
/// </summary>
internal static class JwtExpiryParser
{
    /// <summary>
    /// Decodes the Base64Url middle payload segment of a JWT using <see cref="JsonDocument.Parse(ReadOnlyMemory{byte}, JsonDocumentOptions)"/>
    /// and returns the <c>exp</c> Unix timestamp in seconds, or <c>0</c> if missing or malformed.
    /// </summary>
    public static long ParseExpUnixSec(string? jwt)
        => TryParseExpUnixSec(jwt, out long exp) ? exp : 0;

    /// <summary>
    /// Attempts to decode the <c>exp</c> claim (Unix seconds) from a JWT without reflection.
    /// </summary>
    public static bool TryParseExpUnixSec(string? jwt, out long expUnixSec)
    {
        expUnixSec = 0;
        if (!TryDecodePayloadBytes(jwt, out byte[]? payloadBytes, out int payloadLength))
            return false;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(payloadBytes.AsMemory(0, payloadLength));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if (!doc.RootElement.TryGetProperty("exp", out JsonElement expElement))
                return false;

            if (expElement.ValueKind == JsonValueKind.Number)
            {
                if (expElement.TryGetInt64(out long value) && value > 0)
                {
                    expUnixSec = value;
                    return true;
                }

                if (expElement.TryGetDouble(out double dbl) && dbl > 0 && dbl < long.MaxValue)
                {
                    expUnixSec = (long)dbl;
                    return true;
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Attempts to decode the <c>sub</c> claim (SteamID64 string) from a Steam JWT without reflection.
    /// </summary>
    public static bool TryParseSubjectSteamId64(string? jwt, out ulong steamId64)
    {
        steamId64 = 0;
        if (!TryDecodePayloadBytes(jwt, out byte[]? payloadBytes, out int payloadLength))
            return false;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(payloadBytes.AsMemory(0, payloadLength));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if (!doc.RootElement.TryGetProperty("sub", out JsonElement subElement))
                return false;

            if (subElement.ValueKind == JsonValueKind.String
                && ulong.TryParse(subElement.GetString(), out ulong parsed)
                && parsed != 0)
            {
                steamId64 = parsed;
                return true;
            }

            if (subElement.ValueKind == JsonValueKind.Number
                && subElement.TryGetUInt64(out ulong numParsed)
                && numParsed != 0)
            {
                steamId64 = numParsed;
                return true;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryDecodePayloadBytes(string? jwt, out byte[]? bytes, out int length)
    {
        bytes = null;
        length = 0;

        if (string.IsNullOrWhiteSpace(jwt))
            return false;

        ReadOnlySpan<char> span = jwt.AsSpan().Trim();
        int firstDot = span.IndexOf('.');
        if (firstDot <= 0)
            return false;

        ReadOnlySpan<char> afterFirst = span[(firstDot + 1)..];
        int relativeSecondDot = afterFirst.IndexOf('.');
        if (relativeSecondDot <= 0)
            return false;

        // Standard compact JWS must have exactly 3 dot-separated segments (2 dots total).
        if (afterFirst[(relativeSecondDot + 1)..].IndexOf('.') >= 0)
            return false;

        ReadOnlySpan<char> payloadSegment = afterFirst[..relativeSecondDot].TrimEnd('=');
        if (payloadSegment.IsEmpty)
            return false;

        int maxDecodedLen = Base64Url.GetMaxDecodedLength(payloadSegment.Length);
        if (maxDecodedLen <= 0 || maxDecodedLen > 64 * 1024)
            return false;

        byte[] buffer = new byte[maxDecodedLen];
        if (Base64Url.DecodeFromChars(payloadSegment, buffer, out _, out int written) != OperationStatus.Done || written <= 0)
            return false;

        bytes = buffer;
        length = written;
        return true;
    }
}
