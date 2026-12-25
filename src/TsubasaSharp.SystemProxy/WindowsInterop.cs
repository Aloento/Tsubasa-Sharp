using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace TsubasaSharp.SystemProxy;

/// <summary>
/// Abstraction over the four HKCU Internet Settings values managed by the Windows backend.
/// Tests inject an in-memory implementation so the real registry is never touched.
/// </summary>
public interface IWindowsRegistry
{
    /// <summary>Returns the value under <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings</c>, or null when absent.</summary>
    WindowsRegistryValue? GetValue(string valueName);

    /// <summary>Writes (or replaces) the named value, preserving the supplied registry value kind.</summary>
    void SetValue(string valueName, WindowsRegistryValue value);

    /// <summary>Deletes the named value; a missing value is not an error.</summary>
    void DeleteValue(string valueName);
}

/// <summary>WinINet change notifications; separate from <see cref="IWindowsRegistry"/> so tests can observe ordering.</summary>
public interface IWinInetNotifier
{
    /// <summary>Broadcasts <c>WM_SETTINGCHANGE</c> (<c>InternetSetOption(INTERNET_OPTION_SETTINGS_CHANGED=39)</c>).</summary>
    void NotifySettingsChanged();

    /// <summary>Refreshes the WinINet session (<c>InternetSetOption(INTERNET_OPTION_REFRESH=37)</c>).</summary>
    void Refresh();
}

/// <summary>
/// Real WinINet notifier. The backend calls <see cref="NotifySettingsChanged"/> first and
/// <see cref="Refresh"/> second after every successful settings write.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WinInetNotifier : IWinInetNotifier
{
    internal const int InternetOptionSettingsChanged = 39;
    internal const int InternetOptionRefresh = 37;

    public void NotifySettingsChanged() => SetOption(InternetOptionSettingsChanged);

    public void Refresh() => SetOption(InternetOptionRefresh);

    private static void SetOption(int option)
    {
        if (!InternetSetOptionW(IntPtr.Zero, option, IntPtr.Zero, 0))
        {
            var error = Marshal.GetLastPInvokeError();
            throw new Win32Exception(error, $"InternetSetOption({option}) failed with Win32 error {error}.");
        }
    }

    [LibraryImport("wininet.dll", EntryPoint = "InternetSetOptionW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InternetSetOptionW(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsRegistry : IWindowsRegistry
{
    public WindowsRegistryValue? GetValue(string valueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(WindowsSystemProxyBackend.RegistrySubKeyPath, writable: false);
        if (key is null)
        {
            return null;
        }

        var raw = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (raw is null)
        {
            return null;
        }

        var kind = key.GetValueKind(valueName);
        return kind switch
        {
            RegistryValueKind.String => WindowsRegistryValue.FromString(
                raw as string ?? throw new InvalidDataException($"Registry value '{valueName}' is not a string.")),
            RegistryValueKind.ExpandString => WindowsRegistryValue.FromString(
                raw as string ?? throw new InvalidDataException($"Registry value '{valueName}' is not a string."),
                expandable: true),
            RegistryValueKind.DWord => raw switch
            {
                int number => WindowsRegistryValue.FromDWord(number),
                uint number => WindowsRegistryValue.FromDWord(unchecked((int)number)),
                _ => throw new InvalidDataException($"Registry value '{valueName}' is not a DWORD."),
            },
            _ => throw new NotSupportedException(
                $"Registry value '{valueName}' has registry type '{kind}', which is not supported by the Windows system proxy backend."),
        };
    }

    public void SetValue(string valueName, WindowsRegistryValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        using var key = Registry.CurrentUser.CreateSubKey(WindowsSystemProxyBackend.RegistrySubKeyPath, writable: true)
            ?? throw new IOException("Unable to open the current user's Internet Settings registry key for writing.");
        switch (value.Kind)
        {
            case WindowsRegistryValueKind.String:
                key.SetValue(valueName, value.StringValue!, RegistryValueKind.String);
                break;
            case WindowsRegistryValueKind.ExpandString:
                key.SetValue(valueName, value.StringValue!, RegistryValueKind.ExpandString);
                break;
            case WindowsRegistryValueKind.DWord:
                key.SetValue(valueName, value.DWordValue!.Value, RegistryValueKind.DWord);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(value), value.Kind, "Unsupported registry value kind.");
        }
    }

    public void DeleteValue(string valueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(WindowsSystemProxyBackend.RegistrySubKeyPath, writable: true);
        key?.DeleteValue(valueName, throwOnMissingValue: false);
    }
}
