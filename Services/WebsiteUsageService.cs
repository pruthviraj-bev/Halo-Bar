using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using DynamicIsland.Helpers;

namespace DynamicIsland.Services;

/// <summary>
/// Tracks website usage via the Halo Bar browser extension. The extension
/// sends active-tab data through Native Messaging to a host process, which
/// writes a JSON-lines file to <c>%LOCALAPPDATA%\DynamicIsland\website-stream.json</c>.
/// This service polls that file every 2 seconds, resolves the active domain,
/// and accumulates wall-time into per-day aggregates.
///
/// Persistence: aggregated per (date, domain, browser) — no URLs, no
/// history. Atomic writes on a 60 s cadence + exit flush; records older
/// than 35 days are pruned.
/// </summary>
public sealed class WebsiteUsageService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(60);
    private const int RetentionDays = 35;

    private static readonly string StreamFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DynamicIsland", "website-stream.json");

    private readonly List<WebsiteRecord> _records = new();
    private readonly object _gate = new();

    private Thread? _thread;
    private volatile bool _running;
    public bool IsRunning => _running;

    // In-flight session (extension reporting a domain).
    private string _openDomain = "";
    private string _openBrowser = "";
    private double _openSeconds;
    private DateTime _openDate;
    private DateTime _lastStreamRead = DateTime.MinValue;

    // In-memory staleness: tracks when we last received DIFFERENT content
    // from the stream file. If the content is identical for > 30 s, the
    // extension is idle and we close the session. More reliable than
    // File.GetLastWriteTime which can be stale on NTFS.
    private string _lastStreamContent = "";
    private DateTime _lastContentChange = DateTime.Now;

    /// <summary>Aggregated records (Pass 2 ViewModel aggregation source).</summary>
    public IReadOnlyList<WebsiteRecord> Records { get { lock (_gate) return _records.ToList(); } }

    /// <summary>Snapshot of the in-flight website session (null when none).</summary>
    public (string Domain, string Browser, double Seconds)? CurrentSession
    {
        get
        {
            lock (_gate)
            {
                return _openDomain.Length == 0 ? null : (_openDomain, _openBrowser, _openSeconds);
            }
        }
    }

    public void Start()
    {
        var snapshot = WebsiteUsageStore.Load();
        lock (_gate)
        {
            _records.AddRange(snapshot.Records);
            var cutoff = DateTime.Now.AddDays(-RetentionDays);
            _records.RemoveAll(r => r.LastActive < cutoff);

            if (snapshot.OpenSession != null)
            {
                _records.Add(snapshot.OpenSession);
                Logger.Info($"[WEBSITE] recovered open session '{snapshot.OpenSession.Domain}' " +
                            $"{FormatDuration(snapshot.OpenSession.DurationSeconds)}");
            }
        }

        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "WebsiteUsageTracker", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
        Logger.Info($"[WEBSITE] tracking started via browser extension (2s poll, records={_records.Count})");
    }

    public void Stop()
    {
        _running = false;
        Flush();
        Logger.Info("[WEBSITE] tracking stopped");
    }

    /// <summary>Immediate persist (exit hook).</summary>
    public void Flush()
    {
        try
        {
            WebsiteUsageSnapshot snapshot;
            lock (_gate)
            {
                var cutoff = DateTime.Now.AddDays(-RetentionDays);
                _records.RemoveAll(r => r.LastActive < cutoff);
                snapshot = new WebsiteUsageSnapshot
                {
                    Records = _records.ToList(),
                    OpenSession = _openDomain.Length == 0 ? null : new WebsiteRecord
                    {
                        Domain = _openDomain,
                        Browser = _openBrowser,
                        Date = _openDate,
                        DurationSeconds = _openSeconds,
                        LastActive = DateTime.Now,
                    },
                };
            }
            // Disk I/O outside the lock — poll thread not blocked.
            WebsiteUsageStore.Save(snapshot);
        }
        catch (Exception ex)
        {
            Logger.Info($"[WEBSITE] Flush failed: {ex.Message}");
        }
    }

    // ── Poll thread ───────────────────────────────────────────────────────

    private DateTime _lastPoll = DateTime.Now;

    private void Loop()
    {
        Logger.Info("[WEBSITE] poll thread alive");
        while (_running)
        {
            try { Poll(); MaybeFlush(); }
            catch (Exception ex) { Logger.Info($"[WEBSITE] poll failed: {ex.Message}"); }

            var remaining = PollInterval;
            while (_running && remaining > TimeSpan.Zero)
            {
                Thread.Sleep(200);
                remaining -= TimeSpan.FromMilliseconds(200);
            }
        }
    }

    private void Poll()
    {
        var now = DateTime.Now;
        double delta = (now - _lastPoll).TotalSeconds;
        _lastPoll = now;
        if (delta < 0 || delta > 10) delta = PollInterval.TotalSeconds;

        // Read the stream file written by the native messaging host.
        var update = ReadStreamFile();
        if (update == null)
        {
            CloseOpenSession();
            return;
        }

        // In-memory staleness: if the stream content hasn't changed for
        // > 30 s, the extension is idle (no OS input for 5 min) and stopped
        // sending updates. Close the session so time stops accumulating.
        // More reliable than File.GetLastWriteTime on NTFS.
        var rawContent = update.Value.RawContent;
        if (rawContent != _lastStreamContent)
        {
            _lastStreamContent = rawContent;
            _lastContentChange = now;
        }
        else if ((now - _lastContentChange).TotalSeconds > 30)
        {
            CloseOpenSession();
            return;
        }

        var domain = update.Value.Domain;
        var browser = NormalizeBrowserName(update.Value.Browser);

        // Midnight split.
        if (_openDomain.Length > 0 && _openDate != now.Date)
            CloseOpenSession();

        lock (_gate)
        {
            if (_openDomain == domain && _openBrowser == browser && _openDate == now.Date)
            {
                _openSeconds += delta;
                _dirtyFlag = true;
                return;
            }

            // Domain/tab/browser changed → close + open.
            CommitOpenLocked();
            _openDomain = domain;
            _openBrowser = browser;
            _openDate = now.Date;
            _openSeconds = delta;
            _dirtyFlag = true;
            Logger.Info($"[WEBSITE] active: {domain} ({browser})");
        }
    }

    /// <summary>
    /// Reads the latest entry from the stream file. The native host writes
    /// JSON lines; we read the LAST line as the most recent active tab.
    /// Returns null if the file is missing, empty, or unreadable.
    /// The raw content string is returned for staleness comparison.
    /// </summary>
    private (string Domain, string Browser, string RawContent)? ReadStreamFile()
    {
        try
        {
            if (!File.Exists(StreamFile)) return null;

            // Read last line (most recent entry). The file may be mid-write
            // by the host, so tolerate partial reads.
            string? lastLine = null;
            using (var stream = new FileStream(StreamFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
            {
                while (!reader.EndOfStream)
                {
                    var line = reader.ReadLine();
                    if (!string.IsNullOrWhiteSpace(line))
                        lastLine = line;
                }
            }

            if (lastLine == null) return null;

            using var doc = JsonDocument.Parse(lastLine);
            var root = doc.RootElement;
            var domain = root.GetProperty("domain").GetString() ?? "";
            var browser = root.GetProperty("browser").GetString() ?? "unknown";

            if (string.IsNullOrWhiteSpace(domain) || domain.Length < 2) return null;
            return (domain.ToLowerInvariant(), browser.ToLowerInvariant(), lastLine);
        }
        catch
        {
            return null;
        }
    }

    private void CloseOpenSession()
    {
        lock (_gate)
        {
            if (_openDomain.Length == 0) return;
            CommitOpenLocked();
        }
    }

    private void CommitOpenLocked()
    {
        if (_openDomain.Length == 0) return;
        if (_openSeconds >= 1.0)
        {
            var record = _records.FirstOrDefault(r =>
                r.Domain == _openDomain && r.Browser == _openBrowser && r.Date == _openDate);
            if (record == null)
            {
                record = new WebsiteRecord
                {
                    Domain = _openDomain,
                    Browser = _openBrowser,
                    Date = _openDate,
                };
                _records.Add(record);
            }
            record.DurationSeconds += _openSeconds;
            record.LastActive = DateTime.Now;
            _dirtyFlag = true;
        }
        _openDomain = "";
        _openBrowser = "";
        _openSeconds = 0;
    }

    // 60 s cadence, implemented on the poll thread (no extra timer).
    private bool _dirtyFlag;
    private DateTime _lastFlush = DateTime.Now;

    private void MaybeFlush()
    {
        if ((DateTime.Now - _lastFlush).TotalSeconds < FlushInterval.TotalSeconds) return;
        _lastFlush = DateTime.Now;
        if (_dirtyFlag || _openDomain.Length > 0) Flush();
    }

    private static string FormatDuration(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}h {ts.Minutes:D2}m" : $"{ts.Minutes}m {ts.Seconds:D2}s";
    }

    /// <summary>
    /// Maps browser names from the extension ("edge", "chrome") to the
    /// process names used by AppUsageService ("msedge", "chrome") so the
    /// website drill-down can match website records to browser rows.
    /// </summary>
    private static string NormalizeBrowserName(string browser) => browser.ToLowerInvariant() switch
    {
        "edge" => "msedge",
        _ => browser
    };
}
