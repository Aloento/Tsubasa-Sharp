namespace TsubasaSharp.Update;

/// <summary>Inputs a future platform installer needs when turning a staged update into an installation plan.</summary>
public sealed record UpdateInstallOptions
{
    /// <summary>Directory the installer may use for extraction or helper files. If null the installer chooses its own app-owned path.</summary>
    public string? ExtractionDirectory { get; init; }

    /// <summary>Additional arguments forwarded to a platform installer. Never derived from feed text.</summary>
    public IReadOnlyList<string> InstallerArguments { get; init; } = [];
}

/// <summary>
/// Inert install plan for UI confirmation and a future platform handoff. Constructing or holding a plan performs
/// no extraction, process launch, elevation or file replacement.
/// </summary>
public sealed record UpdateInstallPlan
{
    public required UpdateInstallDescriptor Descriptor { get; init; }

    /// <summary>App-selected directory for extracted files, when the install requires extraction.</summary>
    public string? ExtractionDirectory { get; init; }

    /// <summary>Expected extracted entry point (for example an executable or archive root), when applicable.</summary>
    public string? ExtractedEntryPoint { get; init; }

    /// <summary>Optional command and arguments for a platform installer. The settings UI must show this to the user before execution.</summary>
    public IReadOnlyList<string> InstallCommand { get; init; } = [];

    /// <summary>Human-readable next steps for the confirmation UI. Must not contain untrusted feed text.</summary>
    public string? Instructions { get; init; }
}

/// <summary>
/// Platform handoff seam for a future implementation. CreatePlan must be pure and must reject descriptors that do
/// not belong to this installer's platform. InstallAsync is the only place that may hand off to an OS installer,
/// and is intentionally not implemented by this library; there is no fake OS replacement here.
/// </summary>
public interface IUpdateInstaller
{
    UpdatePlatform Platform { get; }

    /// <summary>
    /// Builds a safe plan for a staged, verified descriptor. Implementations should verify the descriptor is for
    /// Platform and that descriptor.AssetPath is inside the app's private updates root before showing or executing a plan.
    /// </summary>
    UpdateInstallPlan CreatePlan(UpdateInstallDescriptor descriptor, UpdateInstallOptions options);

    /// <summary>Performs the planned install after explicit user confirmation and, if needed, elevation.</summary>
    Task InstallAsync(UpdateInstallPlan plan, CancellationToken cancellationToken = default);
}
