using Microsoft.Win32;
using Windows.Security.Cryptography;
using Windows.Storage;
using Windows.Storage.Provider;

namespace ImmichTray.CloudFiles;

/// <summary>
/// Registers the Immich folder as a cloud sync root (this is what adds it to Explorer's
/// sidebar with cloud status icons), and hooks up the thumbnail provider.
/// </summary>
internal static class SyncRootRegistrar
{
    /// <summary>
    /// Full: a program that opens a photo waits until all of it is here. With Progressive, programs can
    /// read a file while it is still arriving; Discord once uploaded a photo with zeros where parts were missing.
    /// </summary>
    private const StorageProviderHydrationPolicy DownloadPolicy = StorageProviderHydrationPolicy.Full;

    private const string SyncRootManagerKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager";

    /// <summary>Returns the folder our sync root is registered at, or null.</summary>
    public static string? GetRegisteredPath()
    {
        try
        {
            foreach (var root in StorageProviderSyncRootManager.GetCurrentSyncRoots())
            {
                if (string.Equals(root.Id, AppInfo.SyncRootId, StringComparison.OrdinalIgnoreCase))
                    return root.Path?.Path;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Could not list sync roots", ex);
        }

        // Windows leaves some registered folders out of that list (seen for a folder under AppData),
        // so also read the registration itself.
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{SyncRootManagerKey}\{AppInfo.SyncRootId}\UserSyncRoots");
            if (key?.GetValue(AppInfo.UserSid) is string path && path.Length > 0) return path;
        }
        catch (Exception ex)
        {
            Log.Warn("Could not read the sync root registration", ex);
        }
        return null;
    }

    /// <summary>Puts the thumbnail provider registration back if something removed it.</summary>
    public static void EnsureThumbnailProvider()
    {
        if (AppInfo.IsTestProfile) return;
        try
        {
            using var server = Registry.CurrentUser.OpenSubKey($@"Software\Classes\CLSID\{AppInfo.ThumbnailProviderClsid:B}\LocalServer32");
            using var root = Registry.LocalMachine.OpenSubKey($@"{SyncRootManagerKey}\{AppInfo.SyncRootId}");
            var serverOk = server?.GetValue("") as string == $"\"{AppInfo.ExePath}\"";
            var rootOk = root == null || root.GetValue("ThumbnailProvider") is string;
            if (serverOk && rootOk) return;
            Log.Info("Thumbnail provider registration was missing; restoring it");
        }
        catch (Exception ex)
        {
            Log.Warn("Could not check the thumbnail provider registration", ex);
        }
        RegisterThumbnailProvider();
    }

    /// <summary>
    /// The policy a folder is registered with, or null. Asks the Cloud Files API directly:
    /// StorageProviderSyncRootManager doesn't find some registered folders (seen under AppData).
    /// </summary>
    internal static unsafe StorageProviderHydrationPolicy? GetDownloadPolicy(string path)
    {
        const int size = 4096; // room for the provider name and identity that follow the fixed part
        var buf = stackalloc byte[size];
        var hr = Native.CfGetSyncRootInfoByPath(path, Native.CF_SYNC_ROOT_INFO_STANDARD, buf, size, out _);
        if (hr < 0)
        {
            Log.Warn($"Could not read the sync root's download policy (0x{hr:X8})");
            return null;
        }
        // CF_SYNC_ROOT_STANDARD_INFO: SyncRootFileId(8) HydrationPolicy.Primary(2) ... Same values as the WinRT enum.
        return (StorageProviderHydrationPolicy)(*(ushort*)(buf + 8));
    }

    /// <summary>
    /// Registers the folder again if an older version set it up with another download policy.
    /// Windows updates the registration in place: files, downloads and pins stay as they are.
    /// </summary>
    public static async Task UpdateRegistrationAsync(string path)
    {
        try
        {
            if (GetDownloadPolicy(path) == DownloadPolicy) return;
            Log.Info("The folder was registered with an older download policy; updating it");
            await RegisterAsync(path);
        }
        catch (Exception ex)
        {
            // The folder still works with the old policy.
            Log.Warn("Could not update the sync root registration", ex);
        }
    }

    public static async Task RegisterAsync(string path)
    {
        Directory.CreateDirectory(path);
        var folder = await StorageFolder.GetFolderFromPathAsync(path);
        var info = new StorageProviderSyncRootInfo
        {
            Id = AppInfo.SyncRootId,
            Path = folder,
            DisplayNameResource = AppInfo.IsTestProfile ? $"Immich ({AppInfo.Profile})" : "Immich",
            IconResource = AppInfo.ExePath + ",0",
            HydrationPolicy = DownloadPolicy,
            HydrationPolicyModifier = StorageProviderHydrationPolicyModifier.AutoDehydrationAllowed,
            PopulationPolicy = StorageProviderPopulationPolicy.Full,
            InSyncPolicy = StorageProviderInSyncPolicy.Default,
            HardlinkPolicy = StorageProviderHardlinkPolicy.None,
            ShowSiblingsAsGroup = false,
            Version = "1.0",
            AllowPinning = true,
            ProtectionMode = StorageProviderProtectionMode.Unknown,
            Context = CryptographicBuffer.ConvertStringToBinary(AppInfo.SyncRootId, BinaryStringEncoding.Utf8),
        };
        StorageProviderSyncRootManager.Register(info);
        Log.Info($"Registered sync root {AppInfo.SyncRootId} at {path}");
        RegisterThumbnailProvider();
    }

    public static void Unregister()
    {
        try
        {
            StorageProviderSyncRootManager.Unregister(AppInfo.SyncRootId);
            Log.Info("Unregistered sync root");
        }
        catch (Exception ex)
        {
            Log.Warn("Unregistering the sync root failed", ex);
        }
    }

    /// <summary>
    /// Points Explorer at our thumbnail provider for files that are not downloaded yet.
    /// The class itself is served out-of-process by this exe (see ThumbnailServer).
    /// </summary>
    public static void RegisterThumbnailProvider()
    {
        if (AppInfo.IsTestProfile) return; // the COM class is shared with the installed copy
        var clsid = AppInfo.ThumbnailProviderClsid.ToString("B");
        try
        {
            using (var cls = Registry.CurrentUser.CreateSubKey($@"Software\Classes\CLSID\{clsid}"))
            {
                cls.SetValue("", "Immich Tray thumbnail provider");
                using var server = cls.CreateSubKey("LocalServer32");
                server.SetValue("", $"\"{AppInfo.ExePath}\"");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Could not register the thumbnail COM class", ex);
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{SyncRootManagerKey}\{AppInfo.SyncRootId}", writable: true);
            if (key == null)
            {
                Log.Warn("Sync root registry key not found; thumbnails for online-only files will be generic icons");
                return;
            }
            key.SetValue("ThumbnailProvider", clsid, RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            Log.Warn("Could not register the thumbnail provider for the sync root", ex);
        }
    }

    public static void UnregisterThumbnailClass()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\CLSID\{AppInfo.ThumbnailProviderClsid:B}", throwOnMissingSubKey: false);
        }
        catch (Exception ex)
        {
            Log.Warn("Could not remove the thumbnail COM class", ex);
        }
    }
}
