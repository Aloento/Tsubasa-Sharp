using System.Globalization;
using System.Runtime.InteropServices;

namespace TsubasaSharp.UdpIoBench;

internal static class HostInfo
{
    public static HostReport Collect()
    {
        long memTotalKb = ReadMemInfoKb("MemTotal");
        long memAvailableKb = ReadMemInfoKb("MemAvailable");
        string allowedCpus = ReadProcStatusField("Cpus_allowed_list");
        string cgroupCpuMax = ReadText("/sys/fs/cgroup/cpu.max").Trim();
        if (cgroupCpuMax.Length == 0)
        {
            string quota = ReadText("/sys/fs/cgroup/cpu/cpu.cfs_quota_us").Trim();
            string period = ReadText("/sys/fs/cgroup/cpu/cpu.cfs_period_us").Trim();
            cgroupCpuMax = quota.Length > 0 || period.Length > 0 ? $"v1 quota={quota} period={period}" : "unavailable";
        }
        return new HostReport
        {
            MachineName = Environment.MachineName,
            OsDescription = RuntimeInformation.OSDescription,
            OsPrettyName = ReadOsReleaseValue("PRETTY_NAME"),
            OsVersionId = ReadOsReleaseValue("VERSION_ID"),
            KernelRelease = ReadText("/proc/sys/kernel/osrelease").Trim(),
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
            CpuModel = ReadCpuModel(),
            ProcessorCount = Environment.ProcessorCount,
            OnlineCpus = ReadText("/sys/devices/system/cpu/online").Trim(),
            CgroupCpuset = ReadText("/sys/fs/cgroup/cpuset.cpus.effective").Trim(),
            CgroupCpuMax = cgroupCpuMax,
            ThreadSiblings = ReadThreadSiblings(allowedCpus),
            PhysicalCoresUsed = CountPhysicalCores(allowedCpus),
            MemoryTotalBytes = memTotalKb * 1024,
            MemoryAvailableBytesAtStart = memAvailableKb * 1024,
            LoadAverageStart = ReadText("/proc/loadavg").Trim(),
            CpuAllowedAtStart = allowedCpus,
        };
    }

    private static string ReadThreadSiblings(string allowedCpuList)
    {
        var parts = new List<string>();
        foreach (int cpu in ParseCpuList(allowedCpuList))
        {
            string text = ReadText($"/sys/devices/system/cpu/cpu{cpu}/topology/thread_siblings_list").Trim();
            if (text.Length > 0) parts.Add($"cpu{cpu}:{text}");
        }
        return string.Join(",", parts);
    }

    private static int CountPhysicalCores(string allowedCpuList)
    {
        var cores = new HashSet<string>(StringComparer.Ordinal);
        foreach (int cpu in ParseCpuList(allowedCpuList))
        {
            string text = ReadText($"/sys/devices/system/cpu/cpu{cpu}/topology/thread_siblings_list").Trim();
            if (text.Length > 0) cores.Add(text);
        }
        return cores.Count;
    }

    public static void CaptureAfterPin(HostReport host)
    {
        host.CpuAllowedAfterPin = ReadProcStatusField("Cpus_allowed_list");
        host.CpuObservedStart = Libc.sched_getcpu();
    }

    public static void CaptureEnd(HostReport host)
    {
        host.MemoryAvailableBytesAtEnd = ReadMemInfoKb("MemAvailable") * 1024;
        host.LoadAverageEnd = ReadText("/proc/loadavg").Trim();
        host.CpuAllowedAtEnd = ReadProcStatusField("Cpus_allowed_list");
        host.CpuObservedEnd = Libc.sched_getcpu();
    }

    private static string ReadText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (IOException)
        {
            return "";
        }
        catch (UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static string ReadOsReleaseValue(string key)
    {
        foreach (string line in ReadText("/etc/os-release").Split('\n'))
        {
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            if (!line.AsSpan(0, eq).Equals(key.AsSpan(), StringComparison.Ordinal)) continue;
            string value = line[(eq + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1];
            return value;
        }
        return "";
    }

    private static string ReadCpuModel()
    {
        foreach (string line in ReadText("/proc/cpuinfo").Split('\n'))
        {
            if (!line.StartsWith("model name", StringComparison.Ordinal)) continue;
            int colon = line.IndexOf(':');
            if (colon >= 0) return line[(colon + 1)..].Trim();
        }
        return "unknown";
    }

    private static long ReadMemInfoKb(string key)
    {
        foreach (string line in ReadText("/proc/meminfo").Split('\n'))
        {
            if (!line.StartsWith(key + ":", StringComparison.Ordinal)) continue;
            string rest = line[(key.Length + 1)..].Trim();
            int space = rest.IndexOf(' ');
            string number = space < 0 ? rest : rest[..space];
            if (long.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out long kb)) return kb;
        }
        return 0;
    }

    private static string ReadProcStatusField(string name)
    {
        foreach (string line in ReadText("/proc/self/status").Split('\n'))
        {
            if (!line.StartsWith(name + ":", StringComparison.Ordinal)) continue;
            return line[(name.Length + 1)..].Trim();
        }
        return "";
    }

    public static List<int> ParseCpuList(string text)
    {
        var cpus = new List<int>();
        foreach (string rawPart in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string part = rawPart;
            int dash = part.IndexOf('-');
            int start;
            int end;
            if (dash < 0)
            {
                if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out start)) continue;
                end = start;
            }
            else
            {
                if (!int.TryParse(part[..dash], NumberStyles.Integer, CultureInfo.InvariantCulture, out start) ||
                    !int.TryParse(part[(dash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out end)) continue;
            }
            if (start < 0 || end < start || end >= 1024) continue;
            for (int cpu = start; cpu <= end; cpu++) cpus.Add(cpu);
        }
        cpus.Sort();
        return cpus;
    }
}

internal static unsafe class CpuAffinity
{
    public static void PinCurrentThread(int cpu)
    {
        if (cpu < 0 || cpu >= 1024)
            throw new ArgumentOutOfRangeException(nameof(cpu), "CPU index must be in 0..1023 (glibc CPU_SETSIZE)");
        byte* mask = stackalloc byte[128];
        new Span<byte>(mask, 128).Clear();
        mask[cpu >> 3] = (byte)(1 << (cpu & 7));
        if (Libc.sched_setaffinity(0, (nuint)128, mask) != 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            throw new InvalidOperationException($"sched_setaffinity(cpu={cpu}) failed: errno={errno} ({Marshal.GetPInvokeErrorMessage(errno)})");
        }
    }
}
