using System;
using System.IO;
using System.Text.Json;
using DynamicIsland.Services;

namespace DynamicIsland.Helpers;

/// <summary>
/// Persists website usage to %LOCALAPPDATA%\DynamicIsland\website-usage.json.
/// Atomic write (tmp + move), never throws — same contract as AppUsageStore.
/// </summary>
public static class WebsiteUsageStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DynamicIsland",
        "website-usage.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    public static WebsiteUsageSnapshot Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new WebsiteUsageSnapshot();
            var json = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(json)) return new WebsiteUsageSnapshot();
            var snapshot = JsonSerializer.Deserialize<WebsiteUsageSnapshot>(json);
            return snapshot ?? new WebsiteUsageSnapshot();
        }
        catch (Exception ex)
        {
            Logger.Info($"[WEBSITE] Load failed: {ex.Message}");
            return new WebsiteUsageSnapshot();
        }
    }

    public static void Save(WebsiteUsageSnapshot snapshot)
    {
        var tmp = FilePath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var json = JsonSerializer.Serialize(snapshot, Options);
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, true);
        }
        catch (Exception ex)
        {
            Logger.Info($"[WEBSITE] Save failed: {ex.Message}");
            try { File.Delete(tmp); } catch { /* best effort */ }
        }
    }
}
