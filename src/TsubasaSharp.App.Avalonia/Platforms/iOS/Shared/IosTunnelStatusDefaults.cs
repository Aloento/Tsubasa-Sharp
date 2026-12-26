using Foundation;
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.App.Avalonia.Platforms.iOS;

/// <summary>Publishes and reads the Layer 3 snapshot in shared App Group defaults for the packet-tunnel extension.</summary>
internal static class IosTunnelStatusDefaults
{
    internal static void Publish(string profileId, ClientTunnelStatus status)
    {
        ArgumentException.ThrowIfNullOrEmpty(profileId);
        ArgumentNullException.ThrowIfNull(status);
        string json = new IosTunnelStatusRecord
        {
            SchemaVersion = IosTunnelStatusRecord.CurrentSchemaVersion,
            ProfileId = profileId,
            Status = status,
        }.ToJson();
        using var defaults = new NSUserDefaults(IosTunnelConstants.AppGroupId);
        defaults.SetString(json, IosTunnelConstants.AppGroupTunnelStatusKey);
    }

    internal static ClientTunnelStatus? TryRead(string profileId)
    {
        try
        {
            using var defaults = new NSUserDefaults(IosTunnelConstants.AppGroupId);
            string? json = defaults.StringForKey(IosTunnelConstants.AppGroupTunnelStatusKey);
            return IosTunnelStatusRecord.TryParse(json, profileId, out ClientTunnelStatus? status) ? status : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static void Clear()
    {
        try
        {
            using var defaults = new NSUserDefaults(IosTunnelConstants.AppGroupId);
            defaults.RemoveObject(IosTunnelConstants.AppGroupTunnelStatusKey);
        }
        catch (Exception)
        {
        }
    }
}
