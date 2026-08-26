using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using DynamicIsland.Services;
using DynamicIsland.Helpers;

namespace DynamicIsland.ViewModels;

/// <summary>One UI-ready website row for the "Most used websites" drill-down.</summary>
public sealed class WebsiteUsageRow
{
    public string Domain { get; }
    public string DurationText { get; }

    /// <summary>Colored circle tile with first letter (consistent per site).</summary>
    public SolidColorBrush TileBrush { get; }
    public string Initial { get; }

    /// <summary>Smart-truncated, capitalized label (word-boundary safe).</summary>
    public string ShortLabel { get; }

    // Palette that reads well on the dark glass background.
    private static readonly Windows.UI.Color[] Palette =
    {
        Windows.UI.Color.FromArgb(255, 242, 101, 34),   // Halo orange
        Windows.UI.Color.FromArgb(255, 45, 212, 191),   // teal
        Windows.UI.Color.FromArgb(255, 167, 139, 250),  // purple
        Windows.UI.Color.FromArgb(255, 96, 165, 250),   // blue
        Windows.UI.Color.FromArgb(255, 74, 222, 128),   // green
        Windows.UI.Color.FromArgb(255, 244, 114, 182),  // pink
        Windows.UI.Color.FromArgb(255, 250, 204, 21),   // yellow
        Windows.UI.Color.FromArgb(255, 251, 146, 60),   // coral
    };

    internal WebsiteUsageRow(string domain, double durationSeconds)
    {
        Domain = domain;
        DurationText = AppUsageRow.FormatDuration(durationSeconds);

        // Deterministic color from the domain hash — same site = same color.
        var hash = Math.Abs(domain.GetHashCode());
        TileBrush = new SolidColorBrush(Palette[hash % Palette.Length]);

        Initial = domain.Length > 0 ? domain.Substring(0, 1).ToUpperInvariant() : "?";
        ShortLabel = SmartTruncate(domain, 28);
    }

    /// <summary>Capitalizes the first letter and truncates at a word boundary.</summary>
    private static string SmartTruncate(string text, int max)
    {
        if (text.Length <= max) return char.ToUpper(text[0]) + text[1..];
        var cut = text[..max];
        var lastSpace = cut.LastIndexOf(' ');
        if (lastSpace > 4) cut = cut[..lastSpace];
        return char.ToUpper(cut[0]) + cut[1..] + "…";
    }
}

/// <summary>
/// Presentation layer for the App Usage page: turns raw session records from
/// <see cref="AppUsageService"/> into clean, bindable data. Knows nothing
/// about the dashboard's layout — the Page 3 UI only needs to bind these
/// properties and call <see cref="SetVisible(bool)"/>.
///
/// Refresh cadence: 1 s while Page 3 is visible (stopwatch-style live
/// numbers), stopped otherwise. Rows update IN PLACE — matched by AppId and
/// mutated, so the list never flickers; only genuinely new/removed apps
/// change the collection.
///
/// The service's still-open session is folded into the aggregation, so the
/// app you are currently using grows in real time too.
/// </summary>
public sealed class AppUsageViewModel : INotifyPropertyChanged
{
    private const int DefaultTopCount = 8;
    private static readonly TimeSpan VisibleRefreshInterval = TimeSpan.FromSeconds(1);

    private readonly AppUsageService _service;
    private readonly WebsiteUsageService _websiteService;
    private readonly DispatcherQueue _queue;
    private DispatcherQueueTimer? _visibleRefreshTimer;

    public event PropertyChangedEventHandler? PropertyChanged;

    public AppUsageViewModel(AppUsageService service, WebsiteUsageService websiteService, DispatcherQueue queue)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _websiteService = websiteService ?? throw new ArgumentNullException(nameof(websiteService));
        _queue = queue;
        // Icons land asynchronously (background extraction) — re-run the
        // aggregation so rows pick theirs up as soon as they're ready.
        AppIconCache.Changed += (_, _) => _queue.TryEnqueue(Refresh);
    }

    // ── Bindable state ────────────────────────────────────────────────────

    /// <summary>Top applications for the current period/search/sort.</summary>
    public ObservableCollection<AppUsageRow> Rows { get; } = new();

    /// <summary>"7h 42m" — summed counted time of the filtered result set
    /// (including the in-flight session).</summary>
    public string TotalText
    {
        get => _totalText;
        private set { if (_totalText == value) return; _totalText = value; OnPropertyChanged(); }
    }
    private string _totalText = "0s";

    /// <summary>Display name of the highest-usage app in the filtered set.</summary>
    public string MostUsedText
    {
        get => _mostUsedText;
        private set { if (_mostUsedText == value) return; _mostUsedText = value; OnPropertyChanged(); }
    }
    private string _mostUsedText = "—";

    /// <summary>"Your activity today" / "…last 7 days" / "…last 30 days".</summary>
    public string PeriodSubtitle
    {
        get => _periodSubtitle;
        private set { if (_periodSubtitle == value) return; _periodSubtitle = value; OnPropertyChanged(); }
    }
    private string _periodSubtitle = "Your activity today";

    /// <summary>True when the filtered result set is empty (empty-state hook).</summary>
    public bool IsEmpty
    {
        get => _isEmpty;
        private set { if (_isEmpty == value) return; _isEmpty = value; OnPropertyChanged(); }
    }
    private bool _isEmpty = true;

    // ── Selection state ───────────────────────────────────────────────────

    /// <summary>How many rows to expose (page fits ~8 comfortably).</summary>
    public int TopCount { get; set; } = DefaultTopCount;

    public AppUsagePeriod Period
    {
        get => _period;
        set { _period = value; OnPropertyChanged(); Refresh(); }
    }
    private AppUsagePeriod _period = AppUsagePeriod.Today;
    private DateTime _windowStart;

    /// <summary>Case-insensitive substring filter on display name / app id.</summary>
    public string SearchText
    {
        get => _searchText;
        set { _searchText = value ?? ""; OnPropertyChanged(); Refresh(); }
    }
    private string _searchText = "";

    /// <summary>false = sort by usage (descending, default); true = by name (A→Z).</summary>
    public bool SortByName
    {
        get => _sortByName;
        set { _sortByName = value; OnPropertyChanged(); Refresh(); }
    }
    private bool _sortByName;

    // ── Refresh / visibility ──────────────────────────────────────────────

    /// <summary>
    /// Page-visibility hook: shows → immediate refresh + 1 s live refresh;
    /// hides → stops the timer. Tracking in the service is unaffected.
    /// </summary>
    public void SetVisible(bool visible)
    {
        if (visible)
        {
            Refresh();
            if (_visibleRefreshTimer != null) return;
            _visibleRefreshTimer = _queue.CreateTimer();
            _visibleRefreshTimer.Interval = VisibleRefreshInterval;
            _visibleRefreshTimer.IsRepeating = true;
            _visibleRefreshTimer.Tick += (_, _) => Refresh();
            _visibleRefreshTimer.Start();
        }
        else
        {
            _visibleRefreshTimer?.Stop();
            _visibleRefreshTimer = null;
        }
    }

    /// <summary>Re-aggregates the service's records into Rows + summary text.</summary>
    public void Refresh()
    {
        var now = DateTime.Now;
        var windowStart = Period switch
        {
            AppUsagePeriod.Days7 => now.Date.AddDays(-6),
            AppUsagePeriod.Days30 => now.Date.AddDays(-29),
            _ => now.Date,
        };
        _windowStart = windowStart;
        PeriodSubtitle = Period switch
        {
            AppUsagePeriod.Days7 => "Your activity, last 7 days",
            AppUsagePeriod.Days30 => "Your activity, last 30 days",
            _ => "Your activity today",
        };

        // Sessions never cross midnight (the engine splits them), so the
        // start date is the owning day.
        var seconds = new Dictionary<string, double>();
        var names = new Dictionary<string, string>();

        void Accumulate(string appId, string displayName, double duration)
        {
            seconds[appId] = seconds.TryGetValue(appId, out var s) ? s + duration : duration;
            names[appId] = displayName;
        }

        foreach (var r in _service.Records)
        {
            if (r.StartTime < windowStart) continue;
            if (!MatchesSearch(r.AppId, r.DisplayName)) continue;
            Accumulate(r.AppId, r.DisplayName, r.DurationSeconds);
        }

        // Fold in the in-flight session so the current app grows live.
        var open = _service.CurrentSession;
        if (open != null && open.StartTime >= windowStart && MatchesSearch(open.AppId, open.DisplayName))
            Accumulate(open.AppId, open.DisplayName, open.DurationSeconds);

        var ordered = seconds
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (SortByName)
            ordered = ordered.OrderBy(kv => names[kv.Key], StringComparer.OrdinalIgnoreCase).ToList();

        double maxSeconds = ordered.Count > 0 ? ordered.Max(kv => kv.Value) : 0;
        double total = ordered.Sum(kv => kv.Value);

        ReconcileRows(ordered, names, maxSeconds, TopCount);

        TotalText = AppUsageRow.FormatDuration(total);
        MostUsedText = ordered.Count > 0 ? names[ordered[0].Key] : "-";
        IsEmpty = Rows.Count == 0;
        UpdateHasWebsites();
        RepopulateExpandedSubRows();
    }

    /// <summary>Marks rows whose AppId is a supported browser with website data.</summary>
    private void UpdateHasWebsites()
    {
        foreach (var row in Rows)
        {
            var hasData = _websiteService.Records.Any(
                r => r.Browser.Equals(row.AppId, StringComparison.OrdinalIgnoreCase)
                     && r.Date >= _windowStart);
            row.HasWebsites = hasData;
        }
    }

    /// <summary>Toggles the website drill-down for a browser row.</summary>
    public void ToggleExpand(string appId)
    {
        var row = Rows.FirstOrDefault(r => r.AppId == appId);
        if (row == null) return;
        row.IsExpanded = !row.IsExpanded;
        if (row.IsExpanded) PopulateSubRows(row);
    }

    /// <summary>Fills a browser row's sub-rows with its top websites.</summary>
    private void PopulateSubRows(AppUsageRow row)
    {
        row.WebsiteSubRows.Clear();
        var perDomain = new Dictionary<string, double>();
        foreach (var r in _websiteService.Records)
        {
            if (!r.Browser.Equals(row.AppId, StringComparison.OrdinalIgnoreCase)) continue;
            if (r.Date < _windowStart) continue;
            perDomain[r.Domain] = perDomain.TryGetValue(r.Domain, out var s) ? s + r.DurationSeconds : r.DurationSeconds;
        }

        // In-flight website session for this browser.
        var open = _websiteService.CurrentSession;
        if (open.HasValue && open.Value.Browser.Equals(row.AppId, StringComparison.OrdinalIgnoreCase))
            perDomain[open.Value.Domain] = perDomain.TryGetValue(open.Value.Domain, out var s) ? s + open.Value.Seconds : open.Value.Seconds;

        foreach (var kv in perDomain.OrderByDescending(kv => kv.Value).Take(5))
            row.WebsiteSubRows.Add(new WebsiteUsageRow(kv.Key, kv.Value));
    }

    /// <summary>Refreshes sub-rows for any currently expanded browser row.</summary>
    private void RepopulateExpandedSubRows()
    {
        foreach (var row in Rows)
        {
            if (row.IsExpanded) PopulateSubRows(row);
        }
    }

    /// <summary>Fills a browser row's sub-rows with its top websites.</summary>
    private bool MatchesSearch(string appId, string displayName)
        => SearchText.Length == 0
           || displayName.Contains(SearchText, StringComparison.OrdinalIgnoreCase)
           || appId.Contains(SearchText, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reconciles the visible rows with the desired set IN PLACE: existing
    /// rows are updated (and Moved if their rank changed), new apps inserted,
    /// dropped apps removed. No Clear() — the list never flickers.
    /// </summary>
    private void ReconcileRows(
        List<KeyValuePair<string, double>> ordered,
        Dictionary<string, string> names,
        double maxSeconds,
        int topCount)
    {
        var desired = ordered.Take(Math.Max(1, topCount)).ToList();
        var desiredIds = new HashSet<string>(desired.Select(d => d.Key));

        // Drop apps that fell out of the set.
        for (int i = Rows.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(Rows[i].AppId))
                Rows.RemoveAt(i);
        }

        // Update / insert in final display order.
        int targetIndex = 0;
        foreach (var d in desired)
        {
            var fraction = maxSeconds > 0 ? Math.Clamp(d.Value / maxSeconds, 0, 1) : 0;
            var icon = AppIconCache.TryGet(d.Key);

            AppUsageRow? row = null;
            for (int i = 0; i < Rows.Count; i++)
            {
                if (Rows[i].AppId == d.Key) { row = Rows[i]; break; }
            }

            if (row == null)
            {
                Rows.Insert(targetIndex, new AppUsageRow(d.Key, names[d.Key], d.Value, fraction, icon));
            }
            else
            {
                int currentIndex = Rows.IndexOf(row);
                if (currentIndex != targetIndex)
                    Rows.Move(currentIndex, targetIndex); // rank changed — reposition, same container
                row.Update(d.Value, fraction, icon);
            }
            targetIndex++;
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
