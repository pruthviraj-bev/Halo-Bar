using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using DynamicIsland.Models;
using DynamicIsland.Services;

namespace DynamicIsland.Widgets;

/// <summary>
/// STEP 6 (V1.1): Focus Stats overlay page. Same architecture as
/// <see cref="SettingsPanel"/> — a same-window page hosted by ExpandedDashboard,
/// shown over the dashboard and dismissed via <see cref="BackRequested"/>.
///
/// Data flows from the Focus Ring's terminal events (FocusHistoryStore) — this
/// panel owns NO timer, NO polling: aggregates are computed only when the page
/// opens or the period changes.
///
/// Categories reuse the focus preset Name (the only session metadata the app
/// has); no separate taxonomy was invented for stats.
/// </summary>
public sealed partial class FocusStatsPanel : UserControl
{
    private sealed record Period(string Tag, string Label, int? Days);

    private static readonly Period[] Periods =
    {
        new("today", "Today", 1),
        new("7d", "7D", 7),
        new("30d", "30D", 30),
        new("90d", "90D", 90),
        new("all", "All", null),
    };

    private Period _selected = Periods[0];

    // STEP 6.9: bar-click day/week filter for Recent Sessions.
    private DateTime? _recentFilterStart;
    private DateTime? _recentFilterEnd;
    private string _recentFilterLabel = "";
    private List<(FocusSessionRecord Rec, DateTime EndedLocal)> _lastInRange = new();

    public event EventHandler? BackRequested;

    public FocusStatsPanel()
    {
        InitializeComponent();
        ApplyPeriodVisuals();
        // STEP 6 (V1.1): live re-render if the 12/24 h setting flips while the
        // page is open (Settings → General). Cheap — only repaints when visible.
        AppSettings.Changed += OnAppSettingsChanged;
    }

    private void OnAppSettingsChanged()
    {
        if (Visibility == Visibility.Visible) Render();
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
        => BackRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Called by ExpandedDashboard when the page is opened.</summary>
    public void RefreshData() => Render();

    private void PeriodButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag) return;
        var match = Periods.FirstOrDefault(p => p.Tag == tag);
        if (match == null || match.Tag == _selected.Tag) return;
        _selected = match;
        ApplyPeriodVisuals();
        Render();
    }

    private void ApplyPeriodVisuals()
    {
        foreach (var child in FindTaggedButtons(this).OfType<Button>())
        {
            bool active = child.Tag is string t && t == _selected.Tag;
            child.Background = active
                ? (Brush)Application.Current.Resources["AccentBrush"]
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            child.Foreground = active
                ? (Brush)Application.Current.Resources["TextPrimaryBrush"]
                : (Brush)Application.Current.Resources["TextSecondaryBrush"];
        }
    }

    // The period buttons live directly in a StackPanel; enumerate the visual
    // tree once per repaint to find them.
    private static IEnumerable<DependencyObject> FindTaggedButtons(DependencyObject root)
    {
        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is Button b && b.Tag is string) yield return b;
            foreach (var nested in FindTaggedButtons(child)) yield return nested;
        }
    }

    // ── Aggregation + rendering ────────────────────────────────────────────

    private void Render()
    {
        var all = FocusHistoryStore.LoadAll();
        var nowLocal = DateTime.Now;
        DateTime cutoff = _selected.Days switch
        {
            1 => nowLocal.Date,
            7 => nowLocal.Date.AddDays(-6),
            30 => nowLocal.Date.AddDays(-29),
            90 => nowLocal.Date.AddDays(-89),
            _ => DateTime.MinValue,
        };
        var inRange = all
            .Select(r => (Rec: r, EndedLocal: r.EndedAtUtc.ToLocalTime()))
            .Where(x => x.EndedLocal >= cutoff)
            .OrderByDescending(x => x.EndedLocal)
            .ToList();

        // Overview metrics (zero-session safe — no fake numbers).
        int sessions = inRange.Count;
        int totalSeconds = inRange.Sum(x => x.Rec.DurationSeconds);
        MetricTotalTimeValue.Text = FormatDuration(totalSeconds);
        MetricSessionsValue.Text = sessions.ToString();
        MetricAverageValue.Text = sessions > 0 ? FormatDuration(totalSeconds / sessions) : "—";
        MetricRateValue.Text = sessions > 0
            ? $"{Math.Round(inRange.Count(x => x.Rec.Completed) * 100.0 / sessions)}%"
            : "—";

        // STEP 6.10: deltas vs the previous equal-length window (hidden for All).
        RenderComparison(inRange, cutoff);

        // STEP 6.11: daily-goal status appended to the trend subtitle (Today only).
        int goalMinutes = AppSettings.FocusDailyGoalMinutes;
        string goalNote = "";
        if (_selected.Days == 1 && goalMinutes > 0)
        {
            double pct = Math.Min(100.0, totalSeconds * 100.0 / (goalMinutes * 60));
            goalNote = $" · Goal {FormatDuration(goalMinutes * 60)} ({pct:F0}%)";
        }

        bool anyData = totalSeconds > 0 || sessions > 0;
        TrendEmptyNote.Visibility = anyData ? Visibility.Collapsed : Visibility.Visible;
        CategoryEmptyNote.Visibility = anyData ? Visibility.Collapsed : Visibility.Visible;
        RecentEmptyNote.Visibility = sessions > 0 || _recentFilterStart != null ? Visibility.Collapsed : Visibility.Visible;

        var trendItems = inRange.Select(x => (x.EndedLocal, x.Rec.DurationSeconds)).ToList();
        RenderTrend(trendItems, cutoff, nowLocal, goalNote);
        RenderCategories(inRange.Select(x => (x.Rec.Category ?? x.Rec.SessionName, x.Rec.DurationSeconds)).ToList(), totalSeconds);
        _lastInRange = inRange;
        RenderRecent(inRange);
        RenderStreak(all);
    }

    /// <summary>STEP 6.9: clicking a trend bar filters Recent Sessions to that day/week.</summary>
    private void TrendBar_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (sender is not Border { Tag: int index }) return;
        if (index < 0 || index >= _trendRanges.Count) return;
        var (start, end) = _trendRanges[index];

        // Tapping the active bar clears the filter; tapping another re-filters.
        if (_recentFilterStart == start && _recentFilterEnd == end)
            ClearRecentFilter();
        else
        {
            _recentFilterStart = start;
            _recentFilterEnd = end;
            _recentFilterLabel = start.ToString("MMM d");
            RenderRecent(_lastInRange);
        }
    }

    private List<(DateTime, DateTime)> _trendRanges = new();

    private void ClearRecentFilter()
    {
        _recentFilterStart = null;
        _recentFilterEnd = null;
        _recentFilterLabel = "";
        RenderRecent(_lastInRange);
    }

    private void RecentFilterClear_Click(object sender, RoutedEventArgs e) => ClearRecentFilter();

    /// <summary>STEP 6.10: ▲/▼ percent change vs the previous period on two cards.</summary>
    private void RenderComparison(List<(FocusSessionRecord Rec, DateTime EndedLocal)> inRange, DateTime cutoff)
    {
        if (_selected.Days is null or < 2)
        {
            MetricTotalTimeDelta.Visibility = Visibility.Collapsed;
            MetricSessionsDelta.Visibility = Visibility.Collapsed;
            return;
        }
        int days = _selected.Days!.Value;
        var prevStart = cutoff.AddDays(-days);
        var prevEnd = cutoff;
        var prev = inRange.Where(x => x.EndedLocal >= prevStart && x.EndedLocal < prevEnd).ToList();

        int curSec = inRange.Sum(x => x.Rec.DurationSeconds);
        int prevSec = prev.Sum(x => x.Rec.DurationSeconds);
        int curN = inRange.Count, prevN = prev.Count;

        SetDelta(MetricTotalTimeDelta, curSec, prevSec);
        SetDelta(MetricSessionsDelta, curN, prevN);
    }

    private static void SetDelta(TextBlock target, double current, double previous)
    {
        if (previous <= 0)
        {
            target.Visibility = current > 0 ? Visibility.Visible : Visibility.Collapsed;
            target.Text = "new";
            target.Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"];
            return;
        }
        double pct = (current - previous) * 100.0 / previous;
        target.Visibility = Visibility.Visible;
        target.Text = $"{(pct >= 0 ? "▲" : "▼")} {Math.Abs(pct):F0}%";
        target.Foreground = pct >= 0
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 108, 226, 144))
            : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 170, 96));
    }

    /// <summary>
    /// STEP 6 (user request): consecutive-day streak — days counting back from
    /// today (grace: starts at yesterday when today has no completed session
    /// yet) where each day recorded at least one COMPLETED session. Independent
    /// of the selected period; computed from the full history.
    /// </summary>
    private void RenderStreak(List<FocusSessionRecord> all)
    {
        var completedDays = all.Where(r => r.Completed)
            .Select(r => r.EndedAtUtc.ToLocalTime().Date)
            .Distinct()
            .ToHashSet();

        var day = DateTime.Today;
        if (!completedDays.Contains(day))
        {
            // Grace: a streak survives until the day actually ends without focus.
            day = day.AddDays(-1);
        }

        int streak = 0;
        while (completedDays.Contains(day))
        {
            streak++;
            day = day.AddDays(-1);
        }

        if (streak > 0)
        {
            StreakText.Text = streak == 1 ? "1-day streak" : $"{streak}-day streak";
            StreakText.Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"];
            ToolTipService.SetToolTip(StreakChip, "Consecutive days with at least one completed focus session.");
        }
        else
        {
            StreakText.Text = "No streak yet";
            StreakText.Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"];
            ToolTipService.SetToolTip(StreakChip, "Complete one focus session per day to build your streak.");
        }

        // STEP 6.12: milestone badge — highest of 7 / 30 / 100 reached.
        int milestone = streak >= 100 ? 100 : streak >= 30 ? 30 : streak >= 7 ? 7 : 0;
        if (milestone > 0)
        {
            StreakBadge.Visibility = Visibility.Visible;
            StreakBadgeText.Text = $"{milestone}d";
            ToolTipService.SetToolTip(StreakBadge, $"Milestone: {milestone}-day streak reached.");
        }
        else
        {
            StreakBadge.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Daily bars for ≤45-day ranges, weekly buckets beyond that; hourly for Today.</summary>
    private void RenderTrend(List<(DateTime EndedLocal, int Seconds)> items, DateTime cutoff, DateTime nowLocal, string goalNote)
    {
        TrendBarsHost.Children.Clear();
        TrendBarsHost.ColumnDefinitions.Clear();
        TrendLabelsHost.Children.Clear();
        TrendLabelsHost.ColumnDefinitions.Clear();

        // Per-bar tap range for the Recent Sessions day/week filter (STEP 6.9).
        var ranges = new List<(DateTime Start, DateTime End)>();

        List<(string Label, string Tooltip, int Seconds)> buckets;
        string subtitle;
        if (_selected.Days == 1)
        {
            subtitle = "Focus time by hour — today";
            var dayStart = nowLocal.Date;
            buckets = Enumerable.Range(0, 24)
                .Select(h =>
                {
                    int sec = items.Where(x => x.EndedLocal.Hour == h).Sum(x => x.Seconds);
                    return ($"{h:00}", $"Today {HourRange(h)} — {FormatDuration(sec)}", sec);
                })
                .ToList();
            for (int h = 0; h < 24; h++) ranges.Add((dayStart, dayStart.AddDays(1)));
        }
        else if (_selected.Days is null || _selected.Days > 45)
        {
            subtitle = "Focus time per week";
            // Weekly buckets ending today, walking backwards (8 buckets ≈ 56 days covers 90D; All uses the same granularity).
            const int bucketDays = 7;
            var list = new List<(string, string, int)>();
            DateTime end = nowLocal.Date.AddDays(1);
            DateTime earliest = cutoff == DateTime.MinValue
                ? items.Count > 0 ? items.Min(x => x.EndedLocal).Date : end.AddDays(-bucketDays)
                : cutoff.Date;
            for (var bEnd = end; bEnd > earliest; bEnd = bEnd.AddDays(-bucketDays))
            {
                var bStart = bEnd.AddDays(-bucketDays);
                int sec = items.Where(x => x.EndedLocal >= bStart && x.EndedLocal < bEnd).Sum(x => x.Seconds);
                string label = $"{bStart:MM/dd}";
                list.Add((label, $"{bStart:MMM d} – {bEnd.AddDays(-1):MMM d} — {FormatDuration(sec)}", sec));
            }
            list.Reverse();
            buckets = list;
            // ranges were collected forward (oldest→newest) matching the reversed buckets
            var revRanges = new List<(DateTime Start, DateTime End)>();
            for (var bEnd = end; bEnd > earliest; bEnd = bEnd.AddDays(-bucketDays))
                revRanges.Add((bEnd.AddDays(-bucketDays), bEnd));
            revRanges.Reverse();
            ranges.AddRange(revRanges);
        }
        else
        {
            subtitle = "Focus time per day";
            int days = _selected.Days!.Value;
            buckets = Enumerable.Range(0, days)
                .Select(i =>
                {
                    var day = nowLocal.Date.AddDays(-(days - 1 - i));
                    int sec = items.Where(x => x.EndedLocal.Date == day).Sum(x => x.Seconds);
                    return (day.ToString("ddd"), $"{day:ddd, MMM d} — {FormatDuration(sec)}", sec);
                })
                .ToList();
            for (int i = 0; i < days; i++)
                ranges.Add((nowLocal.Date.AddDays(-(days - 1 - i)), nowLocal.Date.AddDays(-(days - 1 - i)).AddDays(1)));
        }

        if (buckets.Count == 0 || items.Count == 0)
        {
            TrendSubtitle.Visibility = Visibility.Collapsed;
            TrendPeakText.Visibility = Visibility.Collapsed;
            return;
        }

        int maxSeconds = buckets.Max(b => b.Seconds);
        int max = Math.Max(maxSeconds, 1);

        // STEP 6.11: daily-goal status appended to the trend subtitle (Today only).
        TrendSubtitle.Text = subtitle + goalNote;
        TrendSubtitle.Visibility = Visibility.Visible;
        TrendPeakText.Text = $"Peak {FormatDuration(maxSeconds)}";
        TrendPeakText.Visibility = maxSeconds > 0 ? Visibility.Visible : Visibility.Collapsed;

        for (int i = 0; i < buckets.Count; i++)
        {
            TrendBarsHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            TrendLabelsHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var (label, tooltip, seconds) = buckets[i];
            double frac = seconds / (double)max;
            var bar = new Border
            {
                Background = (Brush)Application.Current.Resources["AccentBrush"],
                CornerRadius = new CornerRadius(2, 2, 0, 0),
                VerticalAlignment = VerticalAlignment.Bottom,
                Height = Math.Max(frac * 100, seconds > 0 ? 4 : 2),
                Margin = new Thickness(1.5, 0, 1.5, 0),
                Opacity = seconds > 0 ? 1.0 : 0.25,
                Tag = i,
            };
            ToolTipService.SetToolTip(bar, tooltip + "  ·  click to filter recent sessions");
            bar.Tapped += TrendBar_Tapped;   // STEP 6.9
            Grid.SetColumn(bar, i);
            TrendBarsHost.Children.Add(bar);
        }

        // STEP 6.11: thin goal line across the bars at its scaled height.
        if (_selected.Days == 1 && AppSettings.FocusDailyGoalMinutes > 0 && buckets.Count > 0)
        {
            int goalSec = AppSettings.FocusDailyGoalMinutes * 60;
            double goalFrac = Math.Min(goalSec / (double)max, 1);
            var line = new Border
            {
                Height = 1,
                Background = (Brush)Application.Current.Resources["TextSecondaryBrush"],
                Opacity = 0.3,   // STEP 6 revision (user): subtle — present, not loud
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, goalFrac * 100),
            };
            ToolTipService.SetToolTip(line, $"Daily goal — {FormatDuration(goalSec)}");
            Grid.SetColumnSpan(line, buckets.Count);
            TrendBarsHost.Children.Add(line);
        }

        _trendRanges = ranges;   // STEP 6.9: tap targets mirror the bar columns

        // Labels: hourly → quarter-day ticks (12 AM / 6 AM / 12 PM / 6 PM) so the
        // AM↔PM halves stay unmistakable and text never collides; daily 7D → all;
        // wider ranges → every Nth (~10 labels max).
        int labelEvery = _selected.Days == 1 ? 6 : Math.Max(1, (int)Math.Ceiling(buckets.Count / 10.0));
        for (int i = 0; i < buckets.Count; i++)
        {
            string text = _selected.Days == 1 && i % labelEvery == 0
                ? HourLabel(i)
                : i % labelEvery == 0 ? buckets[i].Label : "";
            var tb = new TextBlock
            {
                Text = text,
                FontSize = 9,
                Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
            };
            Grid.SetColumn(tb, i);
            TrendLabelsHost.Children.Add(tb);
        }
    }

    /// <summary>Compact hour tick honoring the 12/24 h setting ("09" / "9 AM").</summary>
    private static string HourLabel(int hour)
        => AppSettings.Use24HourClock
            ? $"{hour:00}"
            : $"{(hour % 12 == 0 ? 12 : hour % 12)} {(hour < 12 ? "AM" : "PM")}";

    /// <summary>STEP 6: hour-range tooltip text honoring the 12/24 h setting ("19:00" / "7:00 PM").</summary>
    private static string HourRange(int hour)
        => AppSettings.Use24HourClock
            ? $"{hour:00}:00"
            : $"{(hour % 12 == 0 ? 12 : hour % 12):00}:00 {(hour < 12 ? "AM" : "PM")}";

    private void RenderCategories(List<(string Name, int Seconds)> items, int totalSeconds)
    {
        CategoryBarHost.Children.Clear();
        CategoryLegendHost.Children.Clear();
        if (totalSeconds <= 0) return;

        var byName = items.GroupBy(x => x.Name)
            .Select(g => (Name: g.Key, Seconds: g.Sum(x => x.Seconds)))
            .OrderByDescending(x => x.Seconds)
            .ToList();

        // Top five categories; the remainder folds into "Other" so the legend stays compact.
        var top = byName.Take(5).ToList();
        int restSeconds = byName.Skip(5).Sum(x => x.Seconds);
        if (restSeconds > 0) top.Add(("Other", restSeconds));

        // Stacked proportion bar — accent at descending opacities keeps it monochrome-clean.
        double[] opacities = { 1.0, 0.75, 0.55, 0.4, 0.28, 0.18 };
        for (int i = 0; i < top.Count; i++)
        {
            var (name, seconds) = top[i];
            double pct = seconds * 100.0 / totalSeconds;
            CategoryBarHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(pct, GridUnitType.Star) });
            var seg = new Border { Background = (Brush)Application.Current.Resources["AccentBrush"], Opacity = opacities[Math.Min(i, opacities.Length - 1)] };
            ToolTipService.SetToolTip(seg, $"{name} — {pct:F0}% ({FormatDuration(seconds)})");
            Grid.SetColumn(seg, i);
            CategoryBarHost.Children.Add(seg);
        }

        for (int i = 0; i < top.Count; i++)
        {
            var (name, seconds) = top[i];
            double pct = seconds * 100.0 / totalSeconds;
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var swatch = new Border
            {
                Width = 8, Height = 8, CornerRadius = new CornerRadius(4),
                Background = (Brush)Application.Current.Resources["AccentBrush"],
                Opacity = opacities[Math.Min(i, opacities.Length - 1)],
                VerticalAlignment = VerticalAlignment.Center,
            };
            var nameText = new TextBlock { Text = name, FontSize = 11, Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"] };
            var rightText = new TextBlock
            {
                Text = $"{pct:F0}%  ·  {FormatDuration(seconds)}",
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
            };
            Grid.SetColumn(swatch, 0);
            Grid.SetColumn(nameText, 1);
            Grid.SetColumn(rightText, 2);
            row.Children.Add(swatch);
            row.Children.Add(nameText);
            row.Children.Add(rightText);
            CategoryLegendHost.Children.Add(row);
        }
    }

    private void RenderRecent(List<(FocusSessionRecord Rec, DateTime EndedLocal)> inRange)
    {
        RecentListHost.Children.Clear();

        // STEP 6.9: optional day/week filter from a tapped trend bar.
        var rows = inRange;
        if (_recentFilterStart != null && _recentFilterEnd != null)
        {
            rows = inRange.Where(x => x.EndedLocal >= _recentFilterStart && x.EndedLocal < _recentFilterEnd).ToList();
            RecentFilterChip.Visibility = Visibility.Visible;
            RecentFilterChip.Content = $"Filtered: {_recentFilterLabel} — clear";
        }
        else
        {
            RecentFilterChip.Visibility = Visibility.Collapsed;
        }

        bool hasRows = rows.Count > 0;
        RecentEmptyNote.Visibility = hasRows ? Visibility.Collapsed : Visibility.Visible;

        foreach (var entry in rows.Take(5))
        {
            var rec = entry.Rec;
            var started = rec.StartedAtUtc.ToLocalTime();
            var ended = rec.EndedAtUtc.ToLocalTime();

            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // STEP 6 revision (user): line 1 = "SessionName - Label" (label subtle
            // white, omitted when empty); line 2 = status with its green/orange.
            var nameStack = new StackPanel { Spacing = 1 };
            var titleLine = new TextBlock { FontSize = 12 };
            titleLine.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = rec.SessionName,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"],
            });
            if (!string.IsNullOrWhiteSpace(rec.Label))
            {
                titleLine.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
                {
                    Text = $"  –  {rec.Label}",
                    Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
                });
            }
            nameStack.Children.Add(titleLine);
            nameStack.Children.Add(new TextBlock
            {
                Text = rec.Completed ? "Completed" : "Interrupted",
                FontSize = 10,
                Foreground = rec.Completed
                    ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 108, 226, 144))
                    : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 170, 96)),
            });

            var timeText = new TextBlock
            {
                Text = $"{started.ToString(TimeFormat)} – {ended.ToString(TimeFormat)}",
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
                VerticalAlignment = VerticalAlignment.Center,
            };
            var durationText = new TextBlock
            {
                Text = FormatDuration(rec.DurationSeconds),
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"],
                VerticalAlignment = VerticalAlignment.Center,
            };

            Grid.SetColumn(nameStack, 0);
            Grid.SetColumn(timeText, 1);
            Grid.SetColumn(durationText, 2);
            row.Children.Add(nameStack);
            row.Children.Add(timeText);
            row.Children.Add(durationText);
            RecentListHost.Children.Add(row);
        }
    }

    /// <summary>STEP 6 (V1.1): 12 h / 24 h per Settings → General.</summary>
    private static string TimeFormat => AppSettings.Use24HourClock ? "HH:mm" : "h:mm tt";

    // ── Halo scrollbar thumb hover (clipboard pattern) ─────────────────────

    private SolidColorBrush? _fsThumbRestBrush;
    private SolidColorBrush? _fsThumbActiveBrush;

    private void SetFocusScrollThumbActive(object sender, bool active)
    {
        if (sender is not Microsoft.UI.Xaml.Controls.Primitives.Thumb thumb) return;
        try
        {
            if (active)
            {
                _fsThumbActiveBrush ??= Application.Current.Resources["AccentBrush"] as SolidColorBrush;
                if (_fsThumbActiveBrush != null) thumb.Background = _fsThumbActiveBrush;
            }
            else
            {
                _fsThumbRestBrush ??= Application.Current.Resources["Semantic.State.Muted"] as SolidColorBrush;
                if (_fsThumbRestBrush != null) thumb.Background = _fsThumbRestBrush;
            }
        }
        catch { }
    }

    private void FocusScrollThumb_PointerEntered(object sender, PointerRoutedEventArgs e) => SetFocusScrollThumbActive(sender, true);
    private void FocusScrollThumb_PointerExited(object sender, PointerRoutedEventArgs e) => SetFocusScrollThumbActive(sender, false);
    private void FocusScrollThumb_PointerPressed(object sender, PointerRoutedEventArgs e) => SetFocusScrollThumbActive(sender, true);
    private void FocusScrollThumb_PointerReleased(object sender, PointerRoutedEventArgs e) => SetFocusScrollThumbActive(sender, false);
    private void FocusScrollThumb_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => SetFocusScrollThumbActive(sender, false);

    /// <summary>STEP 6.13: dump the full focus history to a CSV file in Downloads.</summary>
    private void ExportCsv_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"halo_focus_history_{DateTime.Now:yyyyMMdd_HHmm}.csv");

            var lines = new List<string> { "session_name,category,label,start_local,end_local,duration_seconds,completed" };
            foreach (var r in FocusHistoryStore.LoadAll().OrderBy(r => r.StartedAtUtc))
            {
                lines.Add(string.Join(",",
                    Csv(r.SessionName), Csv(r.Category), Csv(r.Label),
                    r.StartedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    r.EndedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    r.DurationSeconds.ToString(),
                    r.Completed ? "1" : "0"));
            }
            File.WriteAllLines(file, lines);

            ExportInfoText.Text = $"Saved: {file}";
            ExportInfoText.Visibility = Visibility.Visible;
            _exportHideTimer?.Stop();
            _exportHideTimer ??= DispatcherQueue.CreateTimer();
            _exportHideTimer.Interval = TimeSpan.FromSeconds(6);
            _exportHideTimer.IsRepeating = false;
            _exportHideTimer.Tick += (_, _) => { ExportInfoText.Visibility = Visibility.Collapsed; _exportHideTimer.Stop(); };
            _exportHideTimer.Start();
        }
        catch (Exception ex)
        {
            ExportInfoText.Text = $"Export failed: {ex.Message}";
            ExportInfoText.Visibility = Visibility.Visible;
        }
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _exportHideTimer;

    private static string Csv(string? value)
        => value == null ? "" : "\"" + value.Replace("\"", "\"\"") + "\"";

    private static string FormatDuration(int totalSeconds)
    {
        if (totalSeconds <= 0) return "0m";
        var t = TimeSpan.FromSeconds(totalSeconds);
        if (t.TotalHours >= 1)
            return $"{(int)t.TotalHours}h {t.Minutes:00}m";
        if (t.Minutes >= 1)
            return $"{t.Minutes}m";
        return $"{t.Seconds}s";
    }
}
