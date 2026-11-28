namespace WhatAmIPlaying.Core.Arbitration;

using System.Security.Cryptography;
using WhatAmIPlaying.Core.Domain;

/// <summary>
/// Pure-Core factory and coupled rotator for per-installation DeviceIdentity.
/// Used on initial install, Windows Portable MachineGuid clone detection, LogonSessionReplaced(34),
/// and cold-start DeviceTag collision recovery.
/// </summary>
public static class DeviceIdentityFactory
{
    public static DeviceIdentity CreateNew(PlatformKind platform, string? machineBindingHash = null)
    {
        Guid installId = Guid.NewGuid();
        uint loginId = GenerateNonZeroLoginId(avoid: 0);
        byte[] machineId = RandomNumberGenerator.GetBytes(20);
        ushort deviceTag = ModIdCodec.DeriveDeviceTag(installId);
        string machineName = platform switch
        {
            PlatformKind.Windows => "WhatAmIPlaying (Windows)",
            PlatformKind.Android => "WhatAmIPlaying (Android)",
            _ => "WhatAmIPlaying"
        };

        return new DeviceIdentity(
            InstallId: installId,
            LoginId: loginId,
            MachineId: machineId,
            DeviceTag: deviceTag,
            MachineName: machineName,
            MachineBindingHash: machineBindingHash);
    }

    /// <summary>
    /// Coupled rotation of (LoginId, MachineId, DeviceTag) guaranteeing both LoginId and DeviceTag change.
    /// </summary>
    public static DeviceIdentity RotateSessionIdentity(DeviceIdentity current)
    {
        uint newLoginId = GenerateNonZeroLoginId(avoid: current.LoginId);
        byte[] newMachineId = RandomNumberGenerator.GetBytes(20);
        ushort newTag = GenerateDistinctDeviceTag(avoid: current.DeviceTag);

        return current with
        {
            LoginId = newLoginId,
            MachineId = newMachineId,
            DeviceTag = newTag
        };
    }

    /// <summary>
    /// Full regeneration when Windows Portable directory is cloned to a new machine (MachineGuid hash mismatch).
    /// </summary>
    public static DeviceIdentity RegenerateForClone(PlatformKind platform, string? newMachineBindingHash)
        => CreateNew(platform, newMachineBindingHash);

    public static string BuildOpaqueConfigTag(PlatformKind platform, ushort deviceTag)
    {
        string prefix = platform switch
        {
            PlatformKind.Windows => "win",
            PlatformKind.Android => "and",
            _ => "dev"
        };
        return $"{prefix}-{deviceTag:x3}";
    }

    private static uint GenerateNonZeroLoginId(uint avoid)
    {
        Span<byte> buf = stackalloc byte[4];
        while (true)
        {
            RandomNumberGenerator.Fill(buf);
            uint candidate = BitConverter.ToUInt32(buf);
            // Avoid 0 and 0xBAADF00D (Steam default placeholder XOR constant)
            if (candidate != 0 && candidate != 0xBAADF00Du && candidate != avoid)
                return candidate;
        }
    }

    private static ushort GenerateDistinctDeviceTag(ushort avoid)
    {
        Span<byte> buf = stackalloc byte[2];
        while (true)
        {
            RandomNumberGenerator.Fill(buf);
            ushort candidate = (ushort)(((buf[0] << 8) | buf[1]) & 0x0FFF);
            if (candidate is >= 1 and <= 0x0FFF && candidate != avoid)
                return candidate;
        }
    }
}
