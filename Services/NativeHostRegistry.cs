using System;
using System.IO;
using System.Text.Json;
using DynamicIsland.Helpers;
using Microsoft.Win32;

namespace DynamicIsland.Services;

/// <summary>
/// Registers/unregisters the Native Messaging host manifest for Chromium
/// browsers (Chrome, Edge, Brave) via both file-system manifests AND
/// Windows Registry entries. On Windows, browsers check the registry first —
/// without it, "Specified native messaging host not found" occurs even when
/// the manifest JSON file exists.
/// </summary>
public static class NativeHostRegistry
{
    private const string HostName = "com.halobar.websitetracking";

    private static readonly string[] BrowserManifestDirs =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"Google\Chrome\User Data\NativeMessagingHosts"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"Microsoft\Edge\User Data\NativeMessagingHosts"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"BraveSoftware\Brave-Browser\User Data\NativeMessagingHosts"),
    ];

    // Registry paths where browsers look for native messaging hosts on Windows.
    private static readonly string[] BrowserRegistryPaths =
    [
        @"Software\Google\Chrome\NativeMessagingHosts",
        @"Software\Microsoft\Edge\NativeMessagingHosts",
        @"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts",
    ];

    /// <summary>
    /// Writes the native messaging host manifest to browser directories AND
    /// registers the path in the Windows Registry for each supported browser.
    /// </summary>
    public static void RegisterAll(string extensionDir, string extensionId = "")
    {
        if (string.IsNullOrEmpty(extensionId))
        {
            Logger.Info("NativeHostRegistry: no extension ID configured — skipping manifest registration");
            return;
        }

        var hostExe = GetHostExePath();
        if (string.IsNullOrEmpty(hostExe) || !File.Exists(hostExe))
        {
            Logger.Info($"NativeHostRegistry: host exe not found at {hostExe}");
            return;
        }

        var manifest = new
        {
            name = HostName,
            description = "Halo Bar Website Tracking",
            path = hostExe,
            type = "stdio",
            allowed_origins = new[] { $"chrome-extension://{extensionId}/" }
        };

        var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });

        // 1. Write manifest JSON files to browser directories.
        for (int i = 0; i < BrowserManifestDirs.Length; i++)
        {
            var dir = BrowserManifestDirs[i];
            try
            {
                Directory.CreateDirectory(dir);
                var filePath = Path.Combine(dir, $"{HostName}.json");
                File.WriteAllText(filePath, json);
                Logger.Info($"NativeHostRegistry: manifest written to {filePath}");

                // 2. Register in Windows Registry so the browser finds it.
                RegisterInRegistry(i, filePath);
            }
            catch (Exception ex)
            {
                Logger.Error($"NativeHostRegistry: failed to register in {dir}", ex);
            }
        }
    }

    /// <summary>Removes manifest files and registry entries.</summary>
    public static void UnregisterAll()
    {
        for (int i = 0; i < BrowserManifestDirs.Length; i++)
        {
            var dir = BrowserManifestDirs[i];
            try
            {
                var filePath = Path.Combine(dir, $"{HostName}.json");
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                    Logger.Info($"NativeHostRegistry: unregistered from {dir}");
                }

                UnregisterFromRegistry(i);
            }
            catch (Exception ex)
            {
                Logger.Error($"NativeHostRegistry: failed to unregister from {dir}", ex);
            }
        }
    }

    private static void RegisterInRegistry(int browserIndex, string manifestPath)
    {
        try
        {
            var regPath = Path.Combine(BrowserRegistryPaths[browserIndex], HostName);
            using var key = Registry.CurrentUser.CreateSubKey(regPath);
            if (key != null)
            {
                key.SetValue("", manifestPath, RegistryValueKind.String);
                Logger.Info($"NativeHostRegistry: registry entry created at HKCU\\{regPath}");
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"NativeHostRegistry: failed to write registry for {BrowserRegistryPaths[browserIndex]}", ex);
        }
    }

    private static void UnregisterFromRegistry(int browserIndex)
    {
        try
        {
            var regPath = Path.Combine(BrowserRegistryPaths[browserIndex], HostName);
            Registry.CurrentUser.DeleteSubKeyTree(regPath, throwOnMissingSubKey: false);
            Logger.Info($"NativeHostRegistry: registry entry removed from HKCU\\{regPath}");
        }
        catch (Exception ex)
        {
            Logger.Error($"NativeHostRegistry: failed to remove registry for {BrowserRegistryPaths[browserIndex]}", ex);
        }
    }

    private static string GetHostExePath()
    {
        var appDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (string.IsNullOrEmpty(appDir)) return "";
        var primary = Path.Combine(appDir, "host", "WebsiteTrackingHost.exe");
        if (File.Exists(primary)) return primary;
        var sibling = Path.Combine(appDir, "..", "host", "bin", "publish", "WebsiteTrackingHost.exe");
        var fullPath = Path.GetFullPath(sibling);
        return fullPath;
    }
}
