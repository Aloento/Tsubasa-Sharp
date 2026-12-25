using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Presentation;

/// <summary>Narrow catalog surface used by <see cref="ProfilesViewModel"/>; the production adapter is a pass-through.</summary>
public interface IProfileCatalog
{
    string DirectoryPath { get; }
    Task<ClientProfileCatalogSnapshot> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(string id, ClientProfile profile, CancellationToken ct = default);
    Task<ClientProfile> ReadAsync(string id, CancellationToken ct = default);
    Task<bool> ExistsAsync(string id, CancellationToken ct = default);
    Task<bool> DeleteAsync(string id, CancellationToken ct = default);
    Task<ClientProfileActiveState> GetActiveAsync(CancellationToken ct = default);
    Task SetActiveIdAsync(string id, CancellationToken ct = default);
    Task ClearActiveAsync(CancellationToken ct = default);
}

/// <summary>Pass-through adapter over <see cref="ClientProfileCatalog"/>.</summary>
public sealed class ProfileCatalogService : IProfileCatalog
{
    private readonly ClientProfileCatalog _catalog;

    public ProfileCatalogService(ClientProfileCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        _catalog = catalog;
    }

    public string DirectoryPath => _catalog.DirectoryPath;
    public Task<ClientProfileCatalogSnapshot> LoadAsync(CancellationToken ct = default) => _catalog.LoadAsync(ct);
    public Task SaveAsync(string id, ClientProfile profile, CancellationToken ct = default) => _catalog.SaveAsync(id, profile, ct);
    public Task<ClientProfile> ReadAsync(string id, CancellationToken ct = default) => _catalog.ReadAsync(id, ct);
    public Task<bool> ExistsAsync(string id, CancellationToken ct = default) => _catalog.ExistsAsync(id, ct);
    public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => _catalog.DeleteAsync(id, ct);
    public Task<ClientProfileActiveState> GetActiveAsync(CancellationToken ct = default) => _catalog.GetActiveAsync(ct);
    public Task SetActiveIdAsync(string id, CancellationToken ct = default) => _catalog.SetActiveIdAsync(id, ct);
    public Task ClearActiveAsync(CancellationToken ct = default) => _catalog.ClearActiveAsync(ct);
}
