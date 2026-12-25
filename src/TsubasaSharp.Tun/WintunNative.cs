using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TsubasaSharp.Tun;

internal static unsafe partial class Kernel32
{
    // Wintun exports are invoked through raw function pointers, which cannot use
    // [DllImport(SetLastError = true)] capture. Calling GetLastError immediately after such a call,
    // before any other P/Invoke on the thread, reads the error Wintun left behind.
    [LibraryImport("kernel32.dll", EntryPoint = "GetLastError")]
    internal static partial uint GetLastError();
}

/// <summary>
/// Loads wintun.dll and binds the Wintun C API (https://github.com/WireGuard/wintun, api/wintun.h)
/// through unmanaged function pointers. No Wintun headers or import library are needed. Native calls
/// are not annotated with platform attributes here; callers are Windows-only code.
/// </summary>
internal sealed unsafe class WintunNative : IDisposable
{
    internal const string DefaultLibraryName = "wintun.dll";

    /// <summary>WINTUN_MAX_IP_PACKET_SIZE: largest packet accepted by WintunAllocateSendPacket.</summary>
    internal const int MaxIpPacketSize = 0xFFFF;

    internal readonly delegate* unmanaged[Stdcall]<char*, char*, Guid*, nint> CreateAdapter;
    internal readonly delegate* unmanaged[Stdcall]<char*, nint> OpenAdapter;
    internal readonly delegate* unmanaged[Stdcall]<nint, void> CloseAdapter;
    internal readonly delegate* unmanaged[Stdcall]<nint, uint, nint> StartSession;
    internal readonly delegate* unmanaged[Stdcall]<nint, void> EndSession;
    internal readonly delegate* unmanaged[Stdcall]<nint, nint> GetReadWaitEvent;
    internal readonly delegate* unmanaged[Stdcall]<nint, uint*, byte*> ReceivePacket;
    internal readonly delegate* unmanaged[Stdcall]<nint, byte*, void> ReleaseReceivePacket;
    internal readonly delegate* unmanaged[Stdcall]<nint, uint, byte*> AllocateSendPacket;
    internal readonly delegate* unmanaged[Stdcall]<nint, byte*, void> SendPacket;

    private nint _library;

    private WintunNative(nint library)
    {
        _library = library;
        CreateAdapter = (delegate* unmanaged[Stdcall]<char*, char*, Guid*, nint>)Export(library, "WintunCreateAdapter");
        OpenAdapter = (delegate* unmanaged[Stdcall]<char*, nint>)Export(library, "WintunOpenAdapter");
        CloseAdapter = (delegate* unmanaged[Stdcall]<nint, void>)Export(library, "WintunCloseAdapter");
        StartSession = (delegate* unmanaged[Stdcall]<nint, uint, nint>)Export(library, "WintunStartSession");
        EndSession = (delegate* unmanaged[Stdcall]<nint, void>)Export(library, "WintunEndSession");
        GetReadWaitEvent = (delegate* unmanaged[Stdcall]<nint, nint>)Export(library, "WintunGetReadWaitEvent");
        ReceivePacket = (delegate* unmanaged[Stdcall]<nint, uint*, byte*>)Export(library, "WintunReceivePacket");
        ReleaseReceivePacket = (delegate* unmanaged[Stdcall]<nint, byte*, void>)Export(library, "WintunReleaseReceivePacket");
        AllocateSendPacket = (delegate* unmanaged[Stdcall]<nint, uint, byte*>)Export(library, "WintunAllocateSendPacket");
        SendPacket = (delegate* unmanaged[Stdcall]<nint, byte*, void>)Export(library, "WintunSendPacket");
    }

    /// <summary>
    /// Loads wintun.dll. With a null path, standard DllImport-style probing is used (assembly
    /// directory, then the runtime native search path, e.g. the application directory). With an
    /// explicit path, the file must exist and the path must be absolute. Failures throw a descriptive
    /// DllNotFoundException / FileNotFoundException instead of a raw native error.
    /// </summary>
    public static WintunNative Load(string? explicitPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Wintun is only available on Windows.");
        }

        nint library;
        if (explicitPath is null)
        {
            if (!NativeLibrary.TryLoad(DefaultLibraryName, typeof(WintunNative).Assembly, searchPath: null, out library))
            {
                throw new DllNotFoundException(
                    $"Could not load '{DefaultLibraryName}' using the default DllImport search path. " +
                    $"Place the official Wintun DLL for {RuntimeInformation.ProcessArchitecture} next to the application or the TsubasaSharp.Tun assembly, " +
                    "or set TunDeviceOptions.WintunDllPath to its absolute path. TsubasaSharp does not bundle or install the Wintun driver.");
            }
        }
        else
        {
            if (!Path.IsPathFullyQualified(explicitPath))
            {
                throw new ArgumentException($"WintunDllPath must be an absolute path; got '{explicitPath}'.", nameof(explicitPath));
            }

            if (!File.Exists(explicitPath))
            {
                throw new FileNotFoundException(
                    $"wintun.dll was not found at the configured absolute path '{explicitPath}'. " +
                    "Download the official Wintun archive for the process architecture and point TunDeviceOptions.WintunDllPath at its wintun.dll.",
                    explicitPath);
            }

            if (!NativeLibrary.TryLoad(explicitPath, out library))
            {
                throw new DllNotFoundException(
                    $"Failed to load '{explicitPath}' as a native library for {RuntimeInformation.ProcessArchitecture}. " +
                    "The file may be corrupt, blocked by policy, or built for another architecture.");
            }
        }

        try
        {
            return new WintunNative(library);
        }
        catch
        {
            NativeLibrary.Free(library);
            throw;
        }
    }

    private static nint Export(nint library, string name)
    {
        if (!NativeLibrary.TryGetExport(library, name, out nint address))
        {
            throw new EntryPointNotFoundException(
                $"The loaded library does not export '{name}'. Use the official wintun.dll (Wintun 0.14+) matching the process architecture ({RuntimeInformation.ProcessArchitecture}).");
        }

        return address;
    }

    internal static TunDeviceException Error(string operation, uint errorCode, string hint = "")
    {
        string message;
        try
        {
            message = new Win32Exception((int)errorCode).Message;
        }
        catch
        {
            message = "unknown error";
        }

        return new TunDeviceException($"{operation} failed: Windows error {errorCode} ({message}).{hint}", (int)errorCode);
    }

    /// <summary>Frees the library handle. Function pointers must not be used after this call.</summary>
    public void Dispose()
    {
        nint library = Interlocked.Exchange(ref _library, 0);
        if (library != 0)
        {
            NativeLibrary.Free(library);
        }
    }
}
