using TsubasaSharp.Client.Core;
using TsubasaSharp.Share;

namespace TsubasaSharp.Presentation;

/// <summary>
/// Maps a catalog profile to the share payload used by <see cref="ShareUriCodec"/> and
/// <see cref="ShareExport"/>. The caller supplies the password separately so secret-free exports never
/// need to read a real one.
/// </summary>
public static class ShareProfileMapping
{
    /// <summary>Copies every shareable profile field, including the carrier policy, upstream streams and QUIC look name.</summary>
    public static ShareProfile FromClientProfile(ClientProfile profile, string password)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(password);
        return new ShareProfile
        {
            Name = profile.Name,
            ServerHost = profile.ServerHost,
            ServerPort = profile.ServerPort,
            FecGeneration = profile.FecGeneration,
            FecRepairs = profile.FecRepairs,
            Harq = profile.Harq,
            Reorder = profile.Reorder,
            ObfsPrefix = profile.ObfsPrefix,
            Carrier = profile.Carrier,
            UpstreamStreams = profile.UpstreamStreams,
            LookName = profile.LookName,
            PasswordEnvironmentVariable = profile.PasswordEnvironmentVariable,
            Password = password,
        };
    }
}
