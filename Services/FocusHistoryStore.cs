using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using DynamicIsland.Helpers;
using DynamicIsland.Models;

namespace DynamicIsland.Services;

/// <summary>
/// STEP 6 (V1.1): persists recorded focus runs to
/// %LOCALAPPDATA%\DynamicIsland\focus_history.json — the single source of truth
/// for the Focus Stats page. Conventions mirror FocusSessionStore: JSON file,
/// never throws, records survive app restart. Append is a read-modify-write of
/// one small file (history is capped) so completed sessions are stored exactly
/// once and no duplicate entries can accumulate.
/// </summary>
public static class FocusHistoryStore
{
    private const int MaxRecords = 1000;

    private static readonly string BaseDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DynamicIsland"
    );

    private static readonly string HistoryFile = Path.Combine(BaseDir, "focus_history.json");

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>Reads all recorded runs; empty list when missing/unreadable. Never throws.</summary>
    public static List<FocusSessionRecord> LoadAll()
    {
        try
        {
            if (!File.Exists(HistoryFile)) return new List<FocusSessionRecord>();
            var json = File.ReadAllText(HistoryFile);
            return JsonSerializer.Deserialize<List<FocusSessionRecord>>(json, SerializerOptions)
                   ?? new List<FocusSessionRecord>();
        }
        catch (Exception ex)
        {
            Logger.Error("FocusHistoryStore: failed to load history", ex);
            return new List<FocusSessionRecord>();
        }
    }

    /// <summary>
    /// Appends one terminal record (completed or interrupted). Called once per
    /// run from ExpandedDashboard at the terminal event — never per tick.
    /// </summary>
    public static void Append(FocusSessionRecord record)
    {
        try
        {
            Directory.CreateDirectory(BaseDir);
            var history = LoadAll();
            history.Add(record);
            if (history.Count > MaxRecords)
                history.RemoveRange(0, history.Count - MaxRecords);
            File.WriteAllText(HistoryFile, JsonSerializer.Serialize(history, SerializerOptions));
        }
        catch (Exception ex)
        {
            Logger.Error("FocusHistoryStore: failed to append record", ex);
        }
    }
}
