namespace WhatAmIPlaying.Windows.Ipc;

using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using WhatAmIPlaying.Core.Ipc;

/// <summary>
/// 4-byte little-endian length-prefixed framing for ACL-hardened Windows Named Pipe IPC.
/// Strictly enforces <see cref="IDaemonIpcContract.MaxFrameBytes"/> (256 KiB) to prevent local memory DoS.
/// </summary>
internal static class NamedPipeFrameIo
{
    public const int LengthPrefixBytes = 4;

    public static async Task WriteFrameAsync(
        PipeStream stream,
        ReadOnlyMemory<byte> utf8Payload,
        CancellationToken ct)
    {
        if (utf8Payload.Length == 0 || utf8Payload.Length > IDaemonIpcContract.MaxFrameBytes)
            throw new InvalidDataException($"IPC frame size {utf8Payload.Length} exceeds valid range 1..{IDaemonIpcContract.MaxFrameBytes}.");

        byte[] header = new byte[LengthPrefixBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)utf8Payload.Length);

        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(utf8Payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a single length-prefixed UTF-8 frame. Returns null on clean EOF.
    /// </summary>
    public static async Task<byte[]?> ReadFrameAsync(PipeStream stream, CancellationToken ct)
    {
        byte[] header = new byte[LengthPrefixBytes];
        int headerRead = await ReadExactOrEofAsync(stream, header, ct).ConfigureAwait(false);
        if (headerRead == 0)
            return null;
        if (headerRead < LengthPrefixBytes)
            throw new EndOfStreamException("Truncated IPC frame length prefix.");

        uint frameLength = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (frameLength == 0 || frameLength > IDaemonIpcContract.MaxFrameBytes)
            throw new InvalidDataException($"IPC frame length {frameLength} exceeds allowed limit ({IDaemonIpcContract.MaxFrameBytes} bytes).");

        byte[] payload = new byte[frameLength];
        int bodyRead = await ReadExactOrEofAsync(stream, payload, ct).ConfigureAwait(false);
        if (bodyRead < (int)frameLength)
        {
            CryptographicOperations.ZeroMemory(payload);
            throw new EndOfStreamException("Truncated IPC frame payload.");
        }

        return payload;
    }

    private static async Task<int> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0)
                return offset;
            offset += read;
        }
        return offset;
    }
}
