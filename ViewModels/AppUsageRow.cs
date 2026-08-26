using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace DynamicIsland.ViewModels;

public enum AppUsagePeriod
{
    Today,
    Days7,
    Days30,
}

/// <summary>
/// One UI-ready row: an application with its aggregated usage for the
/// selected period.
///
/// Mutable by design: the ViewModel refreshes every second while Page 3 is
/// visible, and updates EXISTING row instances in place (INPC on the changing
/// properties only). Rebuilding the collection each tick would make
/// ItemsControl tear down and recreate every container per second — visible
/// churn. With in-place updates the numbers simply tick like a stopwatch.
///
/// Browser rows can be expanded to show a per-website drill-down.
/// </summary>
public sealed class AppUsageRow : INotifyPropertyChanged
{
    /// <summary>Grouping key (lowercase process name). Immutable.</summary>
    public string AppId { get; }

    /// <summary>Display name. Stable per app — set at construction.</summary>
    public string DisplayName { get; }

    /// <summary>Letter-tile glyph — first character of the display name.</summary>
    public string Initial { get; }

    private string _durationText;
    /// <summary>"2h 14m" / "48m" / "42s".</summary>
    public string DurationText
    {
        get => _durationText;
        private set { if (_durationText == value) return; _durationText = value; OnPropertyChanged(); }
    }

    private double _durationSeconds;
    /// <summary>Raw counted seconds (sorting, tests, future tooltips).</summary>
    public double DurationSeconds
    {
        get => _durationSeconds;
        private set { if (_durationSeconds.Equals(value)) return; _durationSeconds = value; OnPropertyChanged(); }
    }

    private double _barFraction;
    /// <summary>0..1 relative to the largest row in the current result set.</summary>
    public double BarFraction
    {
        get => _barFraction;
        private set { if (_barFraction.Equals(value)) return; _barFraction = value; OnPropertyChanged(); }
    }

    private GridLength _barFill;
    public GridLength BarFill
    {
        get => _barFill;
        private set { if (_barFill.Equals(value)) return; _barFill = value; OnPropertyChanged(); }
    }

    private GridLength _barTrack;
    public GridLength BarTrack
    {
        get => _barTrack;
        private set { if (_barTrack.Equals(value)) return; _barTrack = value; OnPropertyChanged(); }
    }

    private ImageSource? _icon;
    /// <summary>Extracted app icon (null → letter tile fallback).</summary>
    public ImageSource? Icon
    {
        get => _icon;
        private set { if (ReferenceEquals(_icon, value)) return; _icon = value; OnPropertyChanged(); }
    }

    // ── Website drill-down (browser rows only) ────────────────────────────

    private bool _isExpanded;
    /// <summary>True when the website drill-down is visible.</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set { if (_isExpanded == value) return; _isExpanded = value; OnPropertyChanged(); OnPropertyChanged(nameof(ExpandGlyph)); }
    }

    /// <summary>Top websites for this browser (populated on expand).</summary>
    public ObservableCollection<WebsiteUsageRow> WebsiteSubRows { get; } = new();

    private bool _hasWebsites;
    /// <summary>True when this browser has website data to show.</summary>
    public bool HasWebsites
    {
        get => _hasWebsites;
        internal set { if (_hasWebsites == value) return; _hasWebsites = value; OnPropertyChanged(); }
    }

    /// <summary>Chevron direction for the expand affordance.</summary>
    public string ExpandGlyph => _isExpanded ? "▲" : "▼";

    public event PropertyChangedEventHandler? PropertyChanged;

    internal AppUsageRow(string appId, string displayName, double durationSeconds, double barFraction, ImageSource? icon)
    {
        AppId = appId;
        DisplayName = displayName;
        Initial = string.IsNullOrEmpty(displayName) ? "?" : displayName.Substring(0, 1).ToUpperInvariant();
        _durationSeconds = durationSeconds;
        _durationText = FormatDuration(durationSeconds);
        _barFraction = Math.Clamp(barFraction, 0, 1);
        _barFill = new GridLength(_barFraction, GridUnitType.Star);
        _barTrack = new GridLength(1 - _barFraction, GridUnitType.Star);
        _icon = icon;
    }

    /// <summary>In-place refresh: raises PropertyChanged only for values that changed.</summary>
    internal void Update(double durationSeconds, double barFraction, ImageSource? icon)
    {
        DurationSeconds = durationSeconds;
        DurationText = FormatDuration(durationSeconds);
        BarFraction = Math.Clamp(barFraction, 0, 1);
        var clamped = Math.Clamp(barFraction, 0, 1);
        BarFill = new GridLength(clamped, GridUnitType.Star);
        BarTrack = new GridLength(1 - clamped, GridUnitType.Star);
        Icon = icon;
    }

    public static string FormatDuration(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}h {ts.Minutes:D2}m";
        if (ts.TotalMinutes >= 1) return $"{ts.Minutes}m";
        return $"{ts.Seconds}s";
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
