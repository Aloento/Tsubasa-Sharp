using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>
/// Wires the Android VPN host to the production engine and supplies the process-local password provider.
/// The host is initialized automatically by <see cref="TsubasaVpnController"/> and the service. UI code that
/// owns a <see cref="ProfilePasswordStore"/> can register it once so the service can start a profile without
/// an environment variable. Passwords passed here stay in memory and are never persisted by this host.
/// </summary>
public static class TsubasaVpnAndroidHost
{
    private static readonly object Gate = new();
    private static readonly TsubasaVpnAndroidEngineFactory ProductionFactory = new();
    private static Func<string?, ClientProfile, string?>? _passwordProvider;
    private static bool _initialized;

    /// <summary>
    /// Registers the built-in Android data-plane factory unless another factory was already registered.
    /// Safe to call repeatedly and from any thread; the registration lives for the process lifetime.
    /// </summary>
    public static void EnsureInitialized()
    {
        if (Volatile.Read(ref _initialized))
            return;
        lock (Gate)
        {
            if (_initialized)
                return;
            try
            {
                if (TsubasaVpnEngineRegistry.CurrentFactory is null)
                    TsubasaVpnEngineRegistry.RegisterFactory(ProductionFactory);
            }
            catch (InvalidOperationException)
            {
                // An embedding host registered a factory first; keep that explicit choice.
            }
            Volatile.Write(ref _initialized, true);
        }
    }

    /// <summary>
    /// Registers the single in-memory password source for the active profile. Dispose the result to remove it.
    /// A null result falls back to the profile's password environment variable. The delegate must not persist
    /// the returned secret; it is consumed only while preparing the engine.
    /// </summary>
    public static IDisposable RegisterPasswordProvider(Func<ClientProfile, string?> provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return RegisterPasswordProvider((_, profile) => provider(profile));
    }

    /// <summary>
    /// Registers a provider that receives the authoritative catalog profile id as well as the profile.
    /// The id overload lets the engine resolve an in-memory password for the active profile even when
    /// another profile has the same display name or the catalog re-read produced a fresh instance.
    /// </summary>
    public static IDisposable RegisterPasswordProvider(Func<string?, ClientProfile, string?> provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        lock (Gate)
        {
            if (_passwordProvider is not null)
                throw new InvalidOperationException("A Tsubasa VPN password provider is already registered.");
            _passwordProvider = provider;
        }
        return new PasswordRegistration(provider);
    }

    /// <summary>Registers the UI's in-memory password store as the provider for the active profile.</summary>
    public static IDisposable RegisterPasswordProvider(ProfilePasswordStore passwords)
    {
        ArgumentNullException.ThrowIfNull(passwords);
        return RegisterPasswordProvider((profileId, profile) =>
            string.IsNullOrEmpty(profileId) ? passwords.ResolveFor(profile) : passwords.ResolveFor(profileId, profile));
    }

    internal static string? ResolvePassword(ClientProfile profile) => ResolvePassword(null, profile);

    internal static string? ResolvePassword(string? profileId, ClientProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        Func<string?, ClientProfile, string?>? provider = Volatile.Read(ref _passwordProvider);
        if (provider is not null)
        {
            try
            {
                string? provided = provider(profileId, profile);
                if (!string.IsNullOrEmpty(provided))
                    return provided;
            }
            catch (Exception)
            {
                // A failing provider must not turn into a leaked exception message or a persisted secret.
            }
        }

        try
        {
            string? environment = Environment.GetEnvironmentVariable(profile.PasswordEnvironmentVariable);
            return string.IsNullOrEmpty(environment) ? null : environment;
        }
        catch (System.Security.SecurityException)
        {
            return null;
        }
    }

    private static void UnregisterPasswordProvider(Func<string?, ClientProfile, string?> provider)
    {
        lock (Gate)
        {
            if (ReferenceEquals(_passwordProvider, provider))
                _passwordProvider = null;
        }
    }

    private sealed class PasswordRegistration : IDisposable
    {
        private readonly Func<string?, ClientProfile, string?> _provider;
        private int _disposed;

        public PasswordRegistration(Func<string?, ClientProfile, string?> provider)
        {
            _provider = provider;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                UnregisterPasswordProvider(_provider);
        }
    }
}
