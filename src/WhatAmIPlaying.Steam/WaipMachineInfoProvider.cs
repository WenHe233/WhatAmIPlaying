using System.Security.Cryptography;
using SteamKit2;

namespace WhatAmIPlaying.Steam;

/// <summary>
/// Deterministic <see cref="IMachineInfoProvider"/> derived from the installation's persisted 20-byte
/// <c>DeviceIdentity.MachineId</c> seed ([P1-8]).
/// Avoids OS hardware probing failures on Android and enables coupled machine_id rotation on Portable clones
/// or <c>EResult.LogonSessionReplaced</c>.
/// </summary>
internal sealed class WaipMachineInfoProvider : IMachineInfoProvider
{
    private static ReadOnlySpan<byte> MachineGuidDomain => "waip:steam:machine-guid:v1"u8;
    private static ReadOnlySpan<byte> MacAddressDomain => "waip:steam:mac-address:v1"u8;
    private static ReadOnlySpan<byte> DiskIdDomain => "waip:steam:disk-id:v1"u8;

    private readonly byte[] _machineGuid;
    private readonly byte[] _macAddress;
    private readonly byte[] _diskId;

    public WaipMachineInfoProvider(byte[] machineIdSeed)
    {
        ArgumentNullException.ThrowIfNull(machineIdSeed);
        if (machineIdSeed.Length == 0)
            throw new ArgumentException("MachineId seed cannot be empty.", nameof(machineIdSeed));

        _machineGuid = DeriveComponent(machineIdSeed, MachineGuidDomain);
        _macAddress = DeriveComponent(machineIdSeed, MacAddressDomain);
        _diskId = DeriveComponent(machineIdSeed, DiskIdDomain);
    }

    public byte[] GetMachineGuid() => (byte[])_machineGuid.Clone();

    public byte[] GetMacAddress() => (byte[])_macAddress.Clone();

    public byte[] GetDiskId() => (byte[])_diskId.Clone();

    private static byte[] DeriveComponent(ReadOnlySpan<byte> seed, ReadOnlySpan<byte> domainLabel)
    {
        byte[] input = new byte[seed.Length + domainLabel.Length];
        seed.CopyTo(input);
        domainLabel.CopyTo(input.AsSpan(seed.Length));
        try
        {
            return SHA256.HashData(input);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
        }
    }
}
