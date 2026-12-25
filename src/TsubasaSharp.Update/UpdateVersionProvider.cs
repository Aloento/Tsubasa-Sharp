using System.Reflection;

namespace TsubasaSharp.Update;

/// <summary>Resolves the installed application version from assembly metadata with a ProductVersion-style fallback.</summary>
public static class UpdateVersionProvider
{
    /// <summary>
    /// Reads AssemblyInformationalVersionAttribute first (also accepting the SemVer prefix before '+' if the
    /// suffix is not valid SemVer metadata), then falls back to AssemblyVersion as major.minor.build.
    /// </summary>
    public static bool TryGetCurrentVersion(out UpdateSemanticVersion version, Assembly? assembly = null)
    {
        assembly ??= Assembly.GetEntryAssembly() ?? typeof(UpdateVersionProvider).Assembly;
        AssemblyInformationalVersionAttribute? attribute = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        Version? assemblyVersion = assembly.GetName().Version;
        return TryParseProductVersion(attribute?.InformationalVersion, assemblyVersion, out version);
    }

    /// <summary>Returns the current version as text, or null when no assembly version can be resolved.</summary>
    public static string? TryGetCurrentVersionText(Assembly? assembly = null) =>
        TryGetCurrentVersion(out UpdateSemanticVersion version, assembly) ? version.ToString() : null;

    internal static bool TryParseProductVersion(string? informationalVersion, Version? assemblyVersion, out UpdateSemanticVersion version)
    {
        version = default;
        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            string text = informationalVersion.Trim();
            if (UpdateSemanticVersion.TryParse(text, out version)) return true;

            // Some build systems append a non-SemVer suffix to an otherwise valid version. Drop build metadata
            // for the product-version fallback only; the update feed contract itself remains strict.
            int plus = text.IndexOf('+');
            if (plus > 0 && UpdateSemanticVersion.TryParse(text[..plus], out version)) return true;
        }

        if (assemblyVersion is not null)
        {
            int major = Math.Max(assemblyVersion.Major, 0);
            int minor = Math.Max(assemblyVersion.Minor, 0);
            int build = Math.Max(assemblyVersion.Build, 0);
            try
            {
                version = new UpdateSemanticVersion(major, minor, build);
                return true;
            }
            catch (ArgumentException)
            {
                version = default;
            }
        }
        return false;
    }
}
