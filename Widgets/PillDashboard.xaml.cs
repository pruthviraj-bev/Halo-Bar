using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using DynamicIsland.Controls;
using DynamicIsland.Helpers;
using DynamicIsland.Interfaces;
using DynamicIsland.Models;
using DynamicIsland.Services;
using DynamicIsland.Widgets;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace DynamicIsland.Widgets;

public sealed partial class PillDashboard : UserControl, IIslandWidget
{
    private const double CardGap = 5;
    private const uint ThumbnailSize = 64;
    // PASS 15: the floating "Drop here" zone is a large landing surface:
    // pill-width (StackPanel stretch), ~3× the pill height, flush on the pill's
    // top edge (no gap). Its height is derived from the live taskbar height at
    // show time (the pill height is taskbar − 2) — the single source of truth
    // for the popup region target height.
    private const double DropPopupZoneHeightMultiplier = 3;
    private bool _shelfExpanded;
    private bool _isDragOver;

    // ── PASS 18: Bluetooth connected popup ──────────────────────────────────
    // Transient notification shown when a device transitions into Connected.
    // Pure presentation: the Bluetooth subsystem (discovery, state, battery)
    // is untouched. The popup is a temporary extension of Halo Bar — an
    // in-flow row above the compact pill grown via the same StartSizeAnimation
    // band the Drop here zone uses — not a separate notification window.

    // PASS 18.2: the popup's layout follows the pill's current card
    // composition (ResolveBluetoothPopupLayout). Fewer cards → the popup can
    // take more vertical space (vertical composition on the narrow
    // weather-only pill); more cards → compact horizontal card (image left,
    // text right). Height multipliers are per mode.
    private enum BluetoothPopupLayout { Vertical, Horizontal }

    /// <summary>Popup height = this × the pill height (taskbar − 4).</summary>
    private const double BluetoothPopupHeightMultiplier = 2.5;
    private const double BluetoothPopupVerticalHeightMultiplier = 3.5;

    /// <summary>How long the popup stays up before auto-dismissing.</summary>
    private static readonly TimeSpan BluetoothPopupHold = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Last observed connection state per device id. Popup only fires on a
    /// genuine transition INTO Connected; the first sighting (Added, including
    /// initial enumeration of already-connected devices) only records the
    /// baseline. Removed clears the entry so a re-discovered device is treated
    /// as a fresh baseline (no popup storm after radio toggles).
    /// </summary>
    private readonly Dictionary<string, BluetoothConnectionState> _btPrevStates = new();
    private DispatcherQueueTimer? _btPopupTimer;
    private Storyboard? _btPopupStoryboard;
    private bool _btPopupShowing;
    private BluetoothPopupLayout _btPopupLayout = BluetoothPopupLayout.Horizontal;

    // Pre-resolved storage items for drag-out. Resolved when the shelf contents
    // change (NOT inside the drag handler) so StartDragAsync is invoked
    // synchronously from the pointer event — awaiting file resolution between
    // the pointer event and StartDragAsync can drop the user-gesture context
    // and fail the drag. Null until resolution succeeds.
    private List<IStorageItem>? _dragOutItems;

    // Bumped on every ItemsChanged; a rebuild only publishes its result if the
    // version is unchanged, so a slow rebuild can never clobber a newer cache
    // or resurrect items that were cleared while it was resolving.
    private int _shelfVersion;

    // Paths whose thumbnail load already produced no image (no shell thumbnail,
    // or the path no longer resolves). Prevents re-resolving the same item on
    // every shelf change (IO churn + error-log spam). Cleared when the shelf
    // empties, so a re-added file gets a fresh attempt.
    private readonly HashSet<string> _thumbnailAttemptedPaths = new();

    // ── IIslandWidget ────────────────────────────────────────────────────────
    public WidgetPriority Priority => WidgetPriority.Default;
    public bool AutoExpand => false;
    public WindowProfile PreferredProfile => WindowProfile.Collapsed;
    public void OnActivated() { }
    public void OnSuspended() { }
    public void OnResumed() { }
    public void OnDeactivated() { }

    // ── Width signal ─────────────────────────────────────────────────────────
    public event EventHandler<double>? TotalWidthChanged;

    /// <summary>True while the file shelf panel is expanded inline.</summary>
    public bool IsShelfExpanded => _shelfExpanded;

    /// <summary>PASS 15: true while the floating "Drop here" popup is up — the
    /// OLE drop-target acceptance gate widens to include the popup band above
    /// the pill so the DROP HERE area accepts files/folders.</summary>
    public bool IsDropPopupActive => DropHerePopup.Visibility == Visibility.Visible;

    // ── Construction ─────────────────────────────────────────────────────────
    public PillDashboard()
    {
        InitializeComponent();
        // PASS 15: the drop zone fills the pill width (StackPanel stretch)
        // and sits flush on the pill's top edge; its height is set at show
        // time (3× the pill height) from the live taskbar measurement.
        MusicCard.StateChanged += OnCardStateChanged;
        ShelfCard.StateChanged += OnCardStateChanged;
        PomoCard.StateChanged += OnCardStateChanged;
        ShelfCard.ShelfButtonClicked += OnShelfButtonClicked;
        App.FileShelfStore.ItemsChanged += OnShelfItemsChanged;
        // PASS 18: connection-transition detection — popup only on genuine
        // transitions into Connected, never on initial discovery.
        App.BluetoothService.DeviceChanged += OnBluetoothDeviceChanged;
        UpdateCardVisibility();
        Loaded += OnLoaded;
        // PASS 10: keep the window strip sized to the pill's composition sum
        // (see ComputeTotalWidth) — re-reported whenever the strip re-lays out
        // so card visibility/weather-text changes are picked up.
        CardStripBorder.LayoutUpdated += OnCardStripLayoutUpdated;
    }

    // Last width published to the window strip (see OnCardStripLayoutUpdated).
    private double _lastReportedStripWidth = double.NegativeInfinity;

    /// <summary>
    /// PASS 10 (fix): re-reports the outer pill's width whenever the strip
    /// re-lays out. The reported value is the FIXED COMPOSITION SUM of the
    /// visible cards (see <see cref="ComputeTotalWidth"/>) — never a width
    /// measured inside the window. Both ActualWidth and DesiredSize of the
    /// strip are capped by the window they are measured in, which made the
    /// window chase itself: the pomo card rendered at x=326 inside a 322-wide
    /// window (ActualWidth never reported the clipped column) and the pill
    /// collapsed to the weather width when DesiredSize was measured at a
    /// narrow window. The composition sum depends only on card visibility +
    /// per-card content, so it converges in one step and the window grows to
    /// fit any card combination. The hysteresis guard (2 DIP) prevents an
    /// animation feedback loop: once the window matches the composition, the
    /// computed value stops changing and no further reports fire.
    /// </summary>
    private void OnCardStripLayoutUpdated(object? sender, object e)
    {
        if (CardStripBorder == null) return;
        // While reminder big-pill is up, keep the window big — don't let the
        // compact CardStrip width report shrink it back to pill size (would clip
        // the 420-wide reminder). CardStrip stays compact width but centered.
        if (ReminderPopup.Visibility == Visibility.Visible)
        {
            CardStripBorder.Width = ComputeTotalWidth();
            return;
        }
        double width = ComputeTotalWidth();
        // Keep the shell width synced to the LIVE composition sum on every
        // layout pass. ApplyCardStripPillHeight only sets it on card-state
        // changes — at that moment a just-shown card (e.g. weather) is not
        // measured yet, so ComputeTotalWidth falls back to its CardWidth
        // budget (170), the shell gets sized too wide, and the centered
        // CardStrip pushes the card right with a dark gap on the left. This
        // converges the shell to the measured width once layout settles.
CardStripBorder.Width = width;
        if (Math.Abs(width - _lastReportedStripWidth) < 2.0) return;
        _lastReportedStripWidth = width;
        TotalWidthChanged?.Invoke(this, width);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // PASS 9: outer pill height = live taskbar height − 2 DIP (dynamic, never
        // hardcoded). Re-applied whenever the card strip re-lays out so a
        // taskbar-height change that reaches WindowService is picked up.
        ApplyCardStripPillHeight();
        TotalWidthChanged?.Invoke(this, ComputeTotalWidth());
        RefreshFileList();
        _ = RebuildDragOutCacheAsync();
        _ = LoadThumbnailsAsync();
        SetupReminders();
    }

    // ── Reminder big-pill (stacked) — SAME hierarchy as Bluetooth popup ──────

    private Storyboard? _reminderStoryboard;
    private DispatcherQueueTimer? _reminderGuardTimer;
    private bool _remindersHooked;

    private void SetupReminders()
    {
        if (_remindersHooked) return;
        var svc = App.ReminderService;
        if (svc == null)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => SetupReminders());
            return;
        }
        _remindersHooked = true;
        svc.ActiveReminders.CollectionChanged += (_, _) => DispatcherQueue.TryEnqueue(SyncReminderPopup);
        svc.RemindersFired += (_, _) => DispatcherQueue.TryEnqueue(SyncReminderPopup);
        App.IslandController.IsExpandedChanged += (_, expanded) => DispatcherQueue.TryEnqueue(() =>
        {
            if (expanded)
            {
                HideReminderPopup();
            }
            else
            {
                // Let the dashboard collapse animation finish (~190-240ms)
                // before growing the popup band — growing mid-collapse races
                // the region and can leave a stale wide window shape behind.
                var t = DispatcherQueue.CreateTimer();
                t.Interval = TimeSpan.FromMilliseconds(320);
                t.IsRepeating = false;
                t.Tick += (_, _) => SyncReminderPopup();
                t.Start();
            }
        });
        SyncReminderPopup();
        svc.CheckDue();
    }

    private void SyncReminderPopup()
    {
        var svc = App.ReminderService;
        if (svc == null || ReminderList == null) return;
        var items = svc.ActiveReminders.ToList();
        if (items.Count == 0)
        {
            HideReminderPopup();
            return;
        }
        var visible = items.Take(3).ToList();
        ReminderList.ItemsSource = visible;
        if (items.Count > 3)
        {
            ReminderMoreText.Text = $"+{items.Count - 3} more · open To-Do to see all";
            ReminderMoreText.Visibility = Visibility.Visible;
        }
        else
        {
            ReminderMoreText.Visibility = Visibility.Collapsed;
        }
        ReminderCountText.Text = $"· {items.Count}";
        ShowReminderPopup();
        UpdateReminderPopupSize();
    }

    private double EstimateReminderPopupHeight()
    {
        int n = App.ReminderService?.ActiveReminders.Count ?? 0;
        n = Math.Min(n, 3);
        double h = 28 + n * 58 + Math.Max(0, n - 1) * 6 + 22;
        if ((App.ReminderService?.ActiveReminders.Count ?? 0) > 3) h += 18;
        return Math.Max(h, 90);
    }

    // Last size applied for the reminder band — the 400ms guard only re-asserts
    // when these change, so an unchanged layout never restarts the animation.
    private int _lastReminderW = -1;
    private int _lastReminderH = -1;

    private void UpdateReminderPopupSize()
    {
        if (App.IslandController.IsExpanded) return;
        double popupHeight = EstimateReminderPopupHeight();
        ReminderPopup.Height = popupHeight;
        var (w, h) = App.WindowService.CompactSize;
        int targetH = h + (int)popupHeight;
        if (w == _lastReminderW && targetH == _lastReminderH) return;
        _lastReminderW = w;
        _lastReminderH = targetH;
        App.WindowService.StartSizeAnimation(w, targetH);
    }

    private void ShowReminderPopup()
    {
        bool wasVisible = ReminderPopup.Visibility == Visibility.Visible;
        ReminderPopup.Visibility = Visibility.Visible;
        if (!wasVisible) AnimateReminderPopup(true);
        UpdateReminderPopupSize();
        StartReminderGuard();
    }

    private void HideReminderPopup()
    {
        if (ReminderPopup.Visibility != Visibility.Visible) return;
        StopReminderGuard();
        _lastReminderW = -1;
        _lastReminderH = -1;
        AnimateReminderPopup(false);
        if (!App.IslandController.IsExpanded)
        {
            CardStripBorder.HorizontalAlignment = HorizontalAlignment.Left;
            var (w, h) = App.WindowService.CompactSize;
            App.WindowService.StartSizeAnimation(w, h);
        }
    }

    private void StartReminderGuard()
    {
        StopReminderGuard();
        _reminderGuardTimer = DispatcherQueue.CreateTimer();
        _reminderGuardTimer.Interval = TimeSpan.FromMilliseconds(400);
        _reminderGuardTimer.IsRepeating = true;
        _reminderGuardTimer.Tick += (_, _) =>
        {
            if (ReminderPopup.Visibility != Visibility.Visible || App.IslandController.IsExpanded)
            {
                StopReminderGuard();
                return;
            }
            // Re-assert the band size only when something actually changed;
            // otherwise snap the window region to the exact popup state —
            // heals a stale or wrongly-wide region (the same thing an
            // expand/collapse cycle does) without restarting the animation.
            // Never snaps while the shelf or Bluetooth popup owns the band.
            if (_shelfExpanded || _btPopupShowing || DropHerePopup.Visibility == Visibility.Visible)
                return;
            int beforeW = _lastReminderW, beforeH = _lastReminderH;
            UpdateReminderPopupSize();
            if (_lastReminderW == beforeW && _lastReminderH == beforeH)
            {
                // The region must cover popup + the pill strip below it (same
                // total the size animation targets) — passing the popup height
                // alone clipped the music/weather pill out of the region.
                double totalBand = EstimateReminderPopupHeight() + App.WindowService.TaskbarHeightDips;
                try { App.Window.ReassertVisibleRegion(true, totalBand); } catch { }
            }
        };
        _reminderGuardTimer.Start();
    }

    private void StopReminderGuard()
    {
        _reminderGuardTimer?.Stop();
        _reminderGuardTimer = null;
    }

    private void AnimateReminderPopup(bool show)
    {
        _reminderStoryboard?.Stop();
        _reminderStoryboard = null;
        var sb = new Storyboard();
        double ms = 180;
        var opacity = new DoubleAnimation
        {
            From = show ? 0.0 : 1.0,
            To = show ? 1.0 : 0.0,
            Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(opacity, ReminderPopup);
        Storyboard.SetTargetProperty(opacity, "Opacity");
        sb.Children.Add(opacity);
        foreach (var axis in new[] { "ScaleX", "ScaleY" })
        {
            var scale = new DoubleAnimation
            {
                From = show ? 0.96 : 1.0,
                To = show ? 1.0 : 0.96,
                Duration = TimeSpan.FromMilliseconds(ms),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(scale, ReminderPopupTransform);
            Storyboard.SetTargetProperty(scale, axis);
            sb.Children.Add(scale);
        }
        var ty = new DoubleAnimation
        {
            From = show ? 12.0 : 0.0,
            To = show ? 0.0 : 8.0,
            Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(ty, ReminderPopupTransform);
        Storyboard.SetTargetProperty(ty, "TranslateY");
        sb.Children.Add(ty);
        if (!show)
        {
            sb.Completed += (_, _) => ReminderPopup.Visibility = Visibility.Collapsed;
        }
        _reminderStoryboard = sb;
        sb.Begin();
    }

    private void OnReminderCompleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is TaskItem t)
            App.ReminderService?.Complete(t);
    }

    private void OnReminderSnooze10Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is TaskItem t)
            App.ReminderService?.Snooze(t, TimeSpan.FromMinutes(10));
    }

    private void OnReminderSnooze60Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is TaskItem t)
            App.ReminderService?.Snooze(t, TimeSpan.FromHours(1));
    }

    private void OnReminderOpenClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is TaskItem t)
            App.ReminderService?.Open(t);
    }

    private void ApplyCardStripPillHeight()
    {
        if (CardStripBorder == null) return;
        // Pill shell height = 42 DIP (user-specified; the taskbar is 48 DIP, so
        // this leaves a 6 DIP gap above the pill for the taskbar's top border line).
        CardStripBorder.Height = 42;

        // PASS 16: the shell spans the FULL pill width (the same composition
        // sum the window region is sized to) so the black container equals the
        // visible pill; the card strip is centered inside it, which puts the
        // music capsule dead-center instead of left-hugging with a dark band
        // on the right (the capsule is content-sized ~288 vs the 320 budget).
        CardStripBorder.Width = ComputeTotalWidth();

        // Exact-fit vertical math (user-specified shell height 42):
        //  outer pill  = 42
        //  inner       = outer − 6  (3 DIP shell padding each side) → capsule
        //  content     = inner − 4  (2 DIP capsule padding each side)
        // MusicPillCard scales its ContentGrid + album art to this, so the
        // content fits the capsule exactly (no bottom spill) and the capsule
        // fills the padded inner area with symmetric 3 DIP rims.
        double contentHeight = Math.Max(42 - 6 - 4, 12);
        if (MusicCard != null)
            MusicCard.ContentAreaHeight = contentHeight;

        // PASS 10 (pomodoro ring card): square tile matching the MUSIC card's
        // full capsule height (the inner area above), so the ring card reads
        // the same size as the music card.
        double tileSize = Math.Max(42 - 6, 24);
        if (PomoCard != null)
            PomoCard.TileSize = tileSize;
    }

    // ── Card visibility ───────────────────────────────────────────────────────
    private void OnCardStateChanged(object? sender, EventArgs e)
    {
        UpdateCardVisibility();
        ApplyCardStripPillHeight();
        TotalWidthChanged?.Invoke(this, ComputeTotalWidth());

        // PASS 18.2: if the Bluetooth popup is up, re-shape it to the new
        // composition (e.g. music starts → vertical becomes horizontal).
        if (_btPopupShowing && !App.IslandController.IsExpanded && !_shelfExpanded)
        {
            var layout = ResolveBluetoothPopupLayout();
            if (layout != _btPopupLayout)
                ApplyBluetoothPopupLayout(layout, resizeRegion: true);
        }
        // Reminder big-pill width syncs live to pill composition (weather / music / pomo / shelf)
        if (ReminderPopup.Visibility == Visibility.Visible && !App.IslandController.IsExpanded && !_shelfExpanded)
        {
            UpdateReminderPopupSize();
        }
    }

    private void OnShelfItemsChanged(object? sender, EventArgs e)
    {
        _shelfVersion++;
        UpdateCardVisibility();
        TotalWidthChanged?.Invoke(this, ComputeTotalWidth());
        RefreshFileList();
        _ = RebuildDragOutCacheAsync();
        _ = LoadThumbnailsAsync();

        // Auto-collapse shelf panel if cleared
        if (App.FileShelfStore.IsEmpty)
        {
            // Fresh shelf: re-added files get a new thumbnail attempt.
            _thumbnailAttemptedPaths.Clear();
            if (_shelfExpanded)
                CollapseShelf();
        }
    }

    private void UpdateCardVisibility()
    {
        bool musicVisible = MusicCard.ShouldShow;
        bool shelfVisible = ShelfCard.ShouldShow;
        bool pomoVisible = PomoCard.ShouldShow;

        MusicCard.Visibility = musicVisible
            ? Visibility.Visible
            : Visibility.Collapsed;

        WeatherCard.Visibility = musicVisible
            ? Visibility.Collapsed
            : Visibility.Visible;

        ShelfCard.Visibility = shelfVisible
            ? Visibility.Visible
            : Visibility.Collapsed;

        PomoCard.Visibility = pomoVisible
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>
    /// PASS 10 (fix): the outer pill's width as the FIXED COMPOSITION SUM of
    /// the visible cards. This is the authoritative signal the window strip is
    /// sized to — never a window-constrained measurement (see
    /// OnCardStripLayoutUpdated). Per card:
    ///  - Music: fixed budget (CardWidth 320). The card's true width is
    ///    content-driven (title up to 110), but any in-window measurement is
    ///    capped by the window during growth, so the constant is the only
    ///    reliable source — the pill grows to the full music composition
    ///    instead of chasing a squeezed measure.
    ///  - Weather: measured (ActualWidth/DesiredSize) — it is the only/first
    ///    card and always fits the window, so the measure is real. Falls back
    ///    to CardWidth (170) only before the first layout.
    ///  - Shelf: fixed 48 (its root Grid is a fixed width).
    ///  - Pomo: fixed 40 tile.
    /// Every card carries the same 5 DIP left margin (strip XAML), so the
    /// composition adds CardGap per visible card (weather is first — no gap).
    /// Plus the outer shell's 3+3 DIP padding.
    /// </summary>
    private double ComputeTotalWidth()
    {
        // Hug-content widths (user-specified): every visible card contributes
        // its MEASURED width when available, falling back to its CardWidth
        // budget only before the first layout pass. The old budget-only sums
        // (music 320 vs ~288 rendered) left dark slack inside the shell that
        // made the centered strip look off; measuring keeps the shell exactly
        // content + padding so centering is exact.
        double total = 0;

        if (MusicCard.Visibility == Visibility.Visible)
        {
            double measured = Math.Max(MusicCard.ActualWidth, MusicCard.DesiredSize.Width);
            total += CardGap + (measured > 1 ? measured : MusicCard.CardWidth);
        }
        else if (WeatherCard.Visibility == Visibility.Visible)
        {
            double measured = Math.Max(WeatherCard.ActualWidth, WeatherCard.DesiredSize.Width);
            total += measured > 1 ? measured : WeatherCard.CardWidth;
        }

        if (ShelfCard.Visibility == Visibility.Visible)
        {
            double measured = Math.Max(ShelfCard.ActualWidth, ShelfCard.DesiredSize.Width);
            total += CardGap + (measured > 1 ? measured : ShelfCard.CardWidth);
        }

        if (PomoCard.Visibility == Visibility.Visible)
        {
            double measured = Math.Max(PomoCard.ActualWidth, PomoCard.DesiredSize.Width);
            total += CardGap + (measured > 1 ? measured : PomoCard.CardWidth);
        }

        // Outer shell padding (3 + 3).
        total += 6;

        return total;
    }

    // ── Shelf expand/collapse ─────────────────────────────────────────────────
    private void OnShelfButtonClicked(object? sender, EventArgs e)
    {
        if (_shelfExpanded)
            CollapseShelf();
        else
            ExpandShelf();
    }

    private void ExpandShelf()
    {
        _shelfExpanded = true;
        VisualStateManager.GoToState(this, "ShelfExpanded", true);
        RefreshFileList();

        // The user can now drag the handle, so make sure the drag payload and
        // the first item's thumbnail (the drag ghost) are ready — otherwise a
        // fast first drag silently cancels or shows the generic ghost.
        _ = RebuildDragOutCacheAsync();
        _ = LoadThumbnailsAsync();

        // Grow window upward — same pattern as ClipboardWidget.ExpandWidget()
        var (width, _) = App.WindowService.CompactSize;
        App.WindowService.StartSizeAnimation(width, 340);
    }

    private void CollapseShelf()
    {
        _shelfExpanded = false;
        VisualStateManager.GoToState(this, "ShelfCollapsed", true);

        var (width, height) = App.WindowService.CompactSize;
        App.WindowService.StartSizeAnimation(width, height);
    }

    private void RefreshFileList()
    {
        // Rows are re-templated on every refresh — drop the stale selection ref.
        _selectedRow = null;
        if (FileList == null) return;
        FileList.ItemsSource = null;
        FileList.ItemsSource = App.FileShelfStore.Items;
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        App.FileShelfStore.Clear();
    }

    // ── Drag handling (PASS 37 + PASS 38 + PASS 54 + PASS 56) ────────────────
    // Drag-and-drop hover over the pill shows ONLY the small floating "Drop
    // here" popup ABOVE the pill (DropHerePopup) — the File Shelf is never
    // expanded by hover alone and the compact pill content stays untouched.
    // Drop is the single point where files are staged (then the shelf's normal
    // icon/count behavior applies).
    //
    // PASS 38 (GOAL 2) layer forensics: the real Explorer drag is a WinUI/
    // Windows drag lifecycle (OLE DragEnter/DragOver/Drop), NOT mouse hover.
    // Every event is logged as [DRAG] with cursor / data formats /
    // containsStorageItems / shelf state / hwnd+window rect so the failing
    // layer (Explorer → Windows drag manager → Halo HWND → XAML drop target →
    // ExpandShelf) is attributed by evidence. The StorageItems gate is relaxed
    // to any shell-file format because real Explorer drags are known to arrive
    // without StorageItems synthesis in unpackaged WinUI 3 apps, and drop-path
    // resolution prefers the OLE FileDrop format over the flaky
    // GetStorageItemsAsync (microsoft/microsoft-ui-xaml#9296).
    // True when the current expansion was opened BY DRAG (vs. the shelf icon
    // button) — drag-leave must close a drag-opened shelf but must NOT close a
    // button-opened one. (PASS 54: drags no longer open the shelf, so this only
    // guards the pre-existing button-opened state.)
    private bool _dragOpenedShelf;
    private int _dragOverLogCount;

    private static void LogDrag(string evt, DragEventArgs e, bool hasStorage, bool shelfExpanded, bool dragOver, bool allowDrop)
    {
        try
        {
            var pt = e.GetPosition(null); // app-window coordinates
            string formats = string.Join(",", e.DataView.AvailableFormats);
            bool hasFileDrop = formats.Contains("FileDrop", StringComparison.OrdinalIgnoreCase);
            bool hasShellIdList = formats.Contains("Shell IDList Array", StringComparison.OrdinalIgnoreCase);
            // PASS 39 (GOAL 2): HWND-level hit-test attribution — cursor pixel
            // owner, halo hwnd, insideHaloRegion/insidePillRegion — so the drag
            // decision tree (hit-test → OLE registration → data formats) can be
            // answered from a single line.
            string hitTest = App.Window.DescribeDragHitTest();
            Logger.Info($"[P39-DRAG] event={evt} cursor=({pt.X:F0},{pt.Y:F0}) dataFormats=[{formats}] " +
                        $"hasStorageItems={hasStorage} hasFileDrop={hasFileDrop} hasShellIdList={hasShellIdList} " +
                        $"allowDrop={allowDrop} shelfExpanded={shelfExpanded} dragOver={dragOver} " +
                        $"{hitTest}");
        }
        catch (Exception ex)
        {
            Logger.Error("[P39-DRAG] log failed", ex);
        }
    }

    // ── PASS 56/10.1: floating "Drop here" popup ────────────────────────────
    // During an external file-drag hover the Halo shows a large drop-zone
    // popup ABOVE the compact pill. Geometry uses the existing popup system:
    // the pill region grows upward from the taskbar strip (StartSizeAnimation
    // → the MainWindow popup stage) while the compact pill stays anchored and
    // its content stays visible; the drop zone is an in-flow StackPanel row
    // (pill-width, ~3× the pill height, flush on the pill) that occupies the
    // revealed band. The zone also plays a small in/out animation (opacity
    // 0→1, scale 0.92→1, translateY down→0).

    /// <summary>
    /// Shows the floating popup. DragEnter must NOT open the File Shelf, expand
    /// the dashboard, or replace the pill content — it only reveals the popup
    /// and grows the pill region by the chip height.
    /// </summary>
    private void ShowDropHerePopup()
    {
        _isDragOver = true;
        _dragOpenedShelf = !_shelfExpanded;
        if (App.FileShelfStore.IsFull) return;
        // The popup belongs to the compact pill — never show it (or resize the
        // region) while the dashboard is expanded, where the pill is hidden.
        if (App.IslandController.IsExpanded) return;
        // An open shelf occupies the band above the pill — never popup over it.
        if (_shelfExpanded) return;

        // PASS 15: zone height = 3× the pill height (taskbar − 4), flush on
        // the pill's top edge — no gap. Grows the popup region by exactly the
        // zone height.
        double pillHeight = Math.Max(App.WindowService.TaskbarHeightDips - 4, 1);
        double zoneHeight = DropPopupZoneHeightMultiplier * pillHeight;
        DropHerePopup.Height = zoneHeight;
        DropHerePopup.Visibility = Visibility.Visible;
        AnimateDropHerePopup(show: true);

        var (w, h) = App.WindowService.CompactSize;
        App.WindowService.StartSizeAnimation(w, h + (int)zoneHeight);
    }

    /// <summary>
    /// Hides the floating popup and returns the pill region to the compact
    /// strip. A shelf the user opened with the icon button is left alone.
    /// </summary>
    private void HideDropHerePopup()
    {
        _isDragOver = false;
        if (DropHerePopup.Visibility != Visibility.Visible) return;

        AnimateDropHerePopup(show: false);

        // Never shrink an expanded dashboard; the chip is only shown while the
        // compact pill is the base object, so this never collapses an
        // icon-opened shelf either.
        if (App.IslandController.IsExpanded) return;
        var (w, h) = App.WindowService.CompactSize;
        App.WindowService.StartSizeAnimation(w, h);
    }

    private Storyboard? _dropPopupStoryboard;

    private void AnimateDropHerePopup(bool show)
    {
        _dropPopupStoryboard?.Stop();
        _dropPopupStoryboard = null;

        var storyboard = new Storyboard();
        double ms = 160;

        var opacity = new DoubleAnimation
        {
            From = show ? 0.0 : 1.0,
            To = show ? 1.0 : 0.0,
            Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(opacity, DropHerePopup);
        Storyboard.SetTargetProperty(opacity, "Opacity");
        storyboard.Children.Add(opacity);

        foreach (var axis in new[] { "ScaleX", "ScaleY" })
        {
            var scale = new DoubleAnimation
            {
                From = show ? 0.92 : 1.0,
                To = show ? 1.0 : 0.92,
                Duration = TimeSpan.FromMilliseconds(ms),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(scale, DropHerePopupTransform);
            Storyboard.SetTargetProperty(scale, axis);
            storyboard.Children.Add(scale);
        }

        var translateY = new DoubleAnimation
        {
            From = show ? 10.0 : 0.0,
            To = show ? 0.0 : 10.0,
            Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(translateY, DropHerePopupTransform);
        Storyboard.SetTargetProperty(translateY, "TranslateY");
        storyboard.Children.Add(translateY);

        if (!show)
            storyboard.Completed += OnDropPopupHideCompleted;

        _dropPopupStoryboard = storyboard;
        storyboard.Begin();
    }

    private void OnDropPopupHideCompleted(object? sender, object e)
    {
        _dropPopupStoryboard = null;
        if (!_isDragOver)
            DropHerePopup.Visibility = Visibility.Collapsed;
    }

    // ── PASS 18: Bluetooth connected popup ─────────────────────────────────

    /// <summary>
    /// Watches granular device changes and pops the notification only when a
    /// device transitions INTO Connected. The first sighting of a device
    /// (Added — including a device already connected when the app starts)
    /// records the baseline without popping; battery-only updates (a GATT
    /// refresh republishes Updated with the same Connected state) never
    /// re-trigger. Removed clears the baseline so a re-discovered device
    /// starts fresh. All DeviceChanged events arrive on the UI thread
    /// (BluetoothService dispatches), so no marshaling is needed.
    ///
    /// Startup guard: during initial enumeration (AdapterStatus Initializing)
    /// snapshots are recorded as baselines but never pop — the AEP can report
    /// an already-connected device as conn=False first and flip it to
    /// conn=True mid-enumeration, which is NOT a connection event. Pops only
    /// fire once enumeration has completed (Ready).
    /// </summary>
    private void OnBluetoothDeviceChanged(object? sender, BluetoothDeviceChangedEventArgs e)
    {
        var device = e.Device;

        if (e.Change == BluetoothDeviceChange.Removed)
        {
            _btPrevStates.Remove(device.Id);
            return;
        }

        bool wasConnected = _btPrevStates.TryGetValue(device.Id, out var prev)
            && prev == BluetoothConnectionState.Connected;
        _btPrevStates[device.Id] = device.ConnectionState;

        // PASS 21: the Settings → Bluetooth "Show connection popup" toggle gates
        // the popup at the trigger point — disabled means devices connect
        // silently. The rest of the Bluetooth subsystem is untouched.
        if (!wasConnected && device.IsConnected
            && App.BluetoothService.AdapterStatus == BluetoothAdapterStatus.Ready
            && Models.AppSettings.ShowBluetoothConnectionPopup)
        {
            ShowBluetoothPopup(device);
        }
    }

    /// <summary>
    /// Shows (or refreshes) the connected-device popup. A second device
    /// connecting while the popup is already up updates the content and
    /// restarts the hold timer — never a stack of overlapping popups.
    /// Guarded like the Drop here zone: never while the dashboard is expanded,
    /// the shelf is open, or the drop zone is up (they own the same band).
    /// </summary>
    private void ShowBluetoothPopup(BluetoothDeviceInfo device)
    {
        if (App.IslandController.IsExpanded) return;
        if (_shelfExpanded) return;
        if (DropHerePopup.Visibility == Visibility.Visible) return;

        PopulateBluetoothPopup(device);

        // PASS 18.2: layout follows the pill's current card composition.
        var layout = ResolveBluetoothPopupLayout();
        bool firstShow = !_btPopupShowing;
        if (firstShow)
        {
            ApplyBluetoothPopupLayout(layout, resizeRegion: true);
            BluetoothPopup.Visibility = Visibility.Visible;
            AnimateBluetoothPopup(show: true);
        }
        else if (layout != _btPopupLayout)
        {
            // The pill composition changed while the popup was up — re-shape it.
            ApplyBluetoothPopupLayout(layout, resizeRegion: true);
        }
        _btPopupShowing = true;

        RestartBluetoothPopupTimer();
        int? level = device.Battery?.DeviceLevel;
        Logger.Info($"[BLUETOOTH-POPUP] showing '{device.Name}' level={(level.HasValue ? level.Value.ToString() + "%" : "n/a")} layout={layout} firstShow={firstShow}");
    }

    /// <summary>
    /// PASS 18.2: resolves the popup layout from the pill's ACTUAL card
    /// composition (not arbitrary offsets):
    ///   • weather only (no music, no pomodoro) → VERTICAL — the pill is
    ///     narrow, so the device content stacks (image top, name, Connected +
    ///     battery below) and uses the taller band.
    ///   • anything else (music and/or pomodoro present) → HORIZONTAL — the
    ///     pill is wide enough for the image-left / text-right card.
    /// </summary>
    private BluetoothPopupLayout ResolveBluetoothPopupLayout()
    {
        bool musicVisible = MusicCard.Visibility == Visibility.Visible;
        bool pomoVisible = PomoCard.Visibility == Visibility.Visible;
        return (!musicVisible && !pomoVisible)
            ? BluetoothPopupLayout.Vertical
            : BluetoothPopupLayout.Horizontal;
    }

    private double ResolveBluetoothPopupHeightDip(BluetoothPopupLayout layout)
    {
        double pillHeight = Math.Max(App.WindowService.TaskbarHeightDips - 4, 1);
        double multiplier = layout == BluetoothPopupLayout.Vertical
            ? BluetoothPopupVerticalHeightMultiplier
            : BluetoothPopupHeightMultiplier;
        return multiplier * pillHeight;
    }

    /// <summary>
    /// Switches the popup between its vertical and horizontal compositions and
    /// sizes the popup (and, when asked, the popup band above the pill) to the
    /// resolved mode.
    /// </summary>
    private void ApplyBluetoothPopupLayout(BluetoothPopupLayout layout, bool resizeRegion)
    {
        bool vertical = layout == BluetoothPopupLayout.Vertical;
        BluetoothPopupHorizontalLayout.Visibility = vertical ? Visibility.Collapsed : Visibility.Visible;
        BluetoothPopupVerticalLayout.Visibility = vertical ? Visibility.Visible : Visibility.Collapsed;
        _btPopupLayout = layout;

        double popupHeight = ResolveBluetoothPopupHeightDip(layout);
        BluetoothPopup.Height = popupHeight;
        if (resizeRegion)
        {
            var (w, h) = App.WindowService.CompactSize;
            App.WindowService.StartSizeAnimation(w, h + (int)popupHeight);
        }
    }

    /// <summary>
    /// Fills BOTH layout compositions with the device content (name, art with
    /// per-asset zoom, green Connected, battery only when Windows exposes a
    /// level). Only the active layout is visible, so populating both is cheap.
    /// </summary>
    private void PopulateBluetoothPopup(BluetoothDeviceInfo device)
    {
        BluetoothPopupDeviceName.Text = device.Name;
        BluetoothPopupVerticalName.Text = device.Name;

        ApplyBluetoothPopupImage(BluetoothPopupDeviceImage, BluetoothPopupFallbackIcon, device.Type);
        ApplyBluetoothPopupImage(BluetoothPopupVerticalImage, BluetoothPopupVerticalFallback, device.Type);

        int? level = device.Battery?.DeviceLevel;
        if (level.HasValue)
        {
            var kind = (AppIconKind)new BluetoothBatteryIconConverter().Convert(level.Value, typeof(AppIconKind), null!, "");
            BluetoothPopupBatteryIcon.Kind = kind;
            BluetoothPopupBatteryText.Text = $"{level.Value}%";
            BluetoothPopupBatteryRow.Visibility = Visibility.Visible;
            BluetoothPopupVerticalBatteryIcon.Kind = kind;
            BluetoothPopupVerticalBatteryText.Text = $"{level.Value}%";
            BluetoothPopupVerticalBatteryRow.Visibility = Visibility.Visible;
        }
        else
        {
            BluetoothPopupBatteryRow.Visibility = Visibility.Collapsed;
            BluetoothPopupVerticalBatteryRow.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// Sets the device PNG on an image element with the per-asset art zoom
    /// (the PNG canvas is padded — the art fills only ~45%; sizing the Image
    /// element up makes the VISIBLE art fill the 64 DIP box flush-left while
    /// the transparent padding overflows invisibly). Falls back to the Fluent
    /// Bluetooth glyph when the type has no asset.
    /// </summary>
    private static void ApplyBluetoothPopupImage(Image image, AppIcon fallback, BluetoothDeviceType type)
    {
        var source = new BluetoothDeviceImageConverter().Convert(type, typeof(BitmapImage), null!, "") as BitmapImage;
        if (source != null)
        {
            image.Source = source;
            image.Visibility = Visibility.Visible;
            double zoom = BluetoothDeviceImageConverter.ArtZoomFor(type);
            double artBox = 64 * zoom;
            image.Width = artBox;
            image.Height = artBox;
            fallback.Visibility = Visibility.Collapsed;
        }
        else
        {
            image.Source = null;
            image.Visibility = Visibility.Collapsed;
            image.Width = 64;
            image.Height = 64;
            fallback.Visibility = Visibility.Visible;
        }
    }

    private void RestartBluetoothPopupTimer()
    {
        _btPopupTimer?.Stop();
        if (_btPopupTimer == null)
        {
            _btPopupTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _btPopupTimer.Tick += OnBluetoothPopupTimerTick;
        }
        _btPopupTimer.Interval = BluetoothPopupHold;
        _btPopupTimer.IsRepeating = false;
        _btPopupTimer.Start();
    }

    private void OnBluetoothPopupTimerTick(DispatcherQueueTimer sender, object args)
        => HideBluetoothPopup();

    /// <summary>
    /// Auto-dismisses the popup and returns the pill region to the compact
    /// strip. Never shrinks an expanded dashboard (the popup is only shown
    /// while compact); the fade-out still runs and collapses the row.
    /// </summary>
    private void HideBluetoothPopup()
    {
        if (!_btPopupShowing) return;
        _btPopupShowing = false;
        _btPopupTimer?.Stop();
        _btPopupTimer = null;

        AnimateBluetoothPopup(show: false);

        if (App.IslandController.IsExpanded) return;
        var (w, h) = App.WindowService.CompactSize;
        App.WindowService.StartSizeAnimation(w, h);
        Logger.Info("[BLUETOOTH-POPUP] dismissed");
    }

    /// <summary>
    /// Subtle Halo Bar entrance/exit: fade + slight upward rise + gentle
    /// scale-in on show; fade + slight drop on hide. No Windows-notification
    /// slide, no bounce. The exit storyboard collapses the row on completion.
    /// </summary>
    private void AnimateBluetoothPopup(bool show)
    {
        _btPopupStoryboard?.Stop();
        _btPopupStoryboard = null;

        var storyboard = new Storyboard();
        double ms = 180;

        var opacity = new DoubleAnimation
        {
            From = show ? 0.0 : 1.0,
            To = show ? 1.0 : 0.0,
            Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(opacity, BluetoothPopup);
        Storyboard.SetTargetProperty(opacity, "Opacity");
        storyboard.Children.Add(opacity);

        foreach (var axis in new[] { "ScaleX", "ScaleY" })
        {
            var scale = new DoubleAnimation
            {
                From = show ? 0.96 : 1.0,
                To = show ? 1.0 : 0.96,
                Duration = TimeSpan.FromMilliseconds(ms),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(scale, BluetoothPopupTransform);
            Storyboard.SetTargetProperty(scale, axis);
            storyboard.Children.Add(scale);
        }

        var translateY = new DoubleAnimation
        {
            From = show ? 12.0 : 0.0,
            To = show ? 0.0 : 8.0,
            Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(translateY, BluetoothPopupTransform);
        Storyboard.SetTargetProperty(translateY, "TranslateY");
        storyboard.Children.Add(translateY);

        if (!show)
            storyboard.Completed += OnBluetoothPopupHideCompleted;

        _btPopupStoryboard = storyboard;
        storyboard.Begin();
    }

    private void OnBluetoothPopupHideCompleted(object? sender, object e)
    {
        _btPopupStoryboard = null;
        if (!_btPopupShowing)
            BluetoothPopup.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// PASS 38 (GOAL 2): accepts Explorer file/folder drags regardless of
    /// whether WinRT surfaces them as StorageItems — real Explorer drags can
    /// arrive with only the OLE formats (FileDrop / Shell IDList Array) when
    /// StorageItems synthesis is unavailable. All three mean "a shell item
    /// drag" and should open the shelf.
    /// </summary>
    private static bool DragCarriesFiles(DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems)) return true;
        foreach (var fmt in e.DataView.AvailableFormats)
        {
            if (fmt.Equals("FileDrop", StringComparison.OrdinalIgnoreCase)
                || fmt.Equals("Shell IDList Array", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// PASS 38 (GOAL 2): resolves the dropped paths robustly. WinRT's
    /// GetStorageItemsAsync is known to be unreliable for Explorer drags in
    /// WinUI 3 (#9296) — prefer the OLE FileDrop format (CF_HDROP → string[]),
    /// fall back to StorageItems.
    /// </summary>
    private static async Task<List<string>> ResolveDroppedPathsAsync(DataPackageView view)
    {
        var paths = new List<string>();
        try
        {
            if (view.Contains("FileDrop") && await view.GetDataAsync("FileDrop") is string[] drop)
                paths.AddRange(drop);
            if (paths.Count == 0)
            {
                var items = await view.GetStorageItemsAsync();
                foreach (var item in items)
                    paths.Add(item.Path);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("[DRAG] dropped-path resolution failed", ex);
        }
        return paths;
    }

    private void OnDragEnter(object sender, DragEventArgs e)
    {
        LogDrag("enter", e, e.DataView.Contains(StandardDataFormats.StorageItems), _shelfExpanded, _isDragOver, RootGrid.AllowDrop);
        if (!DragCarriesFiles(e)) return;

        if (App.FileShelfStore.IsFull) return;

        e.AcceptedOperation =
            Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;

        // PASS 54 + PASS 56: drag-hover over the pill shows ONLY the small
        // floating "Drop here" popup above the pill — the File Shelf must NOT
        // expand merely because an item hovers. It opens only when files are
        // actually dropped.
        ShowDropHerePopup();
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        // DragOver fires many times per second — log the first one per session
        // and then only in verbose mode (HALO_P38_DRAGLOG=1 / HALO_P39_DRAGLOG=1).
        bool hasStorage = e.DataView.Contains(StandardDataFormats.StorageItems);
        if (Helpers.MotionDiagnostics.EnableP38DragLog
            || Helpers.MotionDiagnostics.EnableP39DragLog
            || (++_dragOverLogCount % 20) == 1)
            LogDrag("over", e, hasStorage, _shelfExpanded, _isDragOver, RootGrid.AllowDrop);

        if (!DragCarriesFiles(e)) return;

        if (App.FileShelfStore.IsFull) return;

        e.AcceptedOperation =
            Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;

        // PASS 54: hover never expands the shelf — the "Drop here" popup
        // (already shown by OnDragEnter) is the only hover visual.
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        LogDrag("leave", e, e.DataView.Contains(StandardDataFormats.StorageItems), _shelfExpanded, _isDragOver, RootGrid.AllowDrop);
        if (!_isDragOver) return;
        _isDragOver = false;

        HideDropHerePopup();

        // Close only a shelf that was opened by the drag itself; a shelf the
        // user opened with the icon button stays open.
        if (_dragOpenedShelf && _shelfExpanded)
            CollapseShelf();
        _dragOpenedShelf = false;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        LogDrag("drop", e, e.DataView.Contains(StandardDataFormats.StorageItems), _shelfExpanded, _isDragOver, RootGrid.AllowDrop);
        _isDragOver = false;
        _dragOpenedShelf = false;
        HideDropHerePopup();

        var paths = await ResolveDroppedPathsAsync(e.DataView);
        if (paths.Count == 0)
        {
            // Nothing valid dropped — collapse back to pill
            if (_shelfExpanded)
                CollapseShelf();
            else
            {
                var (w, h) = App.WindowService.CompactSize;
                App.WindowService.StartSizeAnimation(w, h);
            }
            return;
        }

        foreach (var path in paths)
            App.FileShelfStore.TryAdd(path);

        // Collapse back to pill after drop — shelf icon will appear
        // showing the count. User clicks shelf icon to see contents.
        CollapseShelf();
    }

    // ── PASS 47 (GOAL 2) — native OLE drag signal entry points ─────────────
    // Explorer file drags do not surface as XAML DragEnter on this window, so
    // WindowService's OLE drop target calls these instead of OnDragEnter etc.
    // They mirror the XAML handlers minus the event args: the ENTER signal is
    // accepted without resolving the payload (QueryGetData only), the DROP is
    // the single place that resolves it.

    /// <summary>
    /// Native OLE drag-enter signal. Mirrors <see cref="OnDragEnter"/>: accepts
    /// any shell-file drag. PASS 54/PASS 56: this must NOT mutate the shelf's
    /// expanded state — it shows only the transient floating "Drop here" popup
    /// above the compact pill. The File Shelf opens only when files are
    /// actually dropped. The payload is NOT resolved here.
    /// </summary>
    public void NotifyExternalDragEnter()
    {
        Logger.Info($"[SHELF-EXT] NotifyExternalDragEnter isDragOver={_isDragOver} shelfExpanded={_shelfExpanded} full={App.FileShelfStore.IsFull}");
        if (App.FileShelfStore.IsFull) return;
        if (_isDragOver) return;

        ShowDropHerePopup();
    }

    /// <summary>
    /// Native OLE drag-leave signal. Mirrors <see cref="OnDragLeave"/>: closes
    /// only a shelf that the drag itself opened.
    /// </summary>
    public void NotifyExternalDragLeave()
    {
        Logger.Info($"[SHELF-EXT] NotifyExternalDragLeave isDragOver={_isDragOver} shelfExpanded={_shelfExpanded}");
        if (!_isDragOver) return;
        _isDragOver = false;

        HideDropHerePopup();

        if (_dragOpenedShelf && _shelfExpanded)
            CollapseShelf();
        _dragOpenedShelf = false;
    }

    /// <summary>
    /// Native OLE drop completion. Mirrors <see cref="OnDrop"/> with the paths
    /// already resolved by the OLE target: adds them to the shelf and collapses
    /// back to the pill.
    /// </summary>
    public void AcceptExternalDrop(string[] paths)
    {
        Logger.Info($"[SHELF-EXT] AcceptExternalDrop pathCount={paths.Length} shelfExpanded={_shelfExpanded}");
        _isDragOver = false;
        _dragOpenedShelf = false;
        HideDropHerePopup();

        if (paths.Length == 0)
        {
            // Nothing valid dropped — collapse back to pill
            if (_shelfExpanded)
                CollapseShelf();
            else
            {
                var (w, h) = App.WindowService.CompactSize;
                App.WindowService.StartSizeAnimation(w, h);
            }
            return;
        }

        foreach (var path in paths)
            App.FileShelfStore.TryAdd(path);

        CollapseShelf();
    }

    // ── Drag-out handle ───────────────────────────────────────────────────

    /// <summary>
    /// CanDrag initiation (system drag threshold; no manual pointer capture).
    /// Populates the DataPackage from the pre-resolved cache so the platform
    /// translates the StorageItems to CF_HDROP for Win32 targets (Explorer,
    /// desktop), and sets a custom ghost from the first staged item's real
    /// shell thumbnail — the default WinUI visual is a generic text box.
    /// </summary>
    private void OnDragStarting(UIElement sender, DragStartingEventArgs args)
    {
        try
        {
            var items = _dragOutItems;
            if (items == null || items.Count == 0)
            {
                args.Cancel = true;
                return;
            }

            args.Data.RequestedOperation =
                DataPackageOperation.Copy | DataPackageOperation.Move;
            args.AllowedOperations =
                DataPackageOperation.Copy | DataPackageOperation.Move;
            args.Data.SetStorageItems(items);

            // Real shell thumbnail as the drag ghost; falls back to the default
            // visual when the first item's thumbnail isn't loaded yet.
            var storeItems = App.FileShelfStore.Items;
            if (storeItems.Count > 0 && storeItems[0].Thumbnail is BitmapImage bmp)
                args.DragUI.SetContentFromBitmapImage(bmp);
        }
        catch (Exception ex)
        {
            // Fail soft: never let a drag-start exception escape the gesture.
            Logger.Error("PillDashboard: drag-out start failed", ex);
            args.Cancel = true;
        }
    }

    /// <summary>
    /// Fires when the drag ends. A completed drop (copy or move) means the
    /// files left the shelf.
    /// </summary>
    private void OnDropCompleted(UIElement sender, DropCompletedEventArgs args)
    {
        if ((args.DropResult & (DataPackageOperation.Copy | DataPackageOperation.Move)) != 0)
            App.FileShelfStore.Clear();
    }

    /// <summary>
    /// Resolves the currently staged files into IStorageItem objects so the
    /// drag-out handler can call StartDragAsync synchronously. Runs on the UI
    /// thread; paths that can no longer be resolved are skipped. Null when the
    /// shelf is empty or nothing could be resolved.
    /// </summary>
    private async Task RebuildDragOutCacheAsync()
    {
        _dragOutItems = null;
        int version = _shelfVersion;

        // Snapshot: the store can mutate between awaits (e.g. a drop lands while
        // we resolve), which would invalidate the live list's enumerator.
        var files = new List<StashedFile>(App.FileShelfStore.Items);
        if (files.Count == 0) return;

        var items = new List<IStorageItem>(files.Count);
        foreach (var f in files)
        {
            try
            {
                items.Add(f.IsFolder
                    ? await StorageFolder.GetFolderFromPathAsync(f.Path)
                    : await StorageFile.GetFileFromPathAsync(f.Path));
            }
            catch (Exception ex)
            {
                Logger.Error($"PillDashboard: drag-out resolve failed for '{f.Path}'", ex);
            }
        }

        // Publish only if the shelf didn't change while we were resolving.
        if (version != _shelfVersion) return;
        if (items.Count > 0)
            _dragOutItems = items;
    }

    // ── File list row interactions ───────────────────────────────────────────

    // PASS 16: glass item cards — white translucent tint at rest, stronger white
    // on hover, Azure ~70% when selected. Non-null brushes keep the card
    // hit-testable (a null background would let taps fall through in gaps).
    private static readonly SolidColorBrush RowHoverBrush = new(Windows.UI.Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush RowDefaultBrush = new(Windows.UI.Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush RowSelectedBrush = CreateSelectedBrush();

    /// <summary>Card currently highlighted by single-tap selection; null when none.</summary>
    private Border? _selectedRow;

    private static SolidColorBrush CreateSelectedBrush()
    {
        // PASS 16: the selected card turns Azure ~70% — keeps the item content
        // readable while making selection unmistakable. Neutral fallback when the
        // accent resource is unavailable.
        if (Application.Current.Resources.TryGetValue("AccentBrush", out var value) && value is SolidColorBrush accent)
            return new SolidColorBrush(accent.Color) { Opacity = 0.7 };
        return new SolidColorBrush(Windows.UI.Color.FromArgb(0xB3, 0x5B, 0x9C, 0xFF));
    }

    private void OnFileRowPointerEntered(object sender,
        PointerRoutedEventArgs e)
    {
        var row = (Border)sender;
        if (!ReferenceEquals(row, _selectedRow))
            row.Background = RowHoverBrush;
    }

    private void OnFileRowPointerExited(object sender,
        PointerRoutedEventArgs e)
    {
        var row = (Border)sender;
        if (!ReferenceEquals(row, _selectedRow))
            row.Background = RowDefaultBrush;
    }

    /// <summary>Single tap selects/highlights the row (open is double-tap or Enter).</summary>
    private void OnFileRowTapped(object sender,
        TappedRoutedEventArgs e)
    {
        e.Handled = true;

        // Taps that land on the row's remove button belong to the button.
        if (IsInsideButton(e.OriginalSource)) return;

        if (sender is Border row)
            SelectRow(row);
    }

    /// <summary>
    /// Double-tap opens the staged file/folder with its default handler.
    /// The shelf collapses once the item is launched (transient-island behavior).
    /// </summary>
    private async void OnFileRowDoubleTapped(object sender,
        Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true; // must be set before any await below

        // Double-taps that land on the row's remove button belong to the button.
        if (IsInsideButton(e.OriginalSource)) return;

        if (sender is FrameworkElement { DataContext: StashedFile file })
            await LaunchAndCollapseAsync(file);
    }

    private void SelectRow(Border row)
    {
        if (ReferenceEquals(_selectedRow, row)) return;

        if (_selectedRow != null)
            _selectedRow.Background = RowDefaultBrush;

        _selectedRow = row;
        row.Background = RowSelectedBrush;
    }

    // ── Shelf scrollbar thumb (PASS 16) ─────────────────────────────────────
    // Azure accent on the Halo scrollbar thumb while hovered/dragged; muted
    // white at rest — same interaction language as the Clipboard/Bluetooth
    // cards. The thumb's Border binds its Background via TemplateBinding, so
    // swapping Thumb.Background re-tints the visual instantly.
    private SolidColorBrush? _shelfScrollThumbRestBrush;
    private SolidColorBrush? _shelfScrollThumbActiveBrush;

    private void SetShelfScrollThumbActive(object sender, bool active)
    {
        if (sender is not Thumb thumb) return;
        if (active)
        {
            _shelfScrollThumbActiveBrush ??= Application.Current.Resources["AccentBrush"] as SolidColorBrush;
            if (_shelfScrollThumbActiveBrush != null) thumb.Background = _shelfScrollThumbActiveBrush;
        }
        else
        {
            _shelfScrollThumbRestBrush ??= Application.Current.Resources["Semantic.State.Muted"] as SolidColorBrush;
            if (_shelfScrollThumbRestBrush != null) thumb.Background = _shelfScrollThumbRestBrush;
        }
    }

    private void ShelfScrollThumb_PointerEntered(object sender, PointerRoutedEventArgs e) => SetShelfScrollThumbActive(sender, true);
    private void ShelfScrollThumb_PointerExited(object sender, PointerRoutedEventArgs e) => SetShelfScrollThumbActive(sender, false);
    private void ShelfScrollThumb_PointerPressed(object sender, PointerRoutedEventArgs e) => SetShelfScrollThumbActive(sender, true);
    private void ShelfScrollThumb_PointerReleased(object sender, PointerRoutedEventArgs e) => SetShelfScrollThumbActive(sender, false);
    private void ShelfScrollThumb_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => SetShelfScrollThumbActive(sender, false);

    private async Task LaunchAndCollapseAsync(StashedFile file)
    {
        if (await TryLaunchAsync(file))
            CollapseShelf();
    }

    /// <summary>
    /// Removes the row's item from the shelf (auto-collapses when empty).
    /// </summary>
    private void OnFileRowRemoveClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: StashedFile file })
            App.FileShelfStore.Remove(file.Path);
    }

    private static bool IsInsideButton(object originalSource)
    {
        for (var current = originalSource as DependencyObject;
             current != null;
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is Button) return true;
        }
        return false;
    }

    /// <summary>
    /// Opens the staged item with its default handler — files via
    /// LaunchFileAsync, folders via LaunchFolderAsync (Explorer). Same pattern
    /// as the original ExpandedDashboard File Shelf.
    /// </summary>
    private static async Task<bool> TryLaunchAsync(StashedFile file)
    {
        try
        {
            // Returns false when the user declines (no handler, cancelled prompt).
            return file.IsFolder
                ? await Windows.System.Launcher.LaunchFolderAsync(
                    await StorageFolder.GetFolderFromPathAsync(file.Path))
                : await Windows.System.Launcher.LaunchFileAsync(
                    await StorageFile.GetFileFromPathAsync(file.Path));
        }
        catch (Exception ex)
        {
            Logger.Error($"PillDashboard: launch failed for '{file.Path}'", ex);
            return false;
        }
    }

    // ── Shell thumbnails ─────────────────────────────────────────────────────

    /// <summary>
    /// Loads shell thumbnails for the staged files and rebinds the grid once at
    /// the end (x:Bind is OneTime, so the grid must be re-templated to pick up
    /// the freshly loaded thumbnails). Version-guarded like the drag-out cache:
    /// a slow load never paints stale items, and a superseded load skips the
    /// rebind (the newer batch owns it). Files without a shell thumbnail keep
    /// the Folder/Document glyph fallback.
    /// </summary>
    private async Task LoadThumbnailsAsync()
    {
        int version = _shelfVersion;
        var files = new List<StashedFile>(App.FileShelfStore.Items);
        bool loadedAny = false;

        foreach (var f in files)
        {
            if (version != _shelfVersion) return;
            if (f.Thumbnail != null) continue;
            if (!_thumbnailAttemptedPaths.Add(f.Path)) continue; // already known icon-less/unresolvable

            var thumbnail = await TryLoadThumbnailAsync(f);
            if (thumbnail != null)
            {
                f.Thumbnail = thumbnail;
                loadedAny = true;
            }
        }

        // Rebind so the OneTime x:Bind sees the thumbnails we just loaded —
        // only when something actually changed (the ItemsChanged refresh already
        // showed the glyph fallback for icon-less items).
        if (version == _shelfVersion && loadedAny)
            RefreshFileList();
    }

    private static async Task<BitmapImage?> TryLoadThumbnailAsync(StashedFile f)
    {
        try
        {
            // Same decode pattern as MediaWidgetViewModel.LoadThumbnailAsync:
            // read the stream inside SetSourceAsync, then dispose it.
            using var thumbnail = f.IsFolder
                ? await (await StorageFolder.GetFolderFromPathAsync(f.Path))
                    .GetThumbnailAsync(ThumbnailMode.SingleItem, ThumbnailSize)
                : await (await StorageFile.GetFileFromPathAsync(f.Path))
                    .GetThumbnailAsync(ThumbnailMode.SingleItem, ThumbnailSize);

            if (thumbnail == null) return null;

            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(thumbnail);
            return bitmap;
        }
        catch (Exception ex)
        {
            Logger.Error($"PillDashboard: thumbnail load failed for '{f.Path}'", ex);
            return null;
        }
    }

    private void OnShelfPanelPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        e.Handled = true;
    }

    private void OnShelfPanelTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        e.Handled = true;
    }
}