using System;
using System.IO;
using System.Text.Json;
using DynamicIsland.Helpers;
using DynamicIsland.Services;
using Microsoft.Win32;

namespace DynamicIsland.Models;

/// <summary>
/// Central persisted application settings (Halo Bar V1 Settings, PASS 21).
/// Every mutable setting survives a restart through a single JSON document at
/// %LOCALAPPDATA%\DynamicIsland\settings.json. Raises <see cref="Changed"/> so
/// live surfaces (footer metrics, accent brushes, Bluetooth popup) update
/// immediately without a restart.
/// </summary>
public static class AppSettings
{
    private static readonly string SettingsFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DynamicIsland",
        "settings.json"
    );

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        // Compact JSON, mirroring ClipboardHistoryStore's settings encoding.
        WriteIndented = false
    };

    /// <summary>Raised after any setting changes so live UI can react immediately.</summary>
    public static event Action? Changed;

    public static bool StartWithWindows { get; private set; }
    public static string AccentColor { get; private set; } = "#FF5B9CFF";
    public static bool ShowWeather { get; private set; } = true;
    public static bool ShowCpu { get; private set; } = true;
    public static bool ShowDisk { get; private set; } = true;
    public static bool ShowRam { get; private set; } = true;
    public static bool ShowNetworkSpeed { get; private set; } = true;
    public static string SelectedDrive { get; private set; } = "C";
    public static int ClipboardAutoDelete { get; private set; } = 30;
    public static bool ShowBluetoothConnectionPopup { get; private set; } = true;

    // STEP 6 (V1.1): clock format for surfaced times. Default mirrors the OS
    // regional short-time pattern (12 h cultures use AM/PM).
    public static bool Use24HourClock { get; private set; } =
        !System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains("tt");

    // STEP 6 (V1.1 focus improvements):
    public static bool FocusOvertime { get; private set; } = true;          // count up after completion
    public static bool FocusCompletionSound { get; private set; } = false;  // soft cue on completion
    public static bool FocusAutoPauseIdle { get; private set; } = false;    // pause when idle ≥10 min
    public static bool FocusHotkeyEnabled { get; private set; } = true;     // Ctrl+Alt+F start/pause
    public static int FocusDailyGoalMinutes { get; private set; } = 0;      // 0 = off

    // STEP 7 (V1.1 RSS revision): sidebar collapsed state persists across restarts.
    public static bool RssSidebarCollapsed { get; private set; } = false;

    // STEP 7 (user): background auto-refresh of RSS feeds.
    public static bool RssAutoRefreshEnabled { get; private set; } = true;
    public static int RssAutoRefreshMinutes { get; private set; } = 15;

    // Website tracking via browser extension (Native Messaging).
    public static bool WebsiteTrackingEnabled { get; private set; } = false;
    public static string WebsiteTrackingExtensionId { get; private set; } = "";

    // Auto-update: check GitHub releases for new versions on startup.
    public static bool AutoUpdateEnabled { get; private set; } = true;

    private sealed class AppSettingsFile
    {
        public bool StartWithWindows { get; set; }
        public string? AccentColor { get; set; }
        public bool? ShowWeather { get; set; }
        public bool? ShowCpu { get; set; }
        public bool? ShowDisk { get; set; }
        public bool? ShowRam { get; set; }
        public bool? ShowNetworkSpeed { get; set; }
        public string? SelectedDrive { get; set; }
        public int? ClipboardAutoDelete { get; set; }
        public bool? ShowBluetoothConnectionPopup { get; set; }
        public bool? Use24HourClock { get; set; }
        public bool? FocusOvertime { get; set; }
        public bool? FocusCompletionSound { get; set; }
        public bool? FocusAutoPauseIdle { get; set; }
        public bool? FocusHotkeyEnabled { get; set; }
        public int? FocusDailyGoalMinutes { get; set; }
        public bool? RssSidebarCollapsed { get; set; }
        public bool? RssAutoRefreshEnabled { get; set; }
        public int? RssAutoRefreshMinutes { get; set; }
        public bool? WebsiteTrackingEnabled { get; set; }
        public string? WebsiteTrackingExtensionId { get; set; }
        public bool? AutoUpdateEnabled { get; set; }
    }

    /// <summary>
    /// Loads persisted settings and re-asserts startup registration. Never throws.
    /// Called once from OnLaunched before any window is created.
    /// </summary>
    public static void Initialize()
    {
        Load();
        if (StartWithWindows)
            ApplyStartWithWindows(true);
    }

    private static void Load()
    {
        try
        {
            if (!File.Exists(SettingsFile))
            {
                return;
            }

            var json = File.ReadAllText(SettingsFile);
            var data = JsonSerializer.Deserialize<AppSettingsFile>(json, SerializerOptions);
            if (data == null)
            {
                return;
            }

            StartWithWindows = data.StartWithWindows;
            if (!string.IsNullOrWhiteSpace(data.AccentColor))
                AccentColor = data.AccentColor;
            if (data.ShowWeather.HasValue) ShowWeather = data.ShowWeather.Value;
            if (data.ShowCpu.HasValue) ShowCpu = data.ShowCpu.Value;
            if (data.ShowDisk.HasValue) ShowDisk = data.ShowDisk.Value;
            if (data.ShowRam.HasValue) ShowRam = data.ShowRam.Value;
            if (data.ShowNetworkSpeed.HasValue) ShowNetworkSpeed = data.ShowNetworkSpeed.Value;
            if (!string.IsNullOrWhiteSpace(data.SelectedDrive))
                SelectedDrive = data.SelectedDrive.TrimEnd('\\', ':').ToUpperInvariant();
            if (data.ClipboardAutoDelete.HasValue)
                ClipboardAutoDelete = Math.Max(0, data.ClipboardAutoDelete.Value);
            if (data.ShowBluetoothConnectionPopup.HasValue)
                ShowBluetoothConnectionPopup = data.ShowBluetoothConnectionPopup.Value;
            if (data.Use24HourClock.HasValue)
                Use24HourClock = data.Use24HourClock.Value;
            if (data.FocusOvertime.HasValue) FocusOvertime = data.FocusOvertime.Value;
            if (data.FocusCompletionSound.HasValue) FocusCompletionSound = data.FocusCompletionSound.Value;
            if (data.FocusAutoPauseIdle.HasValue) FocusAutoPauseIdle = data.FocusAutoPauseIdle.Value;
            if (data.FocusHotkeyEnabled.HasValue) FocusHotkeyEnabled = data.FocusHotkeyEnabled.Value;
            if (data.FocusDailyGoalMinutes.HasValue)
                FocusDailyGoalMinutes = Math.Max(0, data.FocusDailyGoalMinutes.Value);
            if (data.RssSidebarCollapsed.HasValue) RssSidebarCollapsed = data.RssSidebarCollapsed.Value;
            if (data.RssAutoRefreshEnabled.HasValue) RssAutoRefreshEnabled = data.RssAutoRefreshEnabled.Value;
            if (data.RssAutoRefreshMinutes.HasValue)
                RssAutoRefreshMinutes = Math.Clamp(data.RssAutoRefreshMinutes.Value, 1, 1440);
            if (data.WebsiteTrackingEnabled.HasValue) WebsiteTrackingEnabled = data.WebsiteTrackingEnabled.Value;
            if (!string.IsNullOrWhiteSpace(data.WebsiteTrackingExtensionId)) WebsiteTrackingExtensionId = data.WebsiteTrackingExtensionId;
            if (data.AutoUpdateEnabled.HasValue) AutoUpdateEnabled = data.AutoUpdateEnabled.Value;
        }
        catch (Exception ex)
        {
            Logger.Error("AppSettings: failed to load settings", ex);
        }
    }

    private static void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(SettingsFile);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var data = new AppSettingsFile
            {
                StartWithWindows = StartWithWindows,
                AccentColor = AccentColor,
                ShowWeather = ShowWeather,
                ShowCpu = ShowCpu,
                ShowDisk = ShowDisk,
                ShowRam = ShowRam,
                ShowNetworkSpeed = ShowNetworkSpeed,
                SelectedDrive = SelectedDrive,
                ClipboardAutoDelete = ClipboardAutoDelete,
                ShowBluetoothConnectionPopup = ShowBluetoothConnectionPopup,
                Use24HourClock = Use24HourClock,
                FocusOvertime = FocusOvertime,
                FocusCompletionSound = FocusCompletionSound,
                FocusAutoPauseIdle = FocusAutoPauseIdle,
                FocusHotkeyEnabled = FocusHotkeyEnabled,
                FocusDailyGoalMinutes = FocusDailyGoalMinutes,
                RssSidebarCollapsed = RssSidebarCollapsed,
                RssAutoRefreshEnabled = RssAutoRefreshEnabled,
                RssAutoRefreshMinutes = RssAutoRefreshMinutes,
                WebsiteTrackingEnabled = WebsiteTrackingEnabled,
                WebsiteTrackingExtensionId = WebsiteTrackingExtensionId,
                AutoUpdateEnabled = AutoUpdateEnabled,
            };
            File.WriteAllText(SettingsFile, JsonSerializer.Serialize(data, SerializerOptions));
        }
        catch (Exception ex)
        {
            Logger.Error("AppSettings: failed to persist settings", ex);
        }
    }

    // ── Getters with live persistence ────────────────────────────────────────

    public static void SetStartWithWindows(bool value)
    {
        if (StartWithWindows == value) return;
        StartWithWindows = value;
        ApplyStartWithWindows(value);
        Save();
        Changed?.Invoke();
    }

    public static void SetAccentColor(string hex)
    {
        if (string.Equals(AccentColor, hex, StringComparison.OrdinalIgnoreCase)) return;
        AccentColor = hex;
        Save();
        AccentManager.Apply(hex);
        Changed?.Invoke();
    }

    public static void SetShowWeather(bool value)
    {
        if (ShowWeather == value) return;
        ShowWeather = value;
        Save();
        Changed?.Invoke();
    }

    public static void SetShowCpu(bool value)
    {
        if (ShowCpu == value) return;
        ShowCpu = value;
        Save();
        Changed?.Invoke();
    }

    public static void SetShowDisk(bool value)
    {
        if (ShowDisk == value) return;
        ShowDisk = value;
        Save();
        Changed?.Invoke();
    }

    public static void SetShowRam(bool value)
    {
        if (ShowRam == value) return;
        ShowRam = value;
        Save();
        Changed?.Invoke();
    }

    public static void SetShowNetworkSpeed(bool value)
    {
        if (ShowNetworkSpeed == value) return;
        ShowNetworkSpeed = value;
        Save();
        Changed?.Invoke();
    }

    public static void SetSelectedDrive(string driveLetter)
    {
        var normalized = string.IsNullOrWhiteSpace(driveLetter)
            ? "C"
            : driveLetter.TrimEnd('\\', ':').ToUpperInvariant();
        if (string.Equals(SelectedDrive, normalized, StringComparison.Ordinal)) return;
        SelectedDrive = normalized;
        Save();
        Changed?.Invoke();
    }

    public static void SetClipboardAutoDelete(int days)
    {
        int clamped = Math.Max(0, days);
        if (ClipboardAutoDelete == clamped) return;
        ClipboardAutoDelete = clamped;
        App.ClipboardService.SetRetentionDays(clamped);
        Save();
        Changed?.Invoke();
    }

    public static void SetShowBluetoothConnectionPopup(bool value)
    {
        if (ShowBluetoothConnectionPopup == value) return;
        ShowBluetoothConnectionPopup = value;
        Save();
        Changed?.Invoke();
    }

    /// <summary>STEP 6 (V1.1): 12 h / 24 h clock switch for surfaced times.</summary>
    public static void SetUse24HourClock(bool value)
    {
        if (Use24HourClock == value) return;
        Use24HourClock = value;
        Save();
        Changed?.Invoke();
    }

    // ── STEP 6 (V1.1 focus improvements) ─────────────────────────────────────

    public static void SetFocusOvertime(bool value)
    {
        if (FocusOvertime == value) return;
        FocusOvertime = value;
        Save();
        Changed?.Invoke();
    }

    public static void SetFocusCompletionSound(bool value)
    {
        if (FocusCompletionSound == value) return;
        FocusCompletionSound = value;
        Save();
        Changed?.Invoke();
    }

    public static void SetFocusAutoPauseIdle(bool value)
    {
        if (FocusAutoPauseIdle == value) return;
        FocusAutoPauseIdle = value;
        Save();
        Changed?.Invoke();
    }

    public static void SetFocusHotkeyEnabled(bool value)
    {
        if (FocusHotkeyEnabled == value) return;
        FocusHotkeyEnabled = value;
        Save();
        Changed?.Invoke();
    }

    public static void SetFocusDailyGoalMinutes(int minutes)
    {
        int clamped = Math.Max(0, minutes);
        if (FocusDailyGoalMinutes == clamped) return;
        FocusDailyGoalMinutes = clamped;
        Save();
        Changed?.Invoke();
    }

    /// <summary>STEP 7 revision: RSS sidebar collapsed rail state.</summary>
    public static void SetRssSidebarCollapsed(bool value)
    {
        if (RssSidebarCollapsed == value) return;
        RssSidebarCollapsed = value;
        Save();
        Changed?.Invoke();
    }

    public static void SetRssAutoRefreshEnabled(bool value)
    {
        if (RssAutoRefreshEnabled == value) return;
        RssAutoRefreshEnabled = value;
        Save();
        Changed?.Invoke();
    }

    public static void SetRssAutoRefreshMinutes(int minutes)
    {
        int clamped = Math.Clamp(minutes, 1, 1440);
        if (RssAutoRefreshMinutes == clamped) return;
        RssAutoRefreshMinutes = clamped;
        Save();
        Changed?.Invoke();
    }

    public static void SetWebsiteTrackingEnabled(bool value)
    {
        if (WebsiteTrackingEnabled == value) return;
        WebsiteTrackingEnabled = value;
        Save();
        Changed?.Invoke();
    }

    public static void SetWebsiteTrackingExtensionId(string id)
    {
        var trimmed = (id ?? "").Trim();
        if (string.Equals(WebsiteTrackingExtensionId, trimmed, StringComparison.Ordinal)) return;
        WebsiteTrackingExtensionId = trimmed;
        Save();
        Changed?.Invoke();
    }

    public static void SetAutoUpdateEnabled(bool value)
    {
        if (AutoUpdateEnabled == value) return;
        AutoUpdateEnabled = value;
        Save();
        Changed?.Invoke();
    }

    /// <summary>
    /// Registers/unregisters "HaloBar" in HKCU\...\Run so the app launches with
    /// Windows. Unpackaged app — the Run key is the natural startup mechanism.
    /// Never throws.
    /// </summary>
    public static void ApplyStartWithWindows(bool enabled)
    {
        try
        {
            const string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
            using var key = Registry.CurrentUser.OpenSubKey(runKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(runKeyPath);
            if (key == null) return;

            if (enabled)
            {
                key.SetValue("HaloBar", Environment.ProcessPath ?? "DynamicIsland.exe");
            }
            else
            {
                key.DeleteValue("HaloBar", throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("AppSettings: failed to update startup registry entry", ex);
        }
    }
}
