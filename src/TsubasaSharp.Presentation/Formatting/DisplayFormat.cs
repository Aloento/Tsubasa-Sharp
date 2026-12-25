using System.Globalization;

namespace TsubasaSharp.Presentation;

/// <summary>Culture-invariant, tabular-friendly formatting helpers shared by every view model.</summary>
public static class DisplayFormat
{
    private static readonly string[] ByteUnits = ["B", "KB", "MB", "GB", "TB", "PB", "EB"];

    public static string Bytes(long bytes)
    {
        if (bytes <= 0)
            return "0 B";
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < ByteUnits.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        if (unit == 0)
            return bytes.ToString("N0", CultureInfo.InvariantCulture) + " B";
        string format = unit == 1 ? "0.0" : "0.00";
        return value.ToString(format, CultureInfo.InvariantCulture) + " " + ByteUnits[unit];
    }

    public static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>hh:mm:ss for hours and over, mm:ss otherwise.</summary>
    public static string Duration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
            duration = TimeSpan.Zero;
        long hours = (long)duration.TotalHours;
        return hours > 0
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", hours, duration.Minutes, duration.Seconds)
            : string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", duration.Minutes, duration.Seconds);
    }

    public static string Timestamp(DateTimeOffset? value, TimeZoneInfo? zone = null) =>
        value is null ? "—" : Timestamp(value.Value, zone);

    public static string Timestamp(DateTimeOffset value, TimeZoneInfo? zone = null) =>
        TimeZoneInfo.ConvertTime(value, zone ?? TimeZoneInfo.Local).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static string LogTime(DateTimeOffset value, TimeZoneInfo? zone = null) =>
        TimeZoneInfo.ConvertTime(value, zone ?? TimeZoneInfo.Local).ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>host:port with IPv6 literals bracketed.</summary>
    public static string Endpoint(string host, int port) =>
        host.Contains(':', StringComparison.Ordinal) ? $"[{host}]:{port}" : $"{host}:{port}";

    /// <summary>Numeric milliseconds without a unit, e.g. "123.4".</summary>
    public static string Milliseconds(TimeSpan elapsed) =>
        elapsed.TotalMilliseconds.ToString("0.#", CultureInfo.InvariantCulture);

    /// <summary>Whole-number seconds for user-facing timeout descriptions.</summary>
    public static string Seconds(TimeSpan timeout) =>
        timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture);

    public static string Latency(TimeSpan elapsed) => Milliseconds(elapsed) + " ms";
}
