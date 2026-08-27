using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using DynamicIsland.Helpers;

namespace DynamicIsland.Services;

/// <summary>
/// Tracks foreground application usage and persists it as session records.
///
/// Architecture: two UI-thread DispatcherQueueTimers, no background thread.
///   • tick (1 s)  — the ONLY per-second work is GetLastInputInfo +
///     GetForegroundWindow + GetWindowThreadProcessId + a PID-cache lookup,
///     then compare/accumulate. No icon work, no serialization, no disk.
///   • flush (60 s) — cheap in-memory snapshot of records + the open session,
///     handed to AppUsageStore for atomic persistence. Skipped entirely when
///     nothing changed and no session is open.
///
/// All timestamps are local wall time (see UsageRecord).
/// </summary>
public sealed class AppUsageService
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(60);
    private const int IdleCutoffMs = 10 * 60 * 1000;  // 10 min AFK pauses usage
    private const int RetentionDays = 35;             // raw records kept 35 days
    private const double MinSessionSeconds = 1.0;     // below this = alt-tab noise, dropped

    private readonly DispatcherQueueTimer _tickTimer;
    private readonly DispatcherQueueTimer _flushTimer;

    private readonly List<UsageRecord> _records = new();
    private UsageRecord? _current;                    // open session (null while idle/ignored)
    private DateTime _lastTick = DateTime.Now;
    private bool _dirty;                              // records changed since last persist

    // PID → app-id cache: process identity is resolved once per PID, never
    // per tick. Cleared above 256 entries so recycled PIDs re-resolve.
    private readonly Dictionary<int, string> _pidCache = new();

    /// <summary>All persisted + in-flight records (Pass 2 aggregation source).</summary>
    public IReadOnlyList<UsageRecord> Records => _records;

    /// <summary>
    /// App id of the current foreground session (null when idle or the
    /// foreground app is ignored/unknown). Read by WebsiteUsageService.
    /// </summary>
    public string? CurrentForegroundAppId => _current?.AppId;

    /// <summary>Native handle of the current foreground window (may be a
    /// stale value between ticks — consumers re-check the app id first).</summary>
    public IntPtr CurrentForegroundHwnd { get; private set; }

    /// <summary>
    /// Snapshot copy of the session that is still open (the app currently in
    /// the foreground), or null when idle/ignored. The engine keeps
    /// accumulating independently — this copy exists so the live UI can
    /// include in-flight time in its aggregation.
    /// </summary>
    public UsageRecord? CurrentSession => CloneCurrent();

    public AppUsageService(DispatcherQueue queue)
    {
        _tickTimer = queue.CreateTimer();
        _tickTimer.Interval = TickInterval;
        _tickTimer.IsRepeating = true;
        _tickTimer.Tick += (_, _) => OnTick();

        _flushTimer = queue.CreateTimer();
        _flushTimer.Interval = FlushInterval;
        _flushTimer.IsRepeating = true;
        _flushTimer.Tick += (_, _) => Flush();
    }

    /// <summary>Loads persisted records and starts tracking.</summary>
    public void Start()
    {
        var snapshot = AppUsageStore.Load();
        _records.AddRange(snapshot.Records);

        // Retention: raw records older than 35 days are dead weight — prune.
        var cutoff = DateTime.Now.AddDays(-RetentionDays);
        _records.RemoveAll(r => r.EndTime < cutoff);

        // A session left open by a previous run is committed AS-IS: its
        // persisted EndTime stands, so time while Halo Bar was closed is
        // never invented.
        if (snapshot.OpenSession != null)
        {
            _records.Add(snapshot.OpenSession);
            Logger.Info($"[USAGE] recovered open session '{snapshot.OpenSession.AppId}' " +
                        $"{FormatDuration(snapshot.OpenSession.DurationSeconds)}");
        }

        _lastTick = DateTime.Now;
        _tickTimer.Start();
        _flushTimer.Start();
        Logger.Info($"[USAGE] tracking started ({TickInterval.TotalSeconds:F0}s tick, " +
                    $"{FlushInterval.TotalSeconds:F0}s flush, idle cutoff " +
                    $"{IdleCutoffMs / 60000} min, retention {RetentionDays} d, records={_records.Count})");
    }

    /// <summary>Stops timers and persists everything (graceful exit).</summary>
    public void Stop()
    {
        _tickTimer.Stop();
        _flushTimer.Stop();
        Flush();
    }

    /// <summary>Immediate snapshot persist — also the application-exit hook.</summary>
    public void Flush()
    {
        try
        {
            // Nothing changed and nothing is open → disk is already current.
            if (!_dirty && _current == null) return;

            var snapshot = new UsageSnapshot
            {
                Records = _records.ToList(),
                OpenSession = CloneCurrent(),
            };
            var cutoff = DateTime.Now.AddDays(-RetentionDays);
            snapshot.Records.RemoveAll(r => r.EndTime < cutoff);
            _records.RemoveAll(r => r.EndTime < cutoff);
            AppUsageStore.Save(snapshot);
            _dirty = false;
        }
        catch (Exception ex)
        {
            Logger.Info($"[USAGE] Flush failed: {ex.Message}");
        }
    }

    // ── Tick (1 s) — keep tiny ────────────────────────────────────────────

    private void OnTick()
    {
        try
        {
            var now = DateTime.Now;
            double delta = (now - _lastTick).TotalSeconds;
            _lastTick = now;
            if (delta < 0 || delta > 10) delta = TickInterval.TotalSeconds; // sleep/resume guard

            // AFK cutoff: when input has been absent past the threshold, the
            // open session is closed at the LAST INPUT moment — the idle tail
            // is never counted as usage.
            if (IsIdlePastCutoff(out var lastInputTime))
            {
                CloseCurrentSession(lastInputTime);
                return;
            }

            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return; // transient — freeze accrual, keep session

            CurrentForegroundHwnd = hwnd;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return;

            var appId = ResolveAppId(pid);
            if (IsIgnored(appId)) return; // Halo Bar itself is never usage

            // Midnight split: an open session crossing 00:00 is closed at the
            // day boundary so "Today" never bleeds across days.
            if (_current != null && _current.StartTime.Date != now.Date)
            {
                _current.EndTime = now.Date;
                PushCurrent();
            }

            if (_current == null)
            {
                _current = OpenSession(appId, now);
                return;
            }

            if (_current.AppId == appId)
            {
                // Same foreground app — accumulate the elapsed tick.
                _current.EndTime = now;
                _current.DurationSeconds += delta;
                return;
            }

            // Foreground switched: close + open.
            CloseCurrentSession(now);
            _current = OpenSession(appId, now);
        }
        catch (Exception ex)
        {
            Logger.Info($"[USAGE] tick failed: {ex.Message}");
        }
    }

    private static bool IsIdlePastCutoff(out DateTime lastInputTime)
    {
        lastInputTime = DateTime.Now;
        var info = default(LASTINPUTINFO);
        info.cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>();
        if (!GetLastInputInfo(ref info)) return false;

        int idleMs = unchecked(Environment.TickCount - unchecked((int)info.dwTime));
        if (idleMs < IdleCutoffMs) return false;

        lastInputTime = DateTime.Now.AddMilliseconds(-Math.Max(0, idleMs));
        return true;
    }

    private static UsageRecord OpenSession(string appId, DateTime now) => new()
    {
        AppId = appId,
        ProcessName = appId,
        DisplayName = appId,
        StartTime = now,
        EndTime = now,
        WebsiteDomain = null,
    };

    private void CloseCurrentSession(DateTime endTime)
    {
        if (_current == null) return;
        _current.EndTime = endTime;
        PushCurrent();
    }

    /// <summary>Commits the open session to the record list (≥ 1 s only).</summary>
    private void PushCurrent()
    {
        if (_current == null) return;
        if (_current.DurationSeconds >= MinSessionSeconds)
        {
            _records.Add(_current);
            _dirty = true;
            Logger.Info($"[USAGE] {_current.AppId} {FormatDuration(_current.DurationSeconds)}");
        }
        _current = null;
    }

    private UsageRecord? CloneCurrent()
    {
        if (_current == null) return null;
        return new UsageRecord
        {
            AppId = _current.AppId,
            ProcessName = _current.ProcessName,
            DisplayName = _current.DisplayName,
            StartTime = _current.StartTime,
            EndTime = _current.EndTime,
            DurationSeconds = _current.DurationSeconds,
            WebsiteDomain = _current.WebsiteDomain,
        };
    }

    // ── Process identity (resolved once per PID, cached) ──────────────────

    private string ResolveAppId(uint pid)
    {
        int key = unchecked((int)pid);
        if (_pidCache.TryGetValue(key, out var cached)) return cached;

        var exePath = ResolveProcessImagePath(pid);
        var appId = string.IsNullOrEmpty(exePath)
            ? "unknown"
            : Path.GetFileNameWithoutExtension(exePath);

        if (_pidCache.Count > 256) _pidCache.Clear(); // PID reuse safety
        _pidCache[key] = appId;

        // Hand the path to the icon cache — extraction is scheduled once per
        // app, off this thread.
        if (appId != "unknown") AppIconCache.Remember(appId, exePath);
        return appId;
    }

    /// <summary>Full executable path, or "" when unavailable.</summary>
    private static string ResolveProcessImagePath(uint pid)
    {
        IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero) return "";
        try
        {
            var buffer = new char[1024];
            int size = buffer.Length;
            if (QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0)
                return new string(buffer, 0, size);
            return "";
        }
        catch
        {
            return "";
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // Halo Bar itself must never appear as usage.
    private static readonly string OwnProcessAppId =
        Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? string.Empty)
        .ToLowerInvariant();

    private static bool IsIgnored(string appId)
        => appId.Length > 0 && appId.Equals(OwnProcessAppId, StringComparison.OrdinalIgnoreCase);

    private static string FormatDuration(double seconds)
    {
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}h {ts.Minutes:D2}m"
            : $"{ts.Minutes}m {ts.Seconds:D2}s";
    }

    // ── Native ────────────────────────────────────────────────────────────

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags,
        char[] lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);
}
