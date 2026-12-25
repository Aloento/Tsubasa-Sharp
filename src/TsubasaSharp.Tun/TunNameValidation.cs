namespace TsubasaSharp.Tun;

/// <summary>Platform-independent name validation shared by the TUN adapters and their tests.</summary>
internal static class TunNameValidation
{
    internal const int LinuxMaxLength = 15; // IFNAMSIZ - 1
    internal const int WindowsMaxLength = 127; // MAX_ADAPTER_NAME - 1

    /// <summary>
    /// Validates a Linux TUN interface name. Null is allowed and means "let the kernel assign a name".
    /// The rules follow the kernel's dev_valid_name with an ASCII-only restriction (printable ASCII,
    /// no whitespace, no '/' or ':', at most 15 bytes).
    /// </summary>
    public static void ValidateLinuxInterfaceName(string? name, string paramName = "interfaceName")
    {
        if (name is null) return;
        if (name.Length == 0)
        {
            throw new ArgumentException("Linux TUN interface name must not be empty; pass null to let the kernel assign one.", paramName);
        }

        if (name.Length > LinuxMaxLength)
        {
            throw new ArgumentException($"Linux TUN interface names are limited to {LinuxMaxLength} characters (IFNAMSIZ - 1); got {name.Length}.", paramName);
        }

        if (name is "." or "..")
        {
            throw new ArgumentException($"'{name}' is not a valid Linux interface name.", paramName);
        }

        foreach (char c in name)
        {
            if (c < 0x21 || c > 0x7E || c == '/' || c == ':')
            {
                throw new ArgumentException($"Linux TUN interface name '{name}' contains an invalid character U+{(int)c:X4}; use printable ASCII without '/', ':' or whitespace.", paramName);
            }
        }
    }

    /// <summary>
    /// Validates a Wintun adapter name or tunnel type: non-empty, at most MAX_ADAPTER_NAME - 1
    /// characters and no control characters. Spaces inside the name are allowed (for example "Tsubasa TUN").
    /// </summary>
    public static void ValidateWindowsName(string? name, string paramName)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Wintun name must not be empty or whitespace.", paramName);
        }

        if (name.Length > WindowsMaxLength)
        {
            throw new ArgumentException($"Wintun names are limited to {WindowsMaxLength} characters (MAX_ADAPTER_NAME - 1); got {name.Length}.", paramName);
        }

        foreach (char c in name)
        {
            if (char.IsControl(c))
            {
                throw new ArgumentException($"Wintun name '{name}' contains a control character.", paramName);
            }
        }
    }
}
