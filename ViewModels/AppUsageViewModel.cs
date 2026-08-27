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
    private const int DefaultTopCount = 10;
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
        // React instantly when website tracking is toggled on/off.
        Models.AppSettings.Changed += () => _queue.TryEnqueue(Refresh);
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

    /// <summary>"Your screen time today" / "…last 7 days" / "…last 30 days".</summary>
    public string PeriodSubtitle
    {
        get => _periodSubtitle;
        private set { if (_periodSubtitle == value) return; _periodSubtitle = value; OnPropertyChanged(); }
    }
    private string _periodSubtitle = "Your screen time today";

    /// <summary>"TOTAL SCREEN TIME" for Today/selected-day, "AVG SCREEN TIME" for 7D/30D.</summary>
    public string UsageLabel
    {
        get => _usageLabel;
        private set { if (_usageLabel == value) return; _usageLabel = value; OnPropertyChanged(); }
    }
    private string _usageLabel = "TOTAL SCREEN TIME";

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
        set
        {
            _period = value;
            OnPropertyChanged();
            // Use backing field to avoid double-Refresh (SelectedDay setter also calls Refresh).
            if (_selectedDay != null) { _selectedDay = null; OnPropertyChanged(nameof(SelectedDay)); OnPropertyChanged(nameof(SelectedDayLabel)); OnPropertyChanged(nameof(HasSelectedDay)); }
            Refresh();
        }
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

    // ── Day selection (7D / 30D chart tap) ─────────────────────────────

    private DateTime? _selectedDay;
    /// <summary>When set, the app list is filtered to just this calendar day.</summary>
    public DateTime? SelectedDay
    {
        get => _selectedDay;
        set { _selectedDay = value; OnPropertyChanged(); OnPropertyChanged(nameof(SelectedDayLabel)); OnPropertyChanged(nameof(HasSelectedDay)); Refresh(); }
    }

    /// <summary>"Tuesday, Aug 26 — 5h 27m".</summary>
    public string SelectedDayLabel
    {
        get
        {
            if (!_selectedDay.HasValue) return "";
            var dayTotal = DailyBreakdown.FirstOrDefault(d => d.Date == _selectedDay.Value).Total;
            return $"{_selectedDay.Value:dddd, MMM d} — {AppUsageRow.FormatDuration(dayTotal)}";
        }
    }

    /// <summary>True when a specific day is selected (shows the clear-X indicator).</summary>
    public bool HasSelectedDay => _selectedDay.HasValue;

    /// <summary>Per-day totals for chart rendering. Updated each Refresh().</summary>
    public List<(DateTime Date, double Total)> DailyBreakdown { get; private set; } = new();

    /// <summary>Toggle a day selection. Tap again to deselect.</summary>
    public void SelectDay(DateTime date)
    {
        SelectedDay = _selectedDay.HasValue && _selectedDay.Value.Date == date.Date ? null : date;
    }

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
            AppUsagePeriod.Days7 => "Your screen time, last 7 days",
            AppUsagePeriod.Days30 => "Your screen time, last 30 days",
            _ => "Your screen time today",
        };

        // Take a single snapshot of each service's records — avoids repeated
        // lock + ToList() calls from UpdateHasWebsites / PopulateSubRows.
        var appRecords = _service.Records;
        var websiteRecords = _websiteService.Records;

        // Sessions never cross midnight (the engine splits them), so the
        // start date is the owning day.
        var seconds = new Dictionary<string, double>();
        var names = new Dictionary<string, string>();

        foreach (var r in appRecords)
        {
            if (r.StartTime < windowStart) continue;
            if (!MatchesSearch(r.AppId, r.DisplayName)) continue;
            seconds[r.AppId] = seconds.TryGetValue(r.AppId, out var s) ? s + r.DurationSeconds : r.DurationSeconds;
            names[r.AppId] = r.DisplayName;
        }

        // Fold in the in-flight session so the current app grows live.
        var open = _service.CurrentSession;
        if (open != null && open.StartTime >= windowStart && MatchesSearch(open.AppId, open.DisplayName))
        {
            seconds[open.AppId] = seconds.TryGetValue(open.AppId, out var s) ? s + open.DurationSeconds : open.DurationSeconds;
            names[open.AppId] = open.DisplayName;
        }

        // ── Compute daily breakdown for the chart ──────────────────────
        var allDayRecords = appRecords.Where(r => r.StartTime >= windowStart).ToList();
        var perDay = allDayRecords.GroupBy(r => r.StartTime.Date)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.DurationSeconds));
        int dayCount = Period == AppUsagePeriod.Today ? 1
            : Period == AppUsagePeriod.Days7 ? 7 : 30;
        var breakdown = new List<(DateTime Date, double Total)>();
        for (int i = 0; i < dayCount; i++)
        {
            var date = now.Date.AddDays(-(dayCount - 1 - i));
            breakdown.Add((date, perDay.TryGetValue(date, out var t) ? t : 0));
        }
        DailyBreakdown = breakdown;

        // ── Filter to selected day if set (7D / 30D chart tap) ─────────
        if (SelectedDay.HasValue)
        {
            var sel = SelectedDay.Value.Date;
            var daySeconds = new Dictionary<string, double>();
            var dayNames = new Dictionary<string, string>();
            foreach (var r in appRecords)
            {
                if (r.StartTime.Date != sel) continue;
                if (!MatchesSearch(r.AppId, r.DisplayName)) continue;
                daySeconds[r.AppId] = daySeconds.TryGetValue(r.AppId, out var ds) ? ds + r.DurationSeconds : r.DurationSeconds;
                dayNames[r.AppId] = r.DisplayName;
            }
            if (open != null && open.StartTime.Date == sel && MatchesSearch(open.AppId, open.DisplayName))
            {
                daySeconds[open.AppId] = daySeconds.TryGetValue(open.AppId, out var ds) ? ds + open.DurationSeconds : open.DurationSeconds;
                dayNames[open.AppId] = open.DisplayName;
            }

            var dayOrdered = daySeconds
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();
            double dayMax = dayOrdered.Count > 0 ? dayOrdered.Max(kv => kv.Value) : 0;
            double dayTotal = dayOrdered.Sum(kv => kv.Value);

            ReconcileRows(dayOrdered, dayNames, dayMax, 20);
            TotalText = AppUsageRow.FormatDuration(dayTotal);
            MostUsedText = dayOrdered.Count > 0 ? dayNames[dayOrdered[0].Key] : "-";
            UsageLabel = "TOTAL SCREEN TIME";
        }
        else
        {
            var ordered = seconds
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (SortByName)
                ordered = ordered.OrderBy(kv => names[kv.Key], StringComparer.OrdinalIgnoreCase).ToList();

            double maxSeconds = ordered.Count > 0 ? ordered.Max(kv => kv.Value) : 0;
            double total = ordered.Sum(kv => kv.Value);

            ReconcileRows(ordered, names, maxSeconds, TopCount);
            MostUsedText = ordered.Count > 0 ? names[ordered[0].Key] : "-";

            // For multi-day periods, show daily average over completed days only
            // (exclude today — it's still in progress and drags the avg down).
            if (Period is AppUsagePeriod.Days7 or AppUsagePeriod.Days30)
            {
                var completedDays = breakdown.Where(d => d.Date.Date < now.Date && d.Total > 0).ToList();
                if (completedDays.Count > 0)
                {
                    var avg = completedDays.Sum(d => d.Total) / completedDays.Count;
                    TotalText = AppUsageRow.FormatDuration(avg);
                }
                else
                {
                    TotalText = "—";
                }
                UsageLabel = "AVG SCREEN TIME";
            }
            else
            {
                TotalText = AppUsageRow.FormatDuration(total);
                UsageLabel = "TOTAL SCREEN TIME";
            }
        }

        IsEmpty = Rows.Count == 0;
        UpdateHasWebsites(websiteRecords);
        RepopulateExpandedSubRows(websiteRecords);
    }

    /// <summary>Marks rows whose AppId is a supported browser with website data.</summary>
    private void UpdateHasWebsites(IReadOnlyList<Services.WebsiteRecord> websiteRecords)
    {
        var trackingOn = Models.AppSettings.WebsiteTrackingEnabled && _websiteService.IsRunning;
        var session = _websiteService.CurrentSession;
        foreach (var row in Rows)
        {
            if (!trackingOn) { row.HasWebsites = false; continue; }
            var hasData = websiteRecords.Any(
                r => r.Browser.Equals(row.AppId, StringComparison.OrdinalIgnoreCase)
                     && r.Date >= _windowStart);
            if (!hasData && session.HasValue
                && session.Value.Browser.Equals(row.AppId, StringComparison.OrdinalIgnoreCase)
                && session.Value.Domain.Length > 0)
                hasData = true;
            row.HasWebsites = hasData;
        }
    }

    /// <summary>Toggles the website drill-down for a browser row.</summary>
    public void ToggleExpand(string appId)
    {
        var row = Rows.FirstOrDefault(r => r.AppId == appId);
        if (row == null) return;
        row.IsExpanded = !row.IsExpanded;
        if (row.IsExpanded) PopulateSubRows(row, _websiteService.Records);
    }

    /// <summary>Fills a browser row's sub-rows with its top websites.</summary>
    private void PopulateSubRows(AppUsageRow row, IReadOnlyList<Services.WebsiteRecord> websiteRecords)
    {
        row.WebsiteSubRows.Clear();
        var perDomain = new Dictionary<string, double>();
        foreach (var r in websiteRecords)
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
    private void RepopulateExpandedSubRows(IReadOnlyList<Services.WebsiteRecord> websiteRecords)
    {
        foreach (var row in Rows)
        {
            if (row.IsExpanded) PopulateSubRows(row, websiteRecords);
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
