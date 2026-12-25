using System.Globalization;

namespace TsubasaSharp.SystemProxy;

/// <summary>
/// Parsers for the English <c>networksetup</c> output consumed by <see cref="MacOsSystemProxyBackend"/>.
/// Unrecognized or incomplete output raises <see cref="FormatException"/>, which the backend maps to a
/// stable proxy error code. Localized macOS installations can change the text (for example the disabled
/// services banner or the empty bypass list message) and are not parsed reliably.
/// </summary>
internal static class NetworkSetupOutput
{
    public static string[] ParseEnabledServices(string stdout)
    {
        var services = new List<string>();
        foreach (var rawLine in SplitLines(stdout))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("An asterisk", StringComparison.OrdinalIgnoreCase) &&
                line.Contains("denotes", StringComparison.OrdinalIgnoreCase) &&
                line.Contains("disabled", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (line[0] == '*')
            {
                // networksetup prefixes disabled network services with an asterisk.
                continue;
            }

            services.Add(line);
        }

        return services.ToArray();
    }

    public static MacOsProxyEndpointSettings ParseProxy(string stdout)
    {
        var values = ParseKeyValues(stdout);
        var enabled = ParseEnabled(Require(values, "Enabled"));
        var server = Require(values, "Server");
        var port = ParsePort(Require(values, "Port"));
        return new MacOsProxyEndpointSettings { Enabled = enabled, Server = server, Port = port };
    }

    public static MacOsAutoProxySettings ParseAutoProxy(string stdout)
    {
        var values = ParseKeyValues(stdout);
        var enabled = ParseEnabled(Require(values, "Enabled"));
        var url = Require(values, "URL");
        if (string.Equals(url, "(null)", StringComparison.OrdinalIgnoreCase))
        {
            url = string.Empty;
        }

        return new MacOsAutoProxySettings { Enabled = enabled, Url = url };
    }

    public static string[] ParseBypassDomains(string stdout)
    {
        var trimmed = stdout.Trim();
        if (trimmed.Length == 0)
        {
            return [];
        }

        if (trimmed.StartsWith("There aren't any bypass domains", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("There aren\u2019t any bypass domains", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("There are no bypass domains", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        return SplitLines(trimmed)
            .Select(static line => line.Trim())
            .Where(static line => line.Length > 0)
            .ToArray();
    }

    private static Dictionary<string, string> ParseKeyValues(string stdout)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in SplitLines(stdout))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var separator = line.IndexOf(':');
            if (separator <= 0)
            {
                throw new FormatException($"Unrecognized networksetup output line: '{line}'.");
            }

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            values[key] = value;
        }

        return values;
    }

    private static string Require(Dictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var value)
            ? value
            : throw new FormatException($"networksetup output is missing the '{key}' field.");

    private static bool ParseEnabled(string text) =>
        text.ToLowerInvariant() switch
        {
            "yes" => true,
            "no" => false,
            _ => throw new FormatException($"networksetup reported an unrecognized Enabled value: '{text}'."),
        };

    private static int ParsePort(string text)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 0 or > 65535)
        {
            throw new FormatException($"networksetup reported an invalid proxy port: '{text}'.");
        }

        return port;
    }

    private static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
}
