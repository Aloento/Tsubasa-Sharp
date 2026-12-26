namespace TsubasaSharp.App.Avalonia.Platforms.iOS;

/// <summary>
/// Pure ownership ledger for derived session keys in the shared keychain. There is one keychain item per profile catalog id,
/// so a newer save for that id replaces the old item while saves for other ids are independent. A cleanup
/// for (profileId, generation) is allowed only while that exact generation still owns the item.
/// </summary>
internal sealed class IosTunnelSecretLedger
{
    private readonly Dictionary<string, long> _owners = new(StringComparer.Ordinal);

    internal void Record(string profileId, long generation)
    {
        ArgumentException.ThrowIfNullOrEmpty(profileId);
        if (generation <= 0)
            throw new ArgumentOutOfRangeException(nameof(generation));
        _owners[profileId] = generation;
    }

    internal bool IsCurrent(string profileId, long generation)
        => generation > 0
            && _owners.TryGetValue(profileId, out long current)
            && current == generation;

    internal void Forget(string profileId, long generation)
    {
        if (generation <= 0)
            return;
        if (_owners.TryGetValue(profileId, out long current) && current == generation)
            _owners.Remove(profileId);
    }
}
