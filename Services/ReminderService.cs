using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.UI.Dispatching;
using DynamicIsland.Helpers;
using DynamicIsland.Widgets;

namespace DynamicIsland.Services;

/// <summary>
/// Polls To-Do reminders and surfaces due items as big-pill pops.
/// Reuses existing Halo pill expansion (PillDashboard host) — no extra HWND.
/// </summary>
public sealed class ReminderService
{
    private const int OverdueWindowHours = 24;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    private readonly DispatcherQueue _queue;
    private readonly DispatcherQueueTimer _timer;
    private readonly Func<IEnumerable<TaskItem>?> _getTasks;
    private readonly HashSet<string> _fired = new();

    /// <summary>Currently due reminders visible as stacked pills.</summary>
    public ObservableCollection<TaskItem> ActiveReminders { get; } = new();

    /// <summary>Raised when new reminders become due (for chime / expand).</summary>
    public event EventHandler<IReadOnlyList<TaskItem>>? RemindersFired;

    public ReminderService(DispatcherQueue queue, Func<IEnumerable<TaskItem>?> getTasks)
    {
        _queue = queue;
        _getTasks = getTasks;
        _timer = queue.CreateTimer();
        _timer.Interval = PollInterval;
        _timer.IsRepeating = true;
        _timer.Tick += (_, _) => CheckDue();
    }

    public void Start()
    {
        _timer.Start();
        // Immediate check on launch (catches overdue from a previous session).
        _queue.TryEnqueue(CheckDue);
        Logger.Info($"[REMINDER] Service started ({PollInterval.TotalSeconds:F0}s poll, {OverdueWindowHours}h window, stacked).");
    }

    public void Stop() => _timer.Stop();

    /// <summary>Force an immediate due-check (e.g. on Tasks changed, resume).</summary>
    public void CheckDue()
    {
        try
        {
            var tasks = _getTasks()?.ToList();
            // Fallback: if the dashboard isn't loaded yet (island never expanded),
            // read directly from disk so reminders still fire while collapsed.
            if (tasks == null || tasks.Count == 0)
            {
                tasks = Helpers.TodoStore.Load();
                if (tasks.Count == 0) return;
            }

            var now = DateTime.Now;
            var windowStart = now.AddHours(-OverdueWindowHours);

            PruneStale(tasks, now);
            PruneFiredKeys(tasks);

            var due = tasks.Where(t => IsDue(t, now, windowStart, _fired)).ToList();
            if (due.Count == 0) return;

            foreach (var t in due)
            {
                _fired.Add(Key(t));
                if (!ActiveReminders.Any(a => a.Id == t.Id))
                    ActiveReminders.Add(t);
            }

            PlayChime();
            RemindersFired?.Invoke(this, due);
            Logger.Info($"[REMINDER] Fired {due.Count}: {string.Join(", ", due.Select(d => d.Text))}");
        }
        catch (Exception ex)
        {
            Logger.Info($"[REMINDER] CheckDue failed: {ex.Message}");
        }
    }

    private static bool IsDue(TaskItem t, DateTime now, DateTime windowStart, HashSet<string> fired)
        => !t.IsCompleted
           && t.Reminder.HasValue
           && t.Reminder.Value <= now
           && t.Reminder.Value >= windowStart
           && !fired.Contains(Key(t));

    /// <summary>Drops active pills whose task was completed/deleted/rescheduled.</summary>
    private void PruneStale(List<TaskItem> tasks, DateTime now)
    {
        for (int i = ActiveReminders.Count - 1; i >= 0; i--)
        {
            var a = ActiveReminders[i];
            var live = tasks.FirstOrDefault(x => x.Id == a.Id);
            if (live == null || live.IsCompleted || !live.Reminder.HasValue
                || live.Reminder.Value.Ticks != a.Reminder?.Ticks
                || live.Reminder.Value > now)
                ActiveReminders.RemoveAt(i);
        }
    }

    /// <summary>
    /// Keeps the fired-key set bounded: drops keys only when the task itself
    /// is GONE. Deliberately does NOT prune keys of completed tasks — a
    /// completed task can briefly reappear uncompleted in one of the two
    /// views of the list (dashboard memory vs store fallback), and pruning
    /// the key there re-fired the reminder as if it had been snoozed.
    /// </summary>
    private void PruneFiredKeys(List<TaskItem> tasks)
    {
        if (_fired.Count == 0) return;
        var ids = new HashSet<string>(tasks.Select(t => t.Id));
        _fired.RemoveWhere(k =>
        {
            var id = k.Substring(0, k.LastIndexOf('_'));
            return !ids.Contains(id);
        });
    }

    /// <summary>
    /// Ticks the task off: removes the pill, marks it completed and persists.
    /// Prefers the live dashboard list (checkbox updates instantly); falls
    /// back to a store round-trip when the island was never expanded.
    /// </summary>
    public void Complete(TaskItem item)
    {
        try
        {
            ActiveReminders.Remove(item);
            var dash = ExpandedDashboard.Current;
            if (dash != null && dash.TryCompleteFromReminder(item))
            {
                Logger.Info($"[REMINDER] Completed '{item.Text}'");
                return;
            }

            // Dashboard list not loaded (or task unknown) — mutate the store.
            item.IsCompleted = true;
            var all = Helpers.TodoStore.Load();
            var existing = all.FirstOrDefault(x => x.Id == item.Id);
            if (existing != null)
            {
                existing.IsCompleted = true;
                Helpers.TodoStore.Save(all);
                Logger.Info($"[REMINDER] Completed '{item.Text}' (store)");
            }
            // existing == null → task was deleted elsewhere; nothing to do.
        }
        catch (Exception ex)
        {
            Logger.Info($"[REMINDER] Complete failed: {ex.Message}");
        }
    }

    public void Snooze(TaskItem item, TimeSpan delay)
    {
        try
        {
            ActiveReminders.Remove(item);
            var newTime = DateTime.Now.Add(delay);
            item.Reminder = newTime;

            // Update the live dashboard instance and save ITS list — but only
            // when the item actually lives there. Saving an unloaded (empty)
            // dashboard list would wipe the store.
            var dash = ExpandedDashboard.Current;
            var live = dash?.Tasks.FirstOrDefault(x => x.Id == item.Id);
            if (dash != null && live != null)
            {
                if (!ReferenceEquals(live, item)) live.Reminder = newTime;
                Helpers.TodoStore.Save(dash.Tasks.ToList());
            }
            else
            {
                var all = Helpers.TodoStore.Load();
                var existing = all.FirstOrDefault(x => x.Id == item.Id);
                if (existing != null)
                {
                    existing.Reminder = newTime;
                    Helpers.TodoStore.Save(all);
                }
                // existing == null → task deleted elsewhere; drop the snooze.
            }
            Logger.Info($"[REMINDER] Snoozed '{item.Text}' -> {newTime:HH:mm}");
        }
        catch (Exception ex)
        {
            Logger.Info($"[REMINDER] Snooze failed: {ex.Message}");
        }
    }

    public void Open(TaskItem item)
    {
        try
        {
            ActiveReminders.Remove(item);
            // Resolve to the dashboard's live instance so edits hit the real task.
            var live = ExpandedDashboard.Current?.Tasks.FirstOrDefault(x => x.Id == item.Id) ?? item;
            if (App.IslandController is { IsExpanded: false })
                App.IslandController.NotifyIslandClick();
            // Two hops: let the expand animation start, then open the composer.
            _queue.TryEnqueue(() => _queue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () =>
                {
                    try { ExpandedDashboard.Current?.OpenTodoForReminder(live); } catch { }
                }));
            Logger.Info($"[REMINDER] Open '{live.Text}'");
        }
        catch (Exception ex)
        {
            Logger.Info($"[REMINDER] Open failed: {ex.Message}");
        }
    }

    private static string Key(TaskItem t) => $"{t.Id}_{t.Reminder?.Ticks ?? 0}";

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool MessageBeep(uint uType);

    /// <summary>
    /// Chime via the native system notification sound ONLY. Deliberately NOT
    /// WinRT MediaPlayer: creating a media player injects a session into
    /// GlobalSystemMediaTransportControls, which MediaService reads — the
    /// session churn made MusicCard.ShouldShow flicker false, swapping the
    /// pill to weather mid-popup and racing the window region (the dark
    /// artifact). MessageBeep touches no media session.
    /// </summary>
    private void PlayChime()
    {
        try
        {
            MessageBeep(0x40); // MB_ICONINFORMATION — system notification sound
            App.WindowService?.PromotePopupZOrder();
        }
        catch { }
    }
}
