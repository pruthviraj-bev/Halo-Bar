using System;
using System.IO;
using System.Text.Json;
using DynamicIsland.Services;

namespace DynamicIsland.Helpers;

/// <summary>
/// Persists app-usage records to %LOCALAPPDATA%\DynamicIsland\usage.json.
/// Atomic write (tmp + move) mirroring TodoStore — a crash mid-write can
/// never leave a torn store behind. Never throws.
/// </summary>
public static class AppUsageStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DynamicIsland",
        "usage.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    public static bool FileExists() => File.Exists(FilePath);

    public static UsageSnapshot Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new UsageSnapshot();
            var json = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(json)) return new UsageSnapshot();
            var snapshot = JsonSerializer.Deserialize<UsageSnapshot>(json);
            return snapshot ?? new UsageSnapshot();
        }
        catch (Exception ex)
        {
            // A torn/corrupt store must never pass silently.
            Logger.Info($"[USAGE] Load failed: {ex.Message}");
            return new UsageSnapshot();
        }
    }

    public static void Save(UsageSnapshot snapshot)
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
            Logger.Info($"[USAGE] Save failed: {ex.Message}");
            try { File.Delete(tmp); } catch { /* best effort */ }
        }
    }
}
