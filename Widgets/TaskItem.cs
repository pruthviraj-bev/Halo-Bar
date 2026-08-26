using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using DynamicIsland.Models;
using Microsoft.UI.Xaml.Media;

namespace DynamicIsland.Widgets;

public enum TodoPriority
{
    None,
    Low,
    Medium,
    High
}

public class TaskItem : INotifyPropertyChanged
{
    private string _id = Guid.NewGuid().ToString();
    public string Id
    {
        get => _id;
        set { _id = value; OnPropertyChanged(); }
    }

    private string _text = "";
    public string Text
    {
        get => _text;
        set { _text = value; OnPropertyChanged(); }
    }

    private bool _isCompleted;
    public bool IsCompleted
    {
        get => _isCompleted;
        set
        {
            _isCompleted = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TitleDecorations));
            OnPropertyChanged(nameof(TitleForeground));
            OnPropertyChanged(nameof(IsOverdue));
            OnPropertyChanged(nameof(DueBrush));
        }
    }

    private TodoPriority _priority;
    public TodoPriority Priority
    {
        get => _priority;
        set
        {
            _priority = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PriorityBrush));
            OnPropertyChanged(nameof(PriorityText));
            OnPropertyChanged(nameof(HasPriority));
            OnPropertyChanged(nameof(HasDetails));
        }
    }

    private DateTime? _dueDate;
    public DateTime? DueDate
    {
        get => _dueDate;
        set
        {
            _dueDate = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DueDateText));
            OnPropertyChanged(nameof(IsOverdue));
            OnPropertyChanged(nameof(DueBrush));
            OnPropertyChanged(nameof(HasDue));
            OnPropertyChanged(nameof(HasMeta));
        }
    }

    private DateTime? _reminder;
    public DateTime? Reminder
    {
        get => _reminder;
        set
        {
            _reminder = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ReminderText));
            OnPropertyChanged(nameof(HasReminder));
            OnPropertyChanged(nameof(HasMeta));
        }
    }

    private string _description = "";
    public string Description
    {
        get => _description;
        set { _description = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasNote)); OnPropertyChanged(nameof(HasDetails)); }
    }

    private string? _project;
    public string? Project
    {
        get => _project;
        set { _project = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasProject)); OnPropertyChanged(nameof(HasDetails)); }
    }

    private DateTime _createdAt = DateTime.UtcNow;
    public DateTime CreatedAt
    {
        get => _createdAt;
        set { _createdAt = value; OnPropertyChanged(); }
    }

    // Computed / UI-only members below are excluded from persistence: several
    // return WinRT types (Brush) that System.Text.Json cannot serialize —
    // their presence used to make EVERY save with live tasks throw and get
    // silently swallowed, so nothing ever persisted across launches.

    [JsonIgnore] public string PriorityText => Priority == TodoPriority.None ? "" : Priority.ToString();

    [JsonIgnore] public bool HasPriority => Priority != TodoPriority.None;

    [JsonIgnore] public bool HasDue => DueDate.HasValue;

    [JsonIgnore] public bool HasReminder => Reminder.HasValue;

    // Priority is surfaced by the flag icon on the card, not the meta line.
    [JsonIgnore] public bool HasMeta => HasDue || HasReminder;

    [JsonIgnore] public bool HasDueAndReminder => HasDue && HasReminder;

    /// <summary>Runtime-only: card expanded to show the details panel. Not persisted.</summary>
    private bool _isExpanded;
    [JsonIgnore]
    public bool IsExpanded
    {
        get => _isExpanded;
        set { _isExpanded = value; OnPropertyChanged(); }
    }

    [JsonIgnore] public bool HasNote => !string.IsNullOrWhiteSpace(Description);

    [JsonIgnore] public bool HasProject => !string.IsNullOrWhiteSpace(Project);

    [JsonIgnore] public bool HasDetails => HasNote || HasMeta || HasPriority || HasProject;

    /// <summary>Time-of-day pattern following the General settings 12/24-hour preference.</summary>
    public static string TimePattern => AppSettings.Use24HourClock ? "HH:mm" : "h:mm tt";

    public static string FormatDue(DateTime d)
    {
        var today = DateTime.Today;
        string label;
        if (d.Date == today) label = "Today";
        else if (d.Date == today.AddDays(1)) label = "Tomorrow";
        else if (d.Date == today.AddDays(-1)) label = "Yesterday";
        else if ((d.Date - today).Days is > 1 and < 7) label = d.ToString("dddd");
        else if (d.Year == today.Year) label = d.ToString("MMM d");
        else label = d.ToString("MMM d, yyyy"); // different year — keep it unambiguous
        return d.TimeOfDay == TimeSpan.Zero ? label : $"{label}, {d.ToString(TimePattern)}";
    }

    public static string FormatReminder(DateTime r)
    {
        var today = DateTime.Today;
        if (r.Date == today) return r.ToString(TimePattern);
        if (r.Date == today.AddDays(1)) return "Tomorrow, " + r.ToString(TimePattern);
        return r.Year == today.Year
            ? r.ToString("MMM d, ") + r.ToString(TimePattern)
            : r.ToString("MMM d, yyyy, ") + r.ToString(TimePattern);
    }

    [JsonIgnore] public string DueDateText => DueDate.HasValue ? FormatDue(DueDate.Value) : "";

    [JsonIgnore] public string ReminderText => Reminder.HasValue ? FormatReminder(Reminder.Value) : "";

    [JsonIgnore] public bool IsOverdue => !IsCompleted && DueDate.HasValue && DueDate.Value.Date < DateTime.Today;

    [JsonIgnore]
    public Windows.UI.Text.TextDecorations TitleDecorations =>
        IsCompleted ? Windows.UI.Text.TextDecorations.Strikethrough : Windows.UI.Text.TextDecorations.None;

    /// <summary>Completed titles dim to secondary text; live titles stay primary.</summary>
    [JsonIgnore]
    public Brush? TitleForeground
    {
        get
        {
            try
            {
                return (Brush)Microsoft.UI.Xaml.Application.Current.Resources[
                    IsCompleted ? "TextSecondaryBrush" : "TextPrimaryBrush"];
            }
            catch { return null; }
        }
    }

    // ── Palette (single source of truth) ─────────────────────────────────

    public static Windows.UI.Color PriorityColor(TodoPriority p) => p switch
    {
        TodoPriority.High => Colors.High,
        TodoPriority.Medium => Colors.Medium,
        TodoPriority.Low => Colors.Low,
        _ => Colors.Idle
    };

    private static class Colors
    {
        public static readonly Windows.UI.Color High = Windows.UI.Color.FromArgb(255, 232, 90, 90);
        public static readonly Windows.UI.Color Medium = Windows.UI.Color.FromArgb(255, 242, 170, 96);
        public static readonly Windows.UI.Color Low = Windows.UI.Color.FromArgb(255, 120, 200, 140);
        public static readonly Windows.UI.Color Idle = Windows.UI.Color.FromArgb(255, 150, 150, 150);
        public static readonly Windows.UI.Color DueNormal = Windows.UI.Color.FromArgb(255, 150, 150, 150);
        public static readonly Windows.UI.Color DueToday = Windows.UI.Color.FromArgb(255, 242, 101, 34);
        public static readonly Windows.UI.Color DueOverdue = Windows.UI.Color.FromArgb(255, 242, 143, 63);
    }

    // Cached brushes — bindings read these on every property change; allocating
    // per get churned the GC for no benefit (colors never vary per instance).

    private static readonly Brush HighBrush = new SolidColorBrush(Colors.High);
    private static readonly Brush MediumBrush = new SolidColorBrush(Colors.Medium);
    private static readonly Brush LowBrush = new SolidColorBrush(Colors.Low);
    private static readonly Brush NoneBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
    private static readonly Brush DueNormalBrush = new SolidColorBrush(Colors.DueNormal);
    private static readonly Brush DueTodayBrush = new SolidColorBrush(Colors.DueToday);
    private static readonly Brush DueOverdueBrush = new SolidColorBrush(Colors.DueOverdue);

    [JsonIgnore] public Brush PriorityBrush => Priority switch
    {
        TodoPriority.High => HighBrush,
        TodoPriority.Medium => MediumBrush,
        TodoPriority.Low => LowBrush,
        _ => NoneBrush
    };

    /// <summary>Overdue → orange, due today → accent, otherwise muted grey.</summary>
    [JsonIgnore]
    public Brush DueBrush
    {
        get
        {
            if (IsOverdue) return DueOverdueBrush;
            if (!IsCompleted && DueDate.HasValue && DueDate.Value.Date == DateTime.Today) return DueTodayBrush;
            return DueNormalBrush;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

