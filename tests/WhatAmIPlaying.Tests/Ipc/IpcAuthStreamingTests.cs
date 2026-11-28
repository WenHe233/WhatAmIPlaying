namespace WhatAmIPlaying.Tests.Ipc;

using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.Core.Serialization;
using Xunit;

public sealed class IpcAuthStreamingTests
{
    [Fact]
    public void UiAuthProgress_AllPolymorphicVariants_RoundTripWithTypeDiscriminatorViaSourceGenContext()
    {
        DateTimeOffset now = new(2026, 11, 28, 18, 0, 0, TimeSpan.Zero);
        var profile = new AccountProfile(
            AccountId: "steam:76561198012345678",
            AccountName: "tester_acc",
            SteamId64: 76561198012345678UL,
            DisplayPersonaName: "Tester",
            RefreshTokenExpiresAtUtc: now.AddDays(180));

        (UiAuthProgress Item, string ExpectedDiscriminator)[] cases =
        [
            (new UiAuthProgress.Connecting(), "connecting"),
            (new UiAuthProgress.QrCodeReady("https://s.team/q/1/10346847118290261441", now.AddSeconds(30)), "qrReady"),
            (new UiAuthProgress.WaitingForChallenge("chg-1", AuthChallengeKind.EmailCode, "t***@example.com", true), "challenge"),
            (new UiAuthProgress.Confirmed(profile), "confirmed"),
            (new UiAuthProgress.Failed("STEAM_CONNECT_FAILED", IsExpiredOrCancelled: false), "failed")
        ];

        foreach ((UiAuthProgress original, string discriminator) in cases)
        {
            string json = JsonSerializer.Serialize(original, WaipIpcJsonContext.Default.UiAuthProgress);
            Assert.Contains($"\"$type\":\"{discriminator}\"", json, StringComparison.Ordinal);

            UiAuthProgress? roundtripped = JsonSerializer.Deserialize(json, WaipIpcJsonContext.Default.UiAuthProgress);
            Assert.NotNull(roundtripped);
            Assert.Equal(original.GetType(), roundtripped.GetType());
            Assert.Equal(original, roundtripped);
        }
    }

    [Fact]
    public async Task NamedPipe_LengthPrefixedStream_DeliversPolymorphicQrCodeReadyChunksEndToEnd()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string pipeName = $"WhatAmIPlaying_TestPipe_{Guid.NewGuid():N}";
        const string expectedUrl = "https://s.team/q/1/14190831405988888692";
        DateTimeOffset rotatesAt = new(2026, 11, 28, 18, 1, 0, TimeSpan.Zero);

        using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        using var client = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        Task serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            byte[] reqBytes = await ReadFrameAsync(server, ct).ConfigureAwait(false);
            IpcRequestEnvelope? req = JsonSerializer.Deserialize(reqBytes, WaipIpcJsonContext.Default.IpcRequestEnvelope);
            Assert.NotNull(req);
            Assert.Equal(IDaemonIpcContract.AuthQrStart, req.Method);

            UiAuthProgress[] chunks =
            [
                new UiAuthProgress.Connecting(),
                new UiAuthProgress.QrCodeReady(expectedUrl, rotatesAt)
            ];

            foreach (UiAuthProgress item in chunks)
            {
                string payload = JsonSerializer.Serialize(item, WaipIpcJsonContext.Default.UiAuthProgress);
                var env = new IpcResponseEnvelope(req.RequestId, IsStreamChunk: true, IsStreamEnd: false, Ok: true, ErrorCode: null, PayloadJson: payload);
                await WriteFrameAsync(server, JsonSerializer.SerializeToUtf8Bytes(env, WaipIpcJsonContext.Default.IpcResponseEnvelope), ct).ConfigureAwait(false);
            }

            var endEnv = new IpcResponseEnvelope(req.RequestId, IsStreamChunk: false, IsStreamEnd: true, Ok: true, ErrorCode: null, PayloadJson: null);
            await WriteFrameAsync(server, JsonSerializer.SerializeToUtf8Bytes(endEnv, WaipIpcJsonContext.Default.IpcResponseEnvelope), ct).ConfigureAwait(false);
        }, ct);

        await client.ConnectAsync(5000, ct);

        var startReq = new IpcRequestEnvelope(IDaemonIpcContract.ProtocolVersion, "req-qr-1", IDaemonIpcContract.AuthQrStart, null);
        await WriteFrameAsync(client, JsonSerializer.SerializeToUtf8Bytes(startReq, WaipIpcJsonContext.Default.IpcRequestEnvelope), ct);

        var received = new List<UiAuthProgress>();
        while (true)
        {
            byte[] frame = await ReadFrameAsync(client, ct);
            IpcResponseEnvelope? resp = JsonSerializer.Deserialize(frame, WaipIpcJsonContext.Default.IpcResponseEnvelope);
            Assert.NotNull(resp);
            Assert.True(resp.Ok);

            if (resp.IsStreamEnd)
                break;

            Assert.True(resp.IsStreamChunk);
            Assert.False(string.IsNullOrWhiteSpace(resp.PayloadJson));

            UiAuthProgress? progress = JsonSerializer.Deserialize(resp.PayloadJson!, WaipIpcJsonContext.Default.UiAuthProgress);
            Assert.NotNull(progress);
            received.Add(progress);
        }

        await serverTask;

        Assert.Equal(2, received.Count);
        Assert.IsType<UiAuthProgress.Connecting>(received[0]);
        var qrReady = Assert.IsType<UiAuthProgress.QrCodeReady>(received[1]);
        Assert.Equal(expectedUrl, qrReady.ChallengeUrl);
        Assert.Equal(rotatesAt, qrReady.RotatesAtUtc);
    }

    private static async Task WriteFrameAsync(Stream stream, byte[] payload, CancellationToken ct)
    {
        byte[] header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        uint len = BinaryPrimitives.ReadUInt32LittleEndian(header);
        byte[] body = new byte[len];
        await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return body;
    }
}
