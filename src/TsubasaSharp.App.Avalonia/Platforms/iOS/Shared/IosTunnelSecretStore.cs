using System.Security.Cryptography;
using Foundation;
using Security;

namespace TsubasaSharp.App.Avalonia.Platforms.iOS;

/// <summary>Raised when a shared-keychain operation did not succeed. The message contains only the status code.</summary>
internal sealed class IosKeychainException : Exception
{
    internal IosKeychainException(string operation, SecStatusCode status)
        : base("The shared iOS keychain " + operation + " operation failed (" + status + ").")
    {
        Status = status;
    }

    internal SecStatusCode Status { get; }
}

/// <summary>
/// Shares the derived raw-IP session PSK between the host app and its packet-tunnel extension through one
/// generic keychain item per profile catalog id. Items live in the App Group access group
/// (<c>kSecAttrAccessGroup =</c> the App Group name, which Apple allows without a separate
/// keychain-access-groups entitlement) and require the App Groups entitlement on both targets.
/// The host derives the 32-byte key before saving it, so the extension never repeats the memory-hard
/// derivation inside its smaller memory budget. No password, PSK or configuration value is written to
/// files, captured in logs or put into ProviderConfiguration. The extension reads the key and zeroes its copy.
/// </summary>
internal static class IosTunnelSecretStore
{
    private const int PskLength = 32;

    /// <summary>Stores or replaces the derived 32-byte session key for one profile id.</summary>
    internal static void Save(string profileId, ReadOnlySpan<byte> psk)
    {
        ArgumentException.ThrowIfNullOrEmpty(profileId);
        if (psk.Length != PskLength)
            throw new ArgumentException("The iOS tunnel session key must be 32 bytes.", nameof(psk));

        byte[] bytes = psk.ToArray();
        try
        {
            using NSData value = NSData.FromArray(bytes);
            using SecRecord query = CreateQuery(profileId);
            using var attributes = new SecRecord(SecKind.GenericPassword)
            {
                ValueData = value,
                Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly,
                IsSensitive = true,
            };

            SecStatusCode status = SecKeyChain.Update(query, attributes);
            if (status == SecStatusCode.ItemNotFound)
            {
                using SecRecord item = CreateQuery(profileId);
                item.ValueData = value;
                item.Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly;
                item.IsSensitive = true;
                status = SecKeyChain.Add(item);
            }

            if (status != SecStatusCode.Success)
                throw new IosKeychainException("store", status);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>Reads a derived key for one profile id, or returns null when no valid item exists.</summary>
    internal static byte[]? TryRead(string profileId)
    {
        if (string.IsNullOrEmpty(profileId))
            return null;

        using SecRecord query = CreateQuery(profileId);
        using SecRecord? record = SecKeyChain.QueryAsRecord(query, out SecStatusCode status);
        if (status == SecStatusCode.ItemNotFound)
            return null;
        if (status != SecStatusCode.Success)
            throw new IosKeychainException("read", status);
        if (record?.ValueData is not { Length: PskLength } data)
            return null;

        return data.ToArray();
    }

    /// <summary>Removes the derived key for one profile id when it exists.</summary>
    internal static void Remove(string profileId)
    {
        if (string.IsNullOrEmpty(profileId))
            return;
        using SecRecord query = CreateQuery(profileId);
        SecStatusCode status = SecKeyChain.Remove(query);
        if (status is not (SecStatusCode.Success or SecStatusCode.ItemNotFound))
            throw new IosKeychainException("delete", status);
    }

    private static SecRecord CreateQuery(string profileId) => new(SecKind.GenericPassword)
    {
        Service = IosTunnelConstants.KeychainService,
        Account = profileId,
        AccessGroup = IosTunnelConstants.AppGroupId,
    };
}
