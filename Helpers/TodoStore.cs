using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using DynamicIsland.Widgets;

namespace DynamicIsland.Helpers;

/// <summary>
/// Persists the dashboard To-Do list to disk under
/// %LOCALAPPDATA%\DynamicIsland\todos.json (compact JSON, never throws).
/// </summary>
public static class TodoStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DynamicIsland",
        "todos.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    public static bool FileExists() => File.Exists(FilePath);

    public static List<TaskItem> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new List<TaskItem>();
            var json = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(json)) return new List<TaskItem>();
            var items = JsonSerializer.Deserialize<List<TaskItem>>(json);
            return items ?? new List<TaskItem>();
        }
        catch (Exception ex)
        {
            // A torn/corrupt store must never pass silently — log so data loss
            // is diagnosable instead of looking like tasks "auto-deleted".
            Helpers.Logger.Info($"[TODO] Load failed: {ex.Message}");
            return new List<TaskItem>();
        }
    }

    public static void Save(List<TaskItem> items)
    {
        var tmp = FilePath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var json = JsonSerializer.Serialize(items, Options);
            // Atomic swap: a crash mid-write can never leave a torn store behind.
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, true);
        }
        catch (Exception ex)
        {
            // Never crash the UI thread on persistence failure, but leave a
            // trace — silent failures here once masked tasks never saving.
            Helpers.Logger.Info($"[TODO] Save failed: {ex.Message}");
            try { File.Delete(tmp); } catch { /* best effort */ }
        }
    }
}
