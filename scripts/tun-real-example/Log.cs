using System.Diagnostics;

namespace TunRealExample;

/// <summary>Thread-safe, immediately flushed timestamped log (stdout is captured as evidence).</summary>
internal sealed class Log
{
    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public void Line(string message)
    {
        lock (_gate) {
            Console.Out.Write($"T+{_clock.Elapsed.TotalSeconds,9:0.000}s {message}\n");
            Console.Out.Flush();
        }
    }
}
