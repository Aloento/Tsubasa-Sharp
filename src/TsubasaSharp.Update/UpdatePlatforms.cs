using System.Runtime.InteropServices;

namespace TsubasaSharp.Update;

/// <summary>Operating-system families named by the update feed contract.</summary>
public enum UpdatePlatform
{
    Windows,
    Linux,
    Macos,
    Android,
}

/// <summary>Artifact kinds named by the update feed contract.</summary>
public enum UpdateAssetKind
{
    Installer,
    Cli,
    Desktop,
    Apk,
}

/// <summary>Feed string mappings and host detection for update platforms and asset kinds.</summary>
public static class UpdatePlatforms
{
    public static string ToFeedValue(UpdatePlatform platform) => platform switch
    {
        UpdatePlatform.Windows => "windows",
        UpdatePlatform.Linux => "linux",
        UpdatePlatform.Macos => "macos",
        UpdatePlatform.Android => "android",
        _ => throw new ArgumentOutOfRangeException(nameof(platform)),
    };

    public static string ToFeedValue(UpdateAssetKind kind) => kind switch
    {
        UpdateAssetKind.Installer => "installer",
        UpdateAssetKind.Cli => "cli",
        UpdateAssetKind.Desktop => "desktop",
        UpdateAssetKind.Apk => "apk",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static bool TryParsePlatform(string? value, out UpdatePlatform platform)
    {
        switch (value)
        {
            case "windows": platform = UpdatePlatform.Windows; return true;
            case "linux": platform = UpdatePlatform.Linux; return true;
            case "macos": platform = UpdatePlatform.Macos; return true;
            case "android": platform = UpdatePlatform.Android; return true;
            default: platform = default; return false;
        }
    }

    public static bool TryParseAssetKind(string? value, out UpdateAssetKind kind)
    {
        switch (value)
        {
            case "installer": kind = UpdateAssetKind.Installer; return true;
            case "cli": kind = UpdateAssetKind.Cli; return true;
            case "desktop": kind = UpdateAssetKind.Desktop; return true;
            case "apk": kind = UpdateAssetKind.Apk; return true;
            default: kind = default; return false;
        }
    }

    /// <summary>Returns the platform family of the current process, or null when this OS is not in the feed contract.</summary>
    public static UpdatePlatform? DetectCurrentPlatform()
    {
        // Check Android before Linux: Android hosts may report the Linux platform identifier as well.
        if (OperatingSystem.IsAndroid()) return UpdatePlatform.Android;
        if (OperatingSystem.IsWindows()) return UpdatePlatform.Windows;
        if (OperatingSystem.IsLinux()) return UpdatePlatform.Linux;
        if (OperatingSystem.IsMacOS()) return UpdatePlatform.Macos;
        return null;
    }

    /// <summary>
    /// Portable .NET runtime identifier (for example win-x64, linux-x64, osx-arm64) derived from the current OS
    /// and architecture. Returns null for Android (which uses ABIs) and unknown architectures.
    /// </summary>
    public static string? DetectRuntimeIdentifier(UpdatePlatform? platform = null)
    {
        var resolved = platform ?? DetectCurrentPlatform();
        string prefix;
        switch (resolved)
        {
            case UpdatePlatform.Windows: prefix = "win"; break;
            case UpdatePlatform.Linux: prefix = "linux"; break;
            case UpdatePlatform.Macos: prefix = "osx"; break;
            default: return null;
        }

        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.X86 => "x86",
            Architecture.Arm64 => "arm64",
            Architecture.Arm => "arm",
            Architecture.S390x => "s390x",
            Architecture.LoongArch64 => "loongarch64",
            _ => null,
        };
        return arch is null ? null : prefix + "-" + arch;
    }

    /// <summary>Android ABI names for the current process architecture (empty when unknown).</summary>
    public static IReadOnlyList<string> DetectAndroidAbis() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => ["arm64-v8a"],
        Architecture.Arm => ["armeabi-v7a"],
        Architecture.X86 => ["x86"],
        Architecture.X64 => ["x86_64"],
        _ => [],
    };
}
