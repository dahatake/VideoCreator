using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace VideoCreator.Audio;

internal sealed record CudaDevice(int Major, int Minor, string? Uuid);
internal sealed record CudaInfo(int DriverVersion, IReadOnlyList<CudaDevice> Devices, string Detail);

internal static class CudaDriver
{
    [StructLayout(LayoutKind.Sequential)]
    struct DeviceUuid
    {
        public ulong First;
        public ulong Second;
    }

    [DllImport("nvcuda.dll", ExactSpelling = true)]
    static extern int cuInit(uint flags);
    [DllImport("nvcuda.dll", ExactSpelling = true)]
    static extern int cuDriverGetVersion(out int version);
    [DllImport("nvcuda.dll", ExactSpelling = true)]
    static extern int cuDeviceGetCount(out int count);
    [DllImport("nvcuda.dll", ExactSpelling = true)]
    static extern int cuDeviceGet(out int device, int ordinal);
    [DllImport("nvcuda.dll", ExactSpelling = true)]
    static extern int cuDeviceComputeCapability(out int major, out int minor, int device);
    [DllImport("nvcuda.dll", ExactSpelling = true)]
    static extern int cuDeviceGetUuid(out DeviceUuid uuid, int device);

    internal static CudaInfo Probe()
    {
        try
        {
            int rc = cuInit(0);
            if (rc == 100) return new(0, [], "利用可能な CUDA デバイスがありません");
            if (rc != 0) return new(0, [], $"CUDA の初期化に失敗しました（CUDA {rc}）");
            rc = cuDriverGetVersion(out var version);
            if (rc != 0) return new(0, [], $"CUDA ドライバーのバージョンを取得できません（CUDA {rc}）");
            rc = cuDeviceGetCount(out var count);
            if (rc != 0) return new(version, [], $"CUDA デバイスを取得できません（CUDA {rc}）");
            if (count == 0) return new(version, [], "利用可能な CUDA デバイスがありません");

            var devices = new List<CudaDevice>();
            var errors = new List<string>();
            for (int i = 0; i < count; i++)
            {
                rc = cuDeviceGet(out var device, i);
                if (rc != 0) { errors.Add($"device {i}: CUDA {rc}"); continue; }
                rc = cuDeviceComputeCapability(out var major, out var minor, device);
                if (rc != 0) { errors.Add($"device {i}: CUDA {rc}"); continue; }
                rc = cuDeviceGetUuid(out var uuid, device);
                string? id = rc == 0 ? FormatUuid(uuid) : null;
                if (id == null && i != 0) { errors.Add($"device {i} UUID: CUDA {rc}"); continue; }
                devices.Add(new CudaDevice(major, minor, id));
            }
            return new(version, devices, errors.Count == 0 ? "" : string.Join(", ", errors));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return new(0, [], $"CUDA ドライバーを利用できません（{ex.GetType().Name}）");
        }
    }

    static string FormatUuid(DeviceUuid uuid)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, uuid.First);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], uuid.Second);
        var hex = Convert.ToHexStringLower(bytes);
        return $"GPU-{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }
}
