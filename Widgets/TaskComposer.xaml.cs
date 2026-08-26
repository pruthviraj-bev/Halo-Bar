using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;
using DynamicIsland.Models;

namespace DynamicIsland.Widgets;

public sealed partial class TaskComposer : UserControl
{
    public delegate void TaskComposerSavedHandler(TaskComposer sender, TaskComposerSavedEventArgs e);
    public delegate void TaskComposerCancelHandler(TaskComposer sender, object e);

    public event TaskComposerSavedHandler? TaskSaved;
    public event TaskComposerCancelHandler? CancelRequested;

    /// <summary>Raised when the user deletes the task being edited from the editor.</summary>
    public event EventHandler<TaskItem>? DeleteRequested;

    private TaskItem? _editing;
    private TodoPriority _priority = TodoPriority.None;
    private DateTime? _due;
    private DateTime? _reminder;
    private string _project = "Inbox";
    private static readonly string[] ProjectPresets = { "Inbox", "Personal", "Work", "Shopping" };

    // Custom project names added this session (persisted on the tasks themselves).
    private static readonly List<string> ExtraProjects = new();

    // Natural-language due detection state: the last day-token seen in the
    // title and whether the current due date came from one. Lets the token be
    // UN-set when the word is edited back out, without ever clobbering a
    // due date the user picked manually.
    private string _lastDateToken = "";
    private bool _dueFromTitle;

    // Placeholder restore text for the "title required" nudge.
    private const string TitlePlaceholderDefault = "Task title";

    public TaskComposer()
    {
        InitializeComponent();
        PopulateFlyouts();
        SyncClockFormats();
    }

    /// <summary>Time pickers follow the General settings 12/24-hour preference.</summary>
    private void SyncClockFormats()
    {
        var clock = AppSettings.Use24HourClock ? "24HourClock" : "12HourClock";
        DueTimePicker.ClockIdentifier = clock;
        ReminderTimePicker.ClockIdentifier = clock;
    }

    // ── Public API ────────────────────────────────────────────────────────

    public void OpenForCreate()
    {
        _editing = null;
        TitleBox.Text = "";
        DescBox.Text = "";
        _priority = TodoPriority.None;
        _due = null;
        _reminder = null;
        _project = "Inbox";
        _lastDateToken = "";
        _dueFromTitle = false;
        SaveBtn.Content = "Add task";
        DeleteTaskBtn.Visibility = Visibility.Collapsed;
        ShowEditor();
    }

    public void OpenForEdit(TaskItem item)
    {
        _editing = item;
        TitleBox.Text = item.Text;
        DescBox.Text = item.Description;
        _priority = item.Priority;
        _due = item.DueDate;
        _reminder = item.Reminder;
        _project = item.Project ?? "Inbox";
        // Seed the token from the saved title WITHOUT touching the saved due —
        // editing the title later should only react to *new* tokens.
        _lastDateToken = DetectDateToken(item.Text).token;
        _dueFromTitle = false;
        SaveBtn.Content = "Save";
        DeleteTaskBtn.Visibility = Visibility.Visible;
        RefreshChips();
        ShowEditor();
    }

    private void ShowEditor()
    {
        AddTrigger.Visibility = Visibility.Collapsed;
        Editor.Visibility = Visibility.Visible;
        AnimateOpen();
        TitleBox.Focus(FocusState.Programmatic);
    }

    private void CloseEditor()
    {
        Editor.Visibility = Visibility.Collapsed;
        AddTrigger.Visibility = Visibility.Visible;
        EditorTransform.Y = -8;
    }

    private void AnimateOpen()
    {
        var sb = new Storyboard();
        var da = new DoubleAnimation
        {
            From = -8,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(160)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(da, EditorTransform);
        Storyboard.SetTargetProperty(da, "Y");
        sb.Children.Add(da);
        sb.Begin();
    }

    // ── Trigger / actions ────────────────────────────────────────────────

    private void AddTrigger_Click(object sender, RoutedEventArgs e) => OpenForCreate();

    private void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        CloseEditor();
        CancelRequested?.Invoke(this, this);
    }

    private void DeleteTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        var item = _editing;
        CloseEditor();
        CancelRequested?.Invoke(this, this);
        if (item != null) DeleteRequested?.Invoke(this, item);
    }

    private void SaveBtn_Click(object sender, RoutedEventArgs e)
    {
        var title = TitleBox.Text.Trim();
        if (string.IsNullOrEmpty(title))
        {
            // Never silently discard what the user typed — keep the editor
            // open and nudge the title field instead.
            NudgeTitleRequired();
            return;
        }

        var item = _editing ?? new TaskItem();
        item.Text = title;
        item.Description = DescBox.Text.Trim();
        item.Priority = _priority;
        item.DueDate = _due;
        item.Reminder = _reminder;
        item.Project = _project;
        if (_editing == null) item.CreatedAt = DateTime.UtcNow;

        TaskSaved?.Invoke(this, new TaskComposerSavedEventArgs(item, _editing == null));
        CloseEditor();
    }

    private System.Threading.CancellationTokenSource? _titleNudgeCts;

    private void NudgeTitleRequired()
    {
        TitleBox.Focus(FocusState.Programmatic);
        TitleBox.PlaceholderText = "Add a title first";
        _titleNudgeCts?.Cancel();
        _titleNudgeCts = new System.Threading.CancellationTokenSource();
        var ct = _titleNudgeCts.Token;
        _ = System.Threading.Tasks.Task.Delay(1600, ct).ContinueWith(
            _ => DispatcherQueue.TryEnqueue(() => { if (!ct.IsCancellationRequested) TitleBox.PlaceholderText = TitlePlaceholderDefault; }));
    }

    private void TitleBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) SaveBtn_Click(sender, e);
        else if (e.Key == VirtualKey.Escape) CancelBtn_Click(sender, e);
    }

    private void TitleBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var (date, token) = DetectDateToken(TitleBox.Text);

        if (token == _lastDateToken) return; // nothing new typed

        bool hadToken = _lastDateToken.Length > 0;
        _lastDateToken = token;

        if (date.HasValue)
        {
            // A (new) day-word appeared — apply it, marking the due as
            // title-derived so removing the word later clears it.
            _due = date;
            _dueFromTitle = true;
            RefreshChips();
        }
        else if (hadToken && _dueFromTitle)
        {
            // The day-word was edited back out and the due came from it —
            // clear instead of leaving a stale due behind. A manually picked
            // due (_dueFromTitle == false) is never touched here.
            _due = null;
            _dueFromTitle = false;
            RefreshChips();
        }
    }

    private void DescBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        // Notes accept Enter for newlines; Esc cancels, Ctrl+Enter saves.
        if (e.Key == VirtualKey.Escape) { CancelBtn_Click(sender, e); e.Handled = true; }
        else if (e.Key == VirtualKey.Enter && IsCtrlDown())
        {
            SaveBtn_Click(sender, e);
            e.Handled = true;
        }
    }

    private static bool IsCtrlDown()
    {
        try
        {
            var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
            return state.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        }
        catch { return false; }
    }

    // ── Due date ──────────────────────────────────────────────────────────

    private void DueChip_Click(object sender, RoutedEventArgs e) { }

    private void DueFlyout_Opened(object sender, object e)
    {
        SyncClockFormats();
        var baseDate = _due ?? DateTime.Today;
        DueDatePicker.Date = new DateTimeOffset(baseDate.Year, baseDate.Month, baseDate.Day, 0, 0, 0, TimeSpan.Zero);
        DueTimePicker.Time = new TimeSpan(baseDate.Hour, baseDate.Minute, 0);
        PromotePopupZOrderWithDelay();
    }

    private void DueDatePicker_DateChanged(object sender, DatePickerValueChangedEventArgs e) => UpdateDueFromPickers();
    private void DueTimePicker_TimeChanged(object sender, TimePickerValueChangedEventArgs e) => UpdateDueFromPickers();

    private void UpdateDueFromPickers()
    {
        var d = DueDatePicker.Date;
        var t = DueTimePicker.Time;
        _due = new DateTime(d.Year, d.Month, d.Day, t.Hours, t.Minutes, 0);
        _dueFromTitle = false; // manual pick wins over any title token
        RefreshChips();
    }

    private void DueQuick_Today(object sender, RoutedEventArgs e) => SetDue(DateTime.Today);
    private void DueQuick_Tomorrow(object sender, RoutedEventArgs e) => SetDue(DateTime.Today.AddDays(1));
    private void DueQuick_Weekend(object sender, RoutedEventArgs e) => SetDue(NextWeekday(DayOfWeek.Saturday));
    private void DueQuick_NextWeek(object sender, RoutedEventArgs e) => SetDue(NextWeekday(DayOfWeek.Monday));

    private void SetDue(DateTime date)
    {
        var time = _due?.TimeOfDay ?? new TimeSpan(9, 0, 0);
        _due = date.Date + time;
        _dueFromTitle = false; // manual pick wins over any title token
        RefreshChips();
    }

    private void DueClear_Click(object sender, RoutedEventArgs e)
    {
        _due = null;
        _dueFromTitle = false;
        RefreshChips();
    }

    // ── Reminder ──────────────────────────────────────────────────────────

    private void ReminderChip_Click(object sender, RoutedEventArgs e) { }

    private void ReminderFlyout_Opened(object sender, object e)
    {
        SyncClockFormats();
        var baseDate = _reminder ?? DateTime.Today;
        ReminderDatePicker.Date = new DateTimeOffset(baseDate.Year, baseDate.Month, baseDate.Day, 0, 0, 0, TimeSpan.Zero);
        ReminderTimePicker.Time = new TimeSpan(baseDate.Hour, baseDate.Minute, 0);
        PromotePopupZOrderWithDelay();
    }

    private void ReminderDatePicker_DateChanged(object sender, DatePickerValueChangedEventArgs e) => UpdateReminderFromPickers();
    private void ReminderTimePicker_TimeChanged(object sender, TimePickerValueChangedEventArgs e) => UpdateReminderFromPickers();

    private void UpdateReminderFromPickers()
    {
        var d = ReminderDatePicker.Date;
        var t = ReminderTimePicker.Time;
        _reminder = new DateTime(d.Year, d.Month, d.Day, t.Hours, t.Minutes, 0);
        RefreshChips();
    }

    private void RemindQuick_Hour(object sender, RoutedEventArgs e) => SetReminder(DateTime.Now.AddHours(1));
    private void RemindQuick_Evening(object sender, RoutedEventArgs e)
        => SetReminder((DateTime.Now.Hour < 18 ? DateTime.Today : DateTime.Today.AddDays(1)).AddHours(18));
    private void RemindQuick_Tomorrow(object sender, RoutedEventArgs e) => SetReminder(DateTime.Today.AddDays(1).AddHours(9));

    private void SetReminder(DateTime when)
    {
        _reminder = when;
        RefreshChips();
    }

    private void RemindClear_Click(object sender, RoutedEventArgs e)
    {
        _reminder = null;
        RefreshChips();
    }

    // ── Priority / Project ────────────────────────────────────────────────

    private void PriorityChip_Click(object sender, RoutedEventArgs e) { }

    private void ProjectChip_Click(object sender, RoutedEventArgs e) { }

    private void PopulateFlyouts()
    {
        PriorityFlyout.Items.Clear();
        foreach (TodoPriority p in new[] { TodoPriority.None, TodoPriority.Low, TodoPriority.Medium, TodoPriority.High })
        {
            var mi = new MenuFlyoutItem { Text = p == TodoPriority.None ? "None" : p.ToString(), Tag = p };
            mi.Click += (_, _) => { _priority = p; RefreshChips(); };
            PriorityFlyout.Items.Add(mi);
        }
    }

    private void RebuildProjectList()
    {
        ProjectList.Children.Clear();

        var idle = (Brush)Application.Current.Resources["TextSecondaryBrush"];
        var active = (Brush)Application.Current.Resources["TextPrimaryBrush"];

        foreach (var proj in ProjectPresets.Concat(ExtraProjects))
        {
            var btn = new Button
            {
                Content = proj,
                Style = (Style)Application.Current.Resources["TaskQuickButtonStyle"],
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Foreground = proj == _project ? active : idle,
                FontSize = 12,
            };
            btn.Click += (_, _) =>
            {
                _project = proj;
                RefreshChips();
                ProjectFlyout.Hide();
            };
            ProjectList.Children.Add(btn);
        }
    }

    private void ProjectFlyout_Opened(object? sender, object e)
    {
        NewProjectBox.Text = "";
        RebuildProjectList();
        PromotePopupZOrderWithDelay();
    }

    private void PromotePopupZOrderWithDelay()
    {
        try
        {
            var dq = DispatcherQueue;
            // Immediate + delayed promotions catch both the Flyout itself and
            // the nested DatePicker/TimePicker calendar popups (created async).
            App.WindowService?.PromotePopupZOrder();
            dq?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () => App.WindowService?.PromotePopupZOrder());
            _ = System.Threading.Tasks.Task.Delay(120).ContinueWith(_ => dq?.TryEnqueue(() => App.WindowService?.PromotePopupZOrder()));
            _ = System.Threading.Tasks.Task.Delay(350).ContinueWith(_ => dq?.TryEnqueue(() => App.WindowService?.PromotePopupZOrder()));
        }
        catch { }
    }

    private void NewProjectBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            CommitNewProject();
            e.Handled = true;
        }
    }

    private void ProjectAdd_Click(object sender, RoutedEventArgs e) => CommitNewProject();

    private void CommitNewProject()
    {
        var name = NewProjectBox.Text?.Trim();
        if (string.IsNullOrEmpty(name)) return;

        RegisterProjects(new[] { name });

        _project = name;
        RefreshChips();
        ProjectFlyout.Hide();
    }

    /// <summary>
    /// Adds externally-supplied project names (e.g. harvested from saved
    /// tasks on load) to the picker so custom projects survive restarts.
    /// Presets and duplicates are ignored.
    /// </summary>
    public void RegisterProjects(IEnumerable<string> projects)
    {
        foreach (var p in projects)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            var name = p.Trim();
            if (!ProjectPresets.Contains(name) && !ExtraProjects.Contains(name))
                ExtraProjects.Add(name);
        }
    }

    private void RefreshChips()
    {
        bool dueSet = _due.HasValue;
        bool remSet = _reminder.HasValue;
        bool priSet = _priority != TodoPriority.None;

        DueChipLabel.Text = dueSet ? TaskItem.FormatDue(_due.GetValueOrDefault()) : "Due date";
        ReminderChipLabel.Text = remSet ? TaskItem.FormatReminder(_reminder.GetValueOrDefault()) : "Reminder";
        PriorityChipLabel.Text = priSet ? _priority.ToString() : "Priority";
        ProjectChipLabel.Text = _project;

        var idle = (Brush)Application.Current.Resources["TextSecondaryBrush"];
        var active = (Brush)Application.Current.Resources["TextPrimaryBrush"];
        DueChipLabel.Foreground = dueSet ? active : idle;
        ReminderChipLabel.Foreground = remSet ? active : idle;
        PriorityChipLabel.Foreground = priSet ? active : idle;

        PriorityIcon.Fill = new SolidColorBrush(TaskItem.PriorityColor(_priority));
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static (DateTime? date, string token) DetectDateToken(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (null, "");
        var lower = text.ToLowerInvariant();
        var words = lower.Split(new[] { ' ', '\t', '\n', '\r', ',', '.', '!', '?' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var w in words)
        {
            DateTime? d = null;
            if (w == "today") d = DateTime.Today;
            else if (w == "tomorrow" || w == "tmr") d = DateTime.Today.AddDays(1);
            // "yesterday" deliberately ignored — a past due date is never useful
            else
            {
                var dw = ParseDayName(w);
                if (dw.HasValue) d = NextWeekday(dw.Value);
            }
            if (d.HasValue) return (d, w);
        }
        return (null, "");
    }

    private static DayOfWeek? ParseDayName(string w) => w switch
    {
        "monday" or "mon" => DayOfWeek.Monday,
        "tuesday" or "tue" or "tues" => DayOfWeek.Tuesday,
        "wednesday" or "wed" => DayOfWeek.Wednesday,
        "thursday" or "thu" or "thurs" => DayOfWeek.Thursday,
        "friday" or "fri" => DayOfWeek.Friday,
        "saturday" or "sat" => DayOfWeek.Saturday,
        "sunday" or "sun" => DayOfWeek.Sunday,
        _ => null
    };

    private static DateTime NextWeekday(DayOfWeek target)
    {
        int add = ((int)target - (int)DateTime.Today.DayOfWeek + 7) % 7;
        if (add == 0) add = 7;
        return DateTime.Today.AddDays(add);
    }
}

public sealed class TaskComposerSavedEventArgs : EventArgs
{
    public TaskItem Item { get; }
    public bool IsNew { get; }
    public TaskComposerSavedEventArgs(TaskItem item, bool isNew)
    {
        Item = item;
        IsNew = isNew;
    }
}
