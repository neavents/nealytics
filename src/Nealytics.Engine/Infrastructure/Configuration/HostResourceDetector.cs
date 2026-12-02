namespace Nealytics.Engine.Infrastructure.Configuration;

using System;
using System.Globalization;
using System.IO;

internal readonly record struct HostResourceSnapshot(long MemoryMiB, double CpuCores, string Source);

internal static class HostResourceDetector
{
    private const long UnlimitedSentinelBytes = 1L << 50;

    public static HostResourceSnapshot Detect()
    {
        GCMemoryInfo gcInfo = GC.GetGCMemoryInfo();
        long hostBytes = gcInfo.TotalAvailableMemoryBytes;
        int hostCpus = Math.Max(1, Environment.ProcessorCount);
        return Detect(ReadOptionalFile, hostBytes, hostCpus);
    }

    internal static HostResourceSnapshot Detect(Func<string, string?> readFile, long hostMemoryBytes, int hostCpuCount)
    {
        long? cgroupMemory = TryReadCgroupV2Memory(readFile);
        string memSource = "cgroup-v2";
        if (!cgroupMemory.HasValue)
        {
            cgroupMemory = TryReadCgroupV1Memory(readFile);
            memSource = cgroupMemory.HasValue ? "cgroup-v1" : "host";
        }

        double? cgroupCpu = TryReadCgroupV2Cpu(readFile);
        string cpuSource = "cgroup-v2";
        if (!cgroupCpu.HasValue)
        {
            cgroupCpu = TryReadCgroupV1Cpu(readFile);
            cpuSource = cgroupCpu.HasValue ? "cgroup-v1" : "host";
        }

        long effectiveBytes = hostMemoryBytes > 0 ? hostMemoryBytes : 512L * 1024 * 1024;
        if (cgroupMemory.HasValue && cgroupMemory.Value > 0 && cgroupMemory.Value < effectiveBytes)
        {
            effectiveBytes = cgroupMemory.Value;
        }

        double effectiveCpus = Math.Max(1, hostCpuCount);
        if (cgroupCpu.HasValue && cgroupCpu.Value > 0.0 && cgroupCpu.Value < effectiveCpus)
        {
            effectiveCpus = cgroupCpu.Value;
        }

        long memoryMiB = Math.Max(1L, effectiveBytes / (1024L * 1024L));
        string source = $"{memSource}/{cpuSource}";
        return new HostResourceSnapshot(memoryMiB, effectiveCpus, source);
    }

    private static string? ReadOptionalFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? TryReadSafe(Func<string, string?> readFile, string path)
    {
        try
        {
            return readFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static long? TryReadCgroupV2Memory(Func<string, string?> readFile)
    {
        string? raw = TryReadSafe(readFile, "/sys/fs/cgroup/memory.max");
        return ParseCgroupByteLimit(raw);
    }

    private static long? TryReadCgroupV1Memory(Func<string, string?> readFile)
    {
        string? raw = TryReadSafe(readFile, "/sys/fs/cgroup/memory/memory.limit_in_bytes");
        return ParseCgroupByteLimit(raw);
    }

    private static long? ParseCgroupByteLimit(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string trimmed = raw.Trim();
        if (string.Equals(trimmed, "max", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long bytes)
            && bytes > 0
            && bytes < UnlimitedSentinelBytes)
        {
            return bytes;
        }

        return null;
    }

    private static double? TryReadCgroupV2Cpu(Func<string, string?> readFile)
    {
        string? raw = TryReadSafe(readFile, "/sys/fs/cgroup/cpu.max");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string[] parts = raw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || string.Equals(parts[0], "max", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double quota)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double period)
            && quota > 0
            && period > 0)
        {
            return quota / period;
        }

        return null;
    }

    private static double? TryReadCgroupV1Cpu(Func<string, string?> readFile)
    {
        string? quotaRaw = TryReadSafe(readFile, "/sys/fs/cgroup/cpu/cpu.cfs_quota_us");
        string? periodRaw = TryReadSafe(readFile, "/sys/fs/cgroup/cpu/cpu.cfs_period_us");
        if (string.IsNullOrWhiteSpace(quotaRaw) || string.IsNullOrWhiteSpace(periodRaw))
        {
            return null;
        }

        if (double.TryParse(quotaRaw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double quota)
            && double.TryParse(periodRaw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double period)
            && quota > 0
            && period > 0)
        {
            return quota / period;
        }

        return null;
    }
}
