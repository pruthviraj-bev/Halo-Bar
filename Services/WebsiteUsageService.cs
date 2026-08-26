using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using DynamicIsland.Helpers;

namespace DynamicIsland.Services;

/// <summary>
/// Tracks ACTIVE website usage: time is counted only while a supported
/// browser owns the foreground AND its active tab's domain is resolved.
/// Tab switches switch the tracked domain; losing foreground stops
/// accumulation entirely. Application usage in AppUsageService is
/// completely independent — website tracking is an additive enhancement
/// and every failure path simply skips an interval.
///
/// Mechanism: a dedicated low-priority poll thread (UI Automation queries
/// are blocking COM calls — they must never run on Halo's UI thread).
/// While the foreground app is a known browser, the thread reads the
/// address bar through the accessibility tree (ValuePattern — exposed by
/// Chromium browsers and Firefox) every 2 s, normalizes it to a bare
/// domain, and accumulates wall-time into per-day aggregates.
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

    /// <summary>Browsers whose active tab can be resolved through UIA.</summary>
    private static readonly HashSet<string> SupportedBrowsers = new(StringComparer.OrdinalIgnoreCase)
    { "chrome", "msedge", "brave", "firefox", "opera", "vivaldi", "chromium", "arc" };

    private readonly AppUsageService _appUsage;
    private readonly List<WebsiteRecord> _records = new();
    private readonly object _gate = new();

    private Thread? _thread;
    private volatile bool _running;

    // In-flight session (browser foreground + domain resolved).
    private string _openDomain = "";
    private string _openBrowser = "";
    private double _openSeconds;
    private DateTime _openDate;
    
    public WebsiteUsageService(AppUsageService appUsage)
    {
        _appUsage = appUsage ?? throw new ArgumentNullException(nameof(appUsage));
    }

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
                // Committed AS-IS with its persisted EndTime — time while
                // Halo Bar was closed is never invented.
                _records.Add(snapshot.OpenSession);
                Logger.Info($"[WEBSITE] recovered open session '{snapshot.OpenSession.Domain}' " +
                            $"{FormatDuration(snapshot.OpenSession.DurationSeconds)}");
            }
        }

        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "WebsiteUsageTracker", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
        Logger.Info($"[WEBSITE] tracking started (2s poll, browsers: {string.Join(", ", SupportedBrowsers)}, records={_records.Count})");
    }

    public void Stop()
    {
        _running = false;
        Flush();
    }

    /// <summary>Immediate persist (exit hook).</summary>
    public void Flush()
    {
        try
        {
            List<WebsiteRecord> records;
            WebsiteRecord? open;
            lock (_gate)
            {
                var cutoff = DateTime.Now.AddDays(-RetentionDays);
                _records.RemoveAll(r => r.LastActive < cutoff);
                records = _records.ToList();
                open = _openDomain.Length == 0 ? null : new WebsiteRecord
                {
                    Domain = _openDomain,
                    Browser = _openBrowser,
                    Date = _openDate,
                    DurationSeconds = _openSeconds,
                    LastActive = DateTime.Now,
                };
            }
            WebsiteUsageStore.Save(new WebsiteUsageSnapshot { Records = records, OpenSession = open });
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
        // COM is auto-initialized by the runtime on interop; sleep in short
        // slices so Stop() is honored quickly.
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

        var appId = _appUsage.CurrentForegroundAppId;
        if (appId == null || !SupportedBrowsers.Contains(appId))
        {
            CloseOpenSession();
            return;
        }

        var hwnd = _appUsage.CurrentForegroundHwnd;
        if (hwnd == IntPtr.Zero) { CloseOpenSession(); return; }

        // Midnight split (same semantics as the app-usage engine).
        if (_openDomain.Length > 0 && _openDate != now.Date)
            CloseOpenSession();

        var domain = QueryActiveDomain(hwnd);
        Helpers.Logger.Info($"[WEBSITE-DIAG] app={appId} hwnd={hwnd} domain='{domain ?? "null"}'");
        if (domain == null)
        {
            // Detection failed this interval — skip accumulation, keep the
            // session open in case the next poll succeeds.
            return;
        }

        lock (_gate)
        {
            if (_openDomain == domain && _openBrowser == appId && _openDate == now.Date)
            {
                _openSeconds += delta;
                _dirtyFlag = true;
                return;
            }

            // Domain/tab/browser changed → close + open.
            CommitOpenLocked();
            _openDomain = domain;
            _openBrowser = appId;
            _openDate = now.Date;
            _openSeconds = delta;
            _dirtyFlag = true;
            Logger.Info($"[WEBSITE] active: {domain} ({appId})");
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

    // ── Active-tab domain via UI Automation ───────────────────────────────

    // UIA property/pattern/scope ids (UIAutomationClient.h).
    private const int UIA_ControlTypePropertyId = 30003;
    private const int UIA_EditControlTypeId = 50004;
    private const int UIA_ValuePatternId = 10022;
    private const int TreeScope_Descendants = 4;

    /// <summary>
    /// Resolves the active website from the browser's window title.
    /// Chromium/Firefox titles follow "Page Title - Browser Name" — the page
    /// title is extracted by stripping the browser suffix. This is the
    /// pragmatic V1 approach: approximate but zero-overhead and works for
    /// all browsers. UIA omnibox reading is a future upgrade (Chromium
    /// exposes placeholder text, not the URL, via UIA Value).
    /// </summary>
    private static string? QueryActiveDomain(IntPtr browserHwnd)
    {
        try
        {
            var buffer = new char[512];
            int len = GetWindowText(browserHwnd, buffer, buffer.Length);
            if (len == 0) return null;
            var title = new string(buffer, 0, len);

            // Strip the browser suffix: the last " - " or " — " segment is
            // always the browser name (" - Brave", " - Google Chrome", …).
            // Find whichever separator comes LAST and strip from there —
            // sequential stripping can eat the site name (e.g. " - YouTube")
            // if it appears before the browser suffix.
            int lastHyphen = title.LastIndexOf(" - ", StringComparison.Ordinal);
            int lastEmDash = title.LastIndexOf(" — ", StringComparison.Ordinal);
            int lastSep = Math.Max(lastHyphen, lastEmDash);
            if (lastSep > 0) title = title.Substring(0, lastSep);

            title = title.Trim();
            if (title.Length < 2) return null;

            // Try direct domain extraction (some titles ARE the domain).
            if (TryExtractDomain(title, out var domain)) return domain;

            // Map known title suffixes to their domain — YouTube videos show
            // "Video Title - YouTube", X posts show "User on X", etc. Without
            // this each unique title would be a separate "domain", fragmenting
            // the time across dozens of entries.
            if (TryMapTitleToDomain(title, out var mapped)) return mapped;

            // Otherwise use a sanitized title as the site identifier.
            var clean = title.ToLowerInvariant().TrimStart('-', ' ', '|');
            if (clean.Length < 2) return null;
            return clean.Length > 40 ? clean[..37] + "..." : clean;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, char[] lpString, int nMaxCount);

    /// <summary>
    /// Normalizes an address-bar value to a bare host: strips scheme,
    /// "www.", path/query and port. Values that don't look like a host
    /// (plain search terms) are rejected.
    /// </summary>
    public static bool TryExtractDomain(string raw, out string domain)
    {
        domain = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var s = raw.Trim();
        int scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) s = s.Substring(scheme + 3);
        s = s.TrimStart();

        int slash = s.IndexOf('/');
        if (slash >= 0) s = s.Substring(0, slash);
        int port = s.IndexOf(':');
        if (port >= 0) s = s.Substring(0, port);

        if (s.Length < 3 || s.Contains(' ') || !s.Contains('.')) return false;
        if (s.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            s = s.Substring(4);

        s = s.ToLowerInvariant();
        if (s.Length < 3 || s.Contains(' ')) return false;

        domain = s;
        return true;
    }

    /// <summary>
    /// Maps well-known page-title suffixes to their domain. Without this,
    /// every YouTube video title, X post, etc. becomes a separate "domain"
    /// fragmenting browser time across dozens of invisible entries.
    /// </summary>
    private static readonly (string Suffix, string Domain)[] TitleSuffixMap =
    {
        (" - YouTube Music", "music.youtube.com"),
        (" - YouTube", "youtube.com"),
        (" | YouTube", "youtube.com"),
        (" - YouTube TV", "tv.youtube.com"),
        (" on X", "x.com"),
        (" / X", "x.com"),
        (" - X", "x.com"),
        (" - Twitter", "x.com"),
        (" - Reddit", "reddit.com"),
        (" - GitHub", "github.com"),
        (" - Stack Overflow", "stackoverflow.com"),
        (" - Wikipedia", "wikipedia.org"),
        (" - Amazon.com", "amazon.com"),
        (" - Netflix", "netflix.com"),
        (" - Spotify", "spotify.com"),
        (" - Google", "google.com"),
        (" - Google Maps", "maps.google.com"),
        (" - Google Drive", "drive.google.com"),
        (" - Gmail", "mail.google.com"),
        (" - Discord", "discord.com"),
        (" - Twitch", "twitch.tv"),
        (" - LinkedIn", "linkedin.com"),
        (" - Medium", "medium.com"),
        (" - Notion", "notion.so"),
        (" - Figma", "figma.com"),
        (" - ChatGPT", "chatgpt.com"),
        (" - Perplexity", "perplexity.ai"),
        (" - Instagram", "instagram.com"),
        (" - Facebook", "facebook.com"),
        (" - Pinterest", "pinterest.com"),
        (" - IMDb", "imdb.com"),
        (" - Steam", "store.steampowered.com"),
        (" - Hacker News", "news.ycombinator.com"),
        (" - DigitalOcean", "digitalocean.com"),
        (" - MDN Web Docs", "developer.mozilla.org"),
        (" - GeeksforGeeks", "geeksforgeeks.org"),
        (" - LeetCode", "leetcode.com"),
        (" - HackerRank", "hackerrank.com"),
    };

    private static bool TryMapTitleToDomain(string title, out string domain)
    {
        domain = "";
        // Check longest suffixes first (e.g. "YouTube Music" before "YouTube").
        foreach (var (suffix, dom) in TitleSuffixMap)
        {
            if (title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                domain = dom;
                return true;
            }
        }
        return false;
    }

    private static string TruncateForLog(string s)
        => s.Length <= 80 ? s : s[..77] + "...";
}
