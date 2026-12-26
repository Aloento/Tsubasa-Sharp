using System.Runtime.InteropServices;

namespace TsubasaSharp.Vpn;

/// <summary>
/// SIGHUP is the traditional "read the peers file again" trigger on the systems that
/// have it. Windows has no SIGHUP; there the local HTTP control interface is the
/// reload trigger. The handler never blocks the signal thread: the reload runs on the
/// thread pool and errors go to the supplied callback.
/// </summary>
public static class VpnPeerReloadSignal
{
    /// <summary>True on operating systems with SIGHUP.</summary>
    public static bool IsSupported => !OperatingSystem.IsWindows();

    /// <summary>Registers a SIGHUP handler, or returns null when the platform has no SIGHUP.</summary>
    public static IDisposable? TryRegister(Func<CancellationToken, ValueTask> reloadAsync, Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(reloadAsync);
        if (OperatingSystem.IsWindows()) return null;
        return PosixSignalRegistration.Create(PosixSignal.SIGHUP, context =>
        {
            context.Cancel = true;
            _ = RunAsync(reloadAsync, onError);
        });
    }

    private static async Task RunAsync(Func<CancellationToken, ValueTask> reloadAsync, Action<Exception>? onError)
    {
        try
        {
            await reloadAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                onError?.Invoke(ex);
            }
            catch (Exception)
            {
                // A failing error callback must not escape the signal handler.
            }
        }
    }
}
