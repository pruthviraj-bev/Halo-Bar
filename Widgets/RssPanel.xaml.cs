using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using DynamicIsland.Controls;
using DynamicIsland.Helpers;
using DynamicIsland.Models;
using DynamicIsland.Services;

namespace DynamicIsland.Widgets;

/// <summary>
/// STEP 7 (V1.1): RSS Feed page — same-window overlay shell as Settings /
/// Focus Stats. Three-column workspace: feeds sidebar · article list · reader.
/// All state comes from RssStore/RssService (persistent); no hardcoded articles.
/// </summary>
public sealed partial class RssPanel : UserControl
{
    private List<RssFeed> _feeds = new();
    private List<RssArticle> _articles = new();

    private string _selectedFeedId = "all";     // "all" = combined view
    private string _filter = "all";             // all | unread | starred
    private string? _smartView;                 // null | today | readlater | recentlyread
    private bool _newestFirst = true;

    private List<RssArticle> _visibleList = new();
    private readonly Dictionary<string, Border> _preparedRows = new();
    private string _search = "";
    private int _selectedIndex = -1;
    private RssArticle? _selected;

    private bool _autoRefreshDone;

    private Storyboard? _spinnerStoryboard;

    /// <summary>Home button — return to the normal expanded dashboard.</summary>
    public event EventHandler? BackRequested;

    /// <summary>Close button — collapse the island back to the pill.</summary>
    public event EventHandler? CloseRequested;

    public RssPanel()
    {
        InitializeComponent();
        IsTabStop = true;
        KeyDown += RssPanel_KeyDown;

        // Virtualized article list: only the visible rows (and their thumbnails)
        // are built/measured, so opening a feed with hundreds of articles — and
        // animating the sidebar width — stay smooth.
        ArticleListHost.Layout = new StackLayout { Spacing = 6 };
        ArticleListHost.ElementPrepared += OnArticleElementPrepared;

        // STEP 7 revision (user): collapsible sidebar — restore persisted state.
        _sidebarCollapsed = AppSettings.RssSidebarCollapsed;
        ApplySidebarState();

        // STEP 7 revision (user): hovering a collapsed rail temporarily opens it.
        // Enter/Exit drive expand/collapse; a composition fade gives the smooth
        // feel (no width animation, which fights hit-testing). An open flyout
        // blocks auto-collapse so its anchor row survives. Collapse is deferred
        // and cancelled by any re-entry, which absorbs the PointerExited bubbled
        // when RenderSidebar rebuilds the row under the cursor.
        SidebarHost.PointerEntered += (_, _) =>
        {
            _railCollapseTimer?.Stop();
            if (_sidebarCollapsed && !_hoverOpen)
            {
                _hoverOpen = true;
                ApplySidebarState();
                RenderSidebar();
                FadeInContent();
            }
        };
        SidebarHost.PointerExited += (_, _) =>
        {
            if (_flyoutOpen || _sidebarRendering) return;
            // Ignore rebuild artifacts: clearing the hovered child fires a
            // bubbling PointerExited a few ms after RenderSidebar completes.
            if ((DateTime.Now - _railStableAt).TotalMilliseconds < 200) return;
            _railCollapseTimer?.Start();
        };
        try
        {
            _railCollapseTimer = DispatcherQueue.CreateTimer();
            _railCollapseTimer.IsRepeating = false;
            _railCollapseTimer.Interval = TimeSpan.FromMilliseconds(180);
            _railCollapseTimer.Tick += (_, _) =>
            {
                _railCollapseTimer.Stop();
                if (_flyoutOpen || _sidebarRendering || !_hoverOpen) return;
                CollapseRailAfterFade();
            };
        }
        catch (Exception ex)
        {
            Helpers.Logger.Info($"[RAIL] timer init failed: {ex.Message}");
        }

         Loaded += (_, _) => { _panelLoaded = true; };
        Unloaded += (_, _) =>
        {
            RssService.StoreChanged -= OnStoreChanged;
            RssService.RefreshingChanged -= OnRefreshingChanged;
        };
        RssService.StoreChanged += OnStoreChanged;
        RssService.RefreshingChanged += OnRefreshingChanged;

        // STEP 7 (user): background auto-refresh on a timer (interval from settings).
        _autoRefreshTimer.Tick += OnAutoRefreshTick;
        AppSettings.Changed += () => StartAutoRefresh();
        StartAutoRefresh();
    }

    private readonly DispatcherTimer _autoRefreshTimer = new();

    private void OnAutoRefreshTick(object? sender, object e) => _ = BackgroundRefresh();

    private async Task BackgroundRefresh()
    {
        if (_feeds.Count == 0 || RssService.IsRefreshing) return;
        try
        {
            // STEP 7 (user): only fetch — the resulting RssService.StoreChanged
            // triggers the (visibility-guarded) OnStoreChanged re-render, so we
            // never double-render or reset scroll here.
            await RssService.RefreshAllAsync(_feeds).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Helpers.Logger.Info($"[RSS] background refresh failed: {ex.Message}");
        }
    }

    private void StartAutoRefresh()
    {
        try
        {
            _autoRefreshTimer.Stop();
            if (!AppSettings.RssAutoRefreshEnabled || _feeds.Count == 0) return;
            int mins = Math.Clamp(AppSettings.RssAutoRefreshMinutes, 1, 1440);
            _autoRefreshTimer.Interval = TimeSpan.FromMinutes(mins);
            _autoRefreshTimer.Start();
        }
        catch (Exception ex)
        {
            Helpers.Logger.Info($"[RSS] auto-refresh timer init: {ex.Message}");
        }
    }

    // STEP 7 revision (user): sidebar collapse (110 ⇄ 44 rail, hover opens).
    private bool _sidebarCollapsed;
    private bool _panelLoaded;
    private Storyboard? _widthSb;
    private readonly HashSet<string> _collapsedFolders = new(StringComparer.OrdinalIgnoreCase);
    private bool _foldersDefaulted;

    /// <summary>Applies hover that respects the selected state (rows are plain Borders — no button chrome).</summary>
    private void AttachRowHover(Border row, Func<bool> isSelected)
    {
        var raised = Application.Current.Resources["Semantic.Surface.Raised05"] as Brush;
        var clip = Application.Current.Resources["Semantic.Surface.ClipItem"] as Brush;
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        row.PointerEntered += (_, _) => { if (!isSelected()) row.Background = raised; };
        row.PointerExited += (_, _) => { row.Background = isSelected() ? clip : transparent; };
    }

    /// <summary>Called by ExpandedDashboard when the page becomes visible.</summary>
    public void Open()
    {
        LoadData();

        // Default folders to collapsed on first open so the sidebar isn't
        // overwhelmingly long. User can expand any folder by tapping it.
        if (!_foldersDefaulted && _feeds.Count > 0)
        {
            _foldersDefaulted = true;
            foreach (var f in _feeds.Where(f => !string.IsNullOrWhiteSpace(f.Folder)))
                _collapsedFolders.Add(f.Folder!.Trim());
        }

        RenderAll(preserveSelection: true);
        Focus(FocusState.Programmatic);

        // Quiet first-open refresh so stored articles stay current (non-blocking).
        if (!_autoRefreshDone && _feeds.Count > 0)
        {
            _autoRefreshDone = true;
            _ = RefreshAllAsync();
        }
        StartAutoRefresh();
    }

    private void OnStoreChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            // STEP 7 (user): don't rebuild the UI while the page is hidden — the
            // refreshed data persists in the store and is loaded on Open().
            if (Visibility != Visibility.Visible) return;
            LoadData();
            RenderSidebar();
            RenderFilterPills();
            // While reading an article, refresh the reader only (never the list)
            // so a background refresh can't yank the article-list scroll position.
            if (_selected == null) RenderArticleList();
            else RenderReader(_selected);
            RenderPosition();
        });
    }

    private void OnRefreshingChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() => SetSpinner(RssService.IsRefreshing));
    }

    private void LoadData()
    {
        _feeds = RssStore.LoadFeeds();
        _articles = RssStore.LoadArticles();

        // Drop selection if its article/feed vanished.
        if (_selected != null)
        {
            var fresh = _articles.FirstOrDefault(a => a.Id == _selected.Id);
            if (fresh == null)
            {
                _selected = null;
                _selectedIndex = -1;
            }
            else
            {
                _selected = fresh;
            }
        }
    }

    // ── Halo scrollbar thumb hover (clipboard pattern) ─────────────────────

    private SolidColorBrush? _rssThumbRestBrush;
    private SolidColorBrush? _rssThumbActiveBrush;

    private void SetRssScrollThumbActive(object sender, bool active)
    {
        if (sender is not Microsoft.UI.Xaml.Controls.Primitives.Thumb thumb) return;
        try
        {
            if (active)
            {
                _rssThumbActiveBrush ??= Application.Current.Resources["AccentBrush"] as SolidColorBrush;
                if (_rssThumbActiveBrush != null) thumb.Background = _rssThumbActiveBrush;
            }
            else
            {
                _rssThumbRestBrush ??= Application.Current.Resources["Semantic.State.Muted"] as SolidColorBrush;
                if (_rssThumbRestBrush != null) thumb.Background = _rssThumbRestBrush;
            }
        }
        catch { }
    }

    private void RssScrollThumb_PointerEntered(object sender, PointerRoutedEventArgs e) => SetRssScrollThumbActive(sender, true);
    private void RssScrollThumb_PointerExited(object sender, PointerRoutedEventArgs e) => SetRssScrollThumbActive(sender, false);
    private void RssScrollThumb_PointerPressed(object sender, PointerRoutedEventArgs e) => SetRssScrollThumbActive(sender, true);
    private void RssScrollThumb_PointerReleased(object sender, PointerRoutedEventArgs e) => SetRssScrollThumbActive(sender, false);
    private void RssScrollThumb_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => SetRssScrollThumbActive(sender, false);

    private void SidebarToggle_Click(object sender, RoutedEventArgs e)
    {
        _sidebarCollapsed = !_sidebarCollapsed;
        _hoverOpen = false;
        AppSettings.SetRssSidebarCollapsed(_sidebarCollapsed);
        ApplySidebarState();
        RenderSidebar();
    }

    /// <summary>
    /// STEP 7 revision (user): 110 DIP list sidebar ⇄ 44 DIP icon rail.
    /// Hovering a collapsed rail temporarily opens it (_hoverOpen) without
    /// changing the persisted preference; an open flyout blocks auto-collapse.
    /// </summary>
    private bool _hoverOpen;
    private bool _flyoutOpen;
    private bool _sidebarRendering;
    // Set when RenderSidebar finishes; PointerExited events that arrive within a
    // short window are rebuild artifacts (clearing the hovered child fires a
    // bubbling PointerExited) and must be ignored.
    private DateTime _railStableAt = DateTime.MinValue;
    // Deferred collapse: a rebuild/re-entry can cancel a pending collapse.
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _railCollapseTimer;
    private bool RailActive => _sidebarCollapsed && !_hoverOpen;

    private void ApplySidebarState()
    {
        AnimateWidth(RailActive ? 44 : 110);
        SidebarTitle.Visibility = RailActive ? Visibility.Collapsed : Visibility.Visible;
        MarkAllText.Visibility = RailActive ? Visibility.Collapsed : Visibility.Visible;
        MarkAllReadButton.HorizontalContentAlignment = RailActive
            ? HorizontalAlignment.Center
            : HorizontalAlignment.Left;
        SidebarToggleIcon.Kind = RailActive ? AppIconKind.ChevronRight : AppIconKind.ChevronLeft;
        ToolTipService.SetToolTip(SidebarToggleButton,
            RailActive ? "Expand sidebar" : "Collapse sidebar");
    }

    /// <summary>Smoothly animates the rail width (44 ⇄ 110). The final value is
    /// always reached by the animation system (EnableDependentAnimation), so the
    /// layout ends correct even if a frame is dropped.</summary>
    private void AnimateWidth(double to)
    {
        double from = SidebarHost.ActualWidth > 0 ? SidebarHost.ActualWidth : to;
        if (Math.Abs(from - to) < 0.5) { _widthSb?.Stop(); SidebarHost.Width = to; return; }
        if (!_panelLoaded) { _widthSb?.Stop(); SidebarHost.Width = to; return; }
        try
        {
            _widthSb?.Stop();
            var sb = new Storyboard();
            var da = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = TimeSpan.FromMilliseconds(200),
                EnableDependentAnimation = true,
            };
            Storyboard.SetTarget(da, SidebarHost);
            Storyboard.SetTargetProperty(da, "Width");
            sb.Children.Add(da);
            _widthSb = sb;
            sb.Begin();
        }
        catch { SidebarHost.Width = to; }
    }

    /// <summary>
    /// <summary>
    /// Smoothly fades the feed list in after an expand (composition-based —
    /// layout properties are never animated, which would fight hit-testing).
    /// </summary>
    private void FadeInContent()
    {
        try
        {
            var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(FeedListHost);
            visual.Opacity = 0f;
            var comp = visual.Compositor;
            var fade = comp.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1f, 1f);
            fade.Duration = TimeSpan.FromMilliseconds(200);
            visual.StartAnimation("Opacity", fade);
        }
        catch { }
    }

    /// <summary>Collapses the open sidebar with a smooth, unified animation:
    /// the width shrinks (110→44) at the same time the full content fades out,
    /// then the rail icon content is swapped in. Re-entering during the collapse
    /// re-expands cleanly (the swap is guarded by the hover/flyout flags).</summary>
    private void CollapseRailAfterFade()
    {
        if (!_hoverOpen) return;
        _hoverOpen = false;
        ApplySidebarState();          // RailActive → width animates 110→44 now (in parallel)
        FadeOutContentThenRail();
    }

    private void FadeOutContentThenRail()
    {
        bool swapped = false;
        void Swap()
        {
            if (swapped) return;
            swapped = true;
            // Still meant to be collapsed & not re-hovered / no open flyout?
            if (_flyoutOpen || _hoverOpen || !_sidebarCollapsed) return;
            RenderSidebar();
            FadeInContent();
        }
        try
        {
            var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(FeedListHost);
            var comp = visual.Compositor;
            var fade = comp.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1f, 0f);
            fade.Duration = TimeSpan.FromMilliseconds(200);   // match width duration
            var batch = comp.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
            visual.StartAnimation("Opacity", fade);
            batch.End();
            batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(Swap);
        }
        catch { Swap(); }
        // Safety net: guarantee the rail comes back even if the batch event is missed.
        var t = DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromMilliseconds(450);
        t.IsRepeating = false;
        t.Tick += (_, _) => Swap();
        t.Start();
    }

    // ── Header ─────────────────────────────────────────────────────────────

    private void HomeButton_Click(object sender, RoutedEventArgs e)
        => BackRequested?.Invoke(this, EventArgs.Empty);

    private void CloseButton_Click(object sender, RoutedEventArgs e)
        => CloseRequested?.Invoke(this, EventArgs.Empty);

    // ── Sidebar ────────────────────────────────────────────────────────────

    private void AddFeed_Click(object sender, RoutedEventArgs e) => ShowAddFeedDialog();

    private void MarkAllRead_Click(object sender, RoutedEventArgs e)
    {
        // STEP 7 revision: respects the current context — feed AND smart view.
        bool changed = false;
        var now = DateTime.UtcNow;
        foreach (var a in _articles)
        {
            if (a.IsRead) continue;
            if (_selectedFeedId != "all" && a.FeedId != _selectedFeedId) continue;
            if (_smartView == "today" && a.PublishedAtUtc.ToLocalTime().Date != DateTime.Today) continue;
            if (_smartView == "readlater" && !a.ReadLater) continue;
            a.IsRead = true;
            a.ReadAtUtc = now;
            changed = true;
        }
        if (!changed) return;
        RssStore.SaveArticles(_articles);
        RenderAll(preserveSelection: true);
    }

    /// <summary>
    /// STEP 7 revision (user): feed LOGO as the sidebar marker (channel image or
    /// favicon) with the colored dot kept underneath as a load-failure fallback.
    /// </summary>
    private FrameworkElement BuildFeedMarker(RssFeed? feed, double size = 14)
    {
        var grid = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };

        var dot = new Border
        {
            Width = 9,
            Height = 9,
            CornerRadius = new CornerRadius(size / 2),
            Background = FeedColorBrush(feed),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        grid.Children.Add(dot);

        if (feed != null && !string.IsNullOrWhiteSpace(feed.LogoUrl))
        {
            try
            {
                var img = new Image
                {
                    Width = size,
                    Height = size,
                    Stretch = Stretch.UniformToFill,
                    Source = new BitmapImage(new Uri(feed.LogoUrl)),
                };
                img.ImageFailed += (_, _) => img.Visibility = Visibility.Collapsed;   // dot shows through
                var clipBorder = new Border
                {
                    Width = size,
                    Height = size,
                    CornerRadius = new CornerRadius(4),
                    Child = img,
                };
                grid.Children.Add(clipBorder);
            }
            catch { }
        }
        return grid;
    }

    private StackPanel? _cachedRailPanel;
    private StackPanel? _cachedFullPanel;
    private string? _railSig;
    private string? _fullSig;

    private void RenderSidebar()
    {
        _sidebarRendering = true;
        try
        {
            bool rail = RailActive;
            string sig = ComputeSidebarSig(rail);
            StackPanel panel;
            if (rail)
            {
                if (_cachedRailPanel != null && _railSig == sig) panel = _cachedRailPanel;
                else { panel = BuildSidebarPanel(true); _cachedRailPanel = panel; _railSig = sig; }
            }
            else
            {
                if (_cachedFullPanel != null && _fullSig == sig) panel = _cachedFullPanel;
                else { panel = BuildSidebarPanel(false); _cachedFullPanel = panel; _fullSig = sig; }
            }
            if (FeedListHost.Children.Count != 1 || FeedListHost.Children[0] != panel)
            {
                FeedListHost.Children.Clear();
                FeedListHost.Children.Add(panel);
            }
        }
        finally { _sidebarRendering = false; _railStableAt = DateTime.Now; }
    }

    /// <summary>Cheap signature of everything the sidebar renders, so we only
    /// rebuild (and re-layout) when something actually changed — toggling the
    /// hover open/close just swaps the cached rail/full panel.</summary>
    private string ComputeSidebarSig(bool rail)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(rail ? 'R' : 'F').Append('|').Append(_selectedFeedId).Append('|').Append(_smartView ?? "");
        foreach (var f in _collapsedFolders.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) sb.Append(f).Append(',');
        sb.Append('|');
        foreach (var feed in _feeds.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            sb.Append(feed.Id).Append(':').Append(feed.Name).Append(':').Append(feed.Folder ?? "")
              .Append(':').Append(feed.ColorHex ?? "").Append(':').Append(feed.LastError ?? "").Append(';');
        var today = DateTime.Today;
        sb.Append('|').Append(TotalUnread())
          .Append('|').Append(_articles.Count(a => a.PublishedAtUtc.ToLocalTime().Date == today))
          .Append('|').Append(_articles.Count(a => a.ReadLater))
          .Append('|').Append(_articles.Count(a => a.IsRead && a.ReadAtUtc != null));
        return sb.ToString();
    }

    private StackPanel BuildSidebarPanel(bool rail)
    {
        var panel = new StackPanel { Spacing = 3 };

        if (_feeds.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "No RSS feeds yet.\nUse + to add one.",
                FontSize = 10,
                Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
                Margin = new Thickness(2, 4, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });
            return panel;
        }

        var today = DateTime.Today;

        if (rail)
        {
            // STEP 7 revision (user): icon-only rail — smart views, All Feeds,
            // folder chevrons (▸/▾) revealing their feed icons.
            panel.Children.Add(BuildRailSmartRow("today", "Today", AppIconKind.CalendarToday));
            panel.Children.Add(BuildRailSmartRow("readlater", "Read later", AppIconKind.Bookmark));
            panel.Children.Add(BuildRailSmartRow("recentlyread", "Recently read", AppIconKind.Clock));
            panel.Children.Add(BuildRailRow("all", "All Feeds", AppIconKind.Feed, null));
            var railFolders = _feeds
                .Where(f => !string.IsNullOrWhiteSpace(f.Folder))
                .Select(f => f.Folder!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var folder in railFolders)
            {
                bool open = !_collapsedFolders.Contains(folder);
                panel.Children.Add(BuildRailFolderRow(folder, open));
                if (!open) continue;
                foreach (var feed in _feeds.Where(f => string.Equals((f.Folder ?? "").Trim(), folder, StringComparison.OrdinalIgnoreCase)))
                    panel.Children.Add(BuildRailRow(feed.Id, feed.Name, AppIconKind.None, feed));
            }
            foreach (var feed in _feeds.Where(f => string.IsNullOrWhiteSpace(f.Folder)))
                panel.Children.Add(BuildRailRow(feed.Id, feed.Name, AppIconKind.None, feed));
            return panel;
        }

        int todayCount = _articles.Count(a => a.PublishedAtUtc.ToLocalTime().Date == today);
        int readLaterCount = _articles.Count(a => a.ReadLater);
        int recentlyReadCount = _articles.Count(a => a.IsRead && a.ReadAtUtc != null);

        panel.Children.Add(BuildSmartRow("today", "Today", todayCount, AppIconKind.CalendarToday));
        panel.Children.Add(BuildSmartRow("readlater", "Read later", readLaterCount, AppIconKind.Bookmark));
        panel.Children.Add(BuildSmartRow("recentlyread", "Recently read", recentlyReadCount, AppIconKind.Clock));

        panel.Children.Add(new TextBlock
        {
            Text = "FEEDS",
            FontSize = 10,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            CharacterSpacing = 40,
            Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
            Margin = new Thickness(2, 8, 0, 2),
        });

        panel.Children.Add(BuildFeedRow("all", "All Feeds", TotalUnread(), AppIconKind.Feed, null, indent: false));

        // STEP 7 revision (user): folder grouping.
        var folders = _feeds
            .Where(f => !string.IsNullOrWhiteSpace(f.Folder))
            .Select(f => f.Folder!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var folder in folders)
        {
            var inFolder = _feeds
                .Where(f => string.Equals((f.Folder ?? "").Trim(), folder, StringComparison.OrdinalIgnoreCase))
                .ToList();
            int folderUnread = inFolder.Sum(f => UnreadFor(f.Id));
            bool open = !_collapsedFolders.Contains(folder);
            panel.Children.Add(BuildFolderHeaderRow(folder, inFolder.Count, folderUnread, open));
            if (!open) continue;
            foreach (var feed in inFolder)
                panel.Children.Add(BuildFeedRow(feed.Id, feed.Name, UnreadFor(feed.Id), AppIconKind.None, feed, indent: true));
        }

        foreach (var feed in _feeds.Where(f => string.IsNullOrWhiteSpace(f.Folder)))
            panel.Children.Add(BuildFeedRow(feed.Id, feed.Name, UnreadFor(feed.Id), AppIconKind.None, feed, indent: false));
        return panel;
    }

    /// <summary>STEP 7 revision (user): Today / Read later / Recently read smart rows.</summary>
    private Border BuildSmartRow(string viewKey, string label, int count, AppIconKind icon)
    {
        bool active = _smartView == viewKey;
        var row = new Border
        {
            Padding = new Thickness(8, 6, 6, 6),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = active
                ? (Brush)Application.Current.Resources["Semantic.Surface.ClipItem"]
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
        };

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconEl = new Controls.AppIcon
        {
            Kind = icon,
            Width = 14,
            Height = 14,
            Fill = (Brush)Application.Current.Resources[active ? "TextPrimaryBrush" : "TextSecondaryBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(iconEl, 0);
        grid.Children.Add(iconEl);

        var labelText = new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = (Brush)Application.Current.Resources[active ? "TextPrimaryBrush" : "TextSecondaryBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(labelText, 1);
        grid.Children.Add(labelText);

        var countText = new TextBlock
        {
            Text = count.ToString(),
            FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = count > 0
                ? (Brush)Application.Current.Resources["TextSecondaryBrush"]
                : (Brush)Application.Current.Resources["TextSecondaryBrush"],
            Opacity = count > 0 ? 1 : 0.55,
        };
        Grid.SetColumn(countText, 2);
        grid.Children.Add(countText);

        row.Child = grid;
        AttachRowHover(row, () => _smartView == viewKey);
        row.Tapped += (_, _) =>
        {
            _smartView = _smartView == viewKey ? null : viewKey;
            _selectedFeedId = "all";
            ClearSearch();
            CloseReaderView();
            ClearArticleSelection(keepReader: false);
            RenderSidebar();
            RenderFilterPills();
            RenderArticleList();
        };
        ToolTipService.SetToolTip(row, label);
        return row;
    }

    /// <summary>STEP 7 revision (user): rail smart-view row (icon only, tooltip).</summary>
    private Border BuildRailSmartRow(string viewKey, string label, AppIconKind icon)
    {
        bool active = _smartView == viewKey;
        var row = new Border
        {
            Width = 32,
            Height = 27,
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = active
                ? (Brush)Application.Current.Resources["Semantic.Surface.ClipItem"]
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        row.Child = new Controls.AppIcon
        {
            Kind = icon,
            Width = 14,
            Height = 14,
            Fill = (Brush)Application.Current.Resources[active ? "TextPrimaryBrush" : "TextSecondaryBrush"],
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        AttachRowHover(row, () => _smartView == viewKey);
        row.Tapped += (_, _) =>
        {
            _smartView = _smartView == viewKey ? null : viewKey;
            _selectedFeedId = "all";
            ClearSearch();
            CloseReaderView();
            ClearArticleSelection(keepReader: false);
            RenderSidebar();
            RenderFilterPills();
            RenderArticleList();
        };
        ToolTipService.SetToolTip(row, label);
        return row;
    }

    /// <summary>Collapsed-rail row: logo/icon only (no count), name in tooltip.</summary>
    private Border BuildRailRow(string id, string name, AppIconKind iconKind, RssFeed? feed)
    {
        bool selected = _selectedFeedId == id;
        var row = new Border
        {
            Width = 32,
            Height = 27,
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = selected
                ? (Brush)Application.Current.Resources["Semantic.Surface.ClipItem"]
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
        };

        FrameworkElement marker = iconKind != AppIconKind.None
            ? new Controls.AppIcon { Kind = iconKind, Width = 13, Height = 13, Fill = (Brush)Application.Current.Resources["TextSecondaryBrush"] }
            : BuildFeedMarker(feed, 14);
        marker.VerticalAlignment = VerticalAlignment.Center;
        marker.HorizontalAlignment = HorizontalAlignment.Left;
        marker.Margin = new Thickness(8, 0, 0, 0);
        row.Child = marker;
        AttachRowHover(row, () => _selectedFeedId == id);

        // STEP 7 (user): keyboard + screen-reader accessibility for rail rows.
        row.IsTabStop = true;
        row.UseSystemFocusVisuals = true;
        var railName = name;
        if (feed != null && !string.IsNullOrEmpty(feed.LastError)) railName += ". refresh failed";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, railName);
        row.Tapped += (_, _) => SelectFeed(id);
        row.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter || e.Key == Windows.System.VirtualKey.Space)
            {
                e.Handled = true;
                SelectFeed(id);
            }
        };
        ToolTipService.SetToolTip(row, name);
        return row;
    }

    /// <summary>STEP 7 revision (user): rail folder — ▸ closed / ▾ open, reveals feed icons.</summary>
    private Border BuildRailFolderRow(string folder, bool open)
    {
        var row = new Border
        {
            Width = 32,
            Height = 25,
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        row.Child = new Controls.AppIcon
        {
            Kind = open ? AppIconKind.ChevronDown : AppIconKind.ChevronRight,
            Width = 11,
            Height = 11,
            Fill = (Brush)Application.Current.Resources["TextSecondaryBrush"],
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
        };
        AttachRowHover(row, () => false);
        row.Tapped += (_, _) =>
        {
            if (!_collapsedFolders.Remove(folder)) _collapsedFolders.Add(folder);
            RenderSidebar();
        };
        ToolTipService.SetToolTip(row, folder);
        return row;
    }

    /// <summary>Collapsible folder header (▸ Name n) with a hover ⋯ menu.</summary>
    private Border BuildFolderHeaderRow(string folder, int feedCount, int unreadSum, bool open)
    {
        var header = new Border
        {
            Padding = new Thickness(6, 5, 4, 5),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
        };

        var grid = new Grid { ColumnSpacing = 5 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var chevron = new Controls.AppIcon
        {
            Kind = open ? AppIconKind.ChevronDown : AppIconKind.ChevronRight,
            Width = 10,
            Height = 10,
            Fill = (Brush)Application.Current.Resources["TextSecondaryBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(chevron, 0);
        grid.Children.Add(chevron);

        var name = new TextBlock
        {
            Text = folder.ToUpperInvariant(),
            FontSize = 10,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            CharacterSpacing = 40,
            Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);

        var moreBtn = CreateFeedMoreButton();
        // STEP 7 fix: same Tapped+Handled pattern as feed rows — a plain
        // PointerPressed never fires (ButtonBase class handler), and without
        // Handled here the header's Tapped collapses the folder and kills the
        // menu instantly.
        moreBtn.Tapped += (_, e) =>
        {
            e.Handled = true;
            ShowFolderMenu(folder, moreBtn);
        };
        var hostGrid = new Grid { ColumnSpacing = 4 };
        hostGrid.Children.Add(moreBtn);
        Grid.SetColumn(hostGrid, 2);
        grid.Children.Add(hostGrid);

        var count = new TextBlock
        {
            Text = unreadSum.ToString(),
            FontSize = 9,
            Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
            Opacity = unreadSum > 0 ? 1 : 0.55,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(count, 3);
        grid.Children.Add(count);

        header.Child = grid;
        header.Tapped += (_, _) =>
        {
            if (!_collapsedFolders.Remove(folder)) _collapsedFolders.Add(folder);
            RenderSidebar();
        };
        ToolTipService.SetToolTip(header, $"{folder} — {feedCount} feeds");
        return header;
    }

    private Border BuildFeedRow(string id, string name, int unread, AppIconKind iconKind, RssFeed? feed = null, bool indent = false)
    {
        bool selected = _selectedFeedId == id;
        var row = new Border
        {
            Padding = new Thickness(indent ? 14 : 8, 6, 4, 6),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = selected
                ? (Brush)Application.Current.Resources["Semantic.Surface.ClipItem"]
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Tag = id,
        };

        var grid = new Grid { ColumnSpacing = 7 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (iconKind != AppIconKind.None)
        {
            var icon = new Controls.AppIcon
            {
                Kind = iconKind,
                Width = 13,
                Height = 13,
                Fill = (Brush)Application.Current.Resources["TextSecondaryBrush"],
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);
        }
        else
        {
            var marker = BuildFeedMarker(feed, 14);
            Grid.SetColumn(marker, 0);
            grid.Children.Add(marker);
        }

        var namePanel = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        var nameText = new TextBlock
        {
            Text = name,
            FontSize = 11,
            Foreground = (Brush)Application.Current.Resources[selected
                ? "TextPrimaryBrush" : "TextSecondaryBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        namePanel.Children.Add(nameText);
        if (!string.IsNullOrEmpty(feed?.LastError))
        {
            namePanel.Children.Add(new TextBlock
            {
                Text = "⚠ refresh failed",
                FontSize = 9,
                Foreground = (Brush)Application.Current.Resources["WarningBrush"],
            });
        }
        Grid.SetColumn(namePanel, 1);
        grid.Children.Add(namePanel);

        // STEP 7 revision (user): ⋯ appears on hover → move / remove.
        // (Only for real feeds — the "All Feeds" row has no menu.)
        if (feed != null)
        {
            var moreBtn = CreateFeedMoreButton();
            // STEP 7 fix: open in Tapped + mark handled. This kills two bugs at
            // once: (a) ButtonBase swallows plain PointerPressed instance
            // handlers via its class handler, and (b) the row's own Tapped
            // rebuilds the sidebar, destroying the flyout mid-open.
            moreBtn.Tapped += (_, e) =>
            {
                e.Handled = true;
                ShowFeedMenu(feed, moreBtn);
            };
            Grid.SetColumn(moreBtn, 2);
            grid.Children.Add(moreBtn);
            row.PointerEntered += (_, _) => moreBtn.Opacity = 1;
            row.PointerExited += (_, _) => moreBtn.Opacity = 0;
        }

        var countText = new TextBlock
        {
            Text = unread.ToString(),
            FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (unread > 0)
        {
            countText.Foreground = selected
                ? (Brush)Application.Current.Resources["TextPrimaryBrush"]
                : (Brush)Application.Current.Resources["AccentBrush"];
            countText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        }
        else
        {
            countText.Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"];
            countText.Opacity = 0.55;   // subdued zero per spec
        }
        Grid.SetColumn(countText, 3);
        grid.Children.Add(countText);

        row.Child = grid;
        AttachRowHover(row, () => _selectedFeedId == id);

        // STEP 7 (user): keyboard + screen-reader accessibility for feed rows.
        row.IsTabStop = true;
        row.UseSystemFocusVisuals = true;
        var a11yName = name + (unread > 0 ? $". {unread} unread" : "");
        if (feed != null && !string.IsNullOrEmpty(feed.LastError)) a11yName += ". refresh failed";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, a11yName);

        void Activate()
        {
            SelectFeed(id);
            RenderSidebar();
            RenderFilterPills();
            RenderArticleList();
        }
        row.Tapped += (_, _) => Activate();
        row.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter || e.Key == Windows.System.VirtualKey.Space)
            {
                e.Handled = true;
                Activate();
            }
        };
        ToolTipService.SetToolTip(row, feed?.LastError ?? name);
        return row;
    }

    /// <summary>Hover-only ⋯ button used on feed rows.</summary>
    private Button CreateFeedMoreButton()
        => new()
        {
            Width = 18,
            Height = 18,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Opacity = 0,
            Content = new Controls.AppIcon
            {
                Kind = AppIconKind.More,
                Width = 11,
                Height = 11,
                Fill = (Brush)Application.Current.Resources["TextSecondaryBrush"],
            },
        };

    private void SelectFeed(string id)
    {
        _selectedFeedId = id;
        ClearSearch();
        CloseReaderView();
        ClearArticleSelection(keepReader: false);
    }

    // ── STEP 7 revision (user): feed row ⋯ menu — move / remove ────────────

    private void ShowFeedMenu(RssFeed feed, FrameworkElement anchor)
    {
        var menu = new MenuFlyout();
        var edit = new MenuFlyoutItem { Text = "Edit feed…" };
        edit.Click += (_, _) => ShowEditFeedDialog(feed);
        var move = new MenuFlyoutItem { Text = "Move to folder…" };
        move.Click += (_, _) => ShowMoveToFolderDialog(feed);
        var remove = new MenuFlyoutItem { Text = "Remove feed" };
        remove.Click += (_, _) => RemoveFeedWithConfirm(feed);
        menu.Items.Add(edit);
        menu.Items.Add(move);
        menu.Items.Add(remove);
        // STEP 7 revision (user): keep hover-expanded rail alive while open.
        _flyoutOpen = true;
        menu.Closed += (_, _) => _flyoutOpen = false;
        menu.ShowAt(anchor, new Windows.Foundation.Point(0, anchor.ActualHeight));
    }

    private void ShowFolderMenu(string folder, FrameworkElement anchor)
    {
        var menu = new MenuFlyout();
        var del = new MenuFlyoutItem { Text = "Delete folder" };
        del.Click += (_, _) => DeleteFolder(folder);
        menu.Items.Add(del);
        _flyoutOpen = true;
        menu.Closed += (_, _) => _flyoutOpen = false;
        menu.ShowAt(anchor, new Windows.Foundation.Point(0, anchor.ActualHeight));
    }

    /// <summary>Deleting a folder is non-destructive: its feeds move back to unfiled.</summary>
    private void DeleteFolder(string folder)
    {
        foreach (var f in _feeds.Where(f =>
                     string.Equals((f.Folder ?? "").Trim(), folder.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            f.Folder = null;
        }
        _collapsedFolders.Remove(folder);
        RssStore.SaveFeeds(_feeds);
        RenderSidebar();
    }

    private async void ShowMoveToFolderDialog(RssFeed feed)
    {
        if (XamlRoot == null) return;

        var combo = new ComboBox { MinWidth = 240, PlaceholderText = "Pick existing…" };
        combo.Items.Add("(No folder)");
        foreach (var name in _feeds
                     .Where(f => !string.IsNullOrWhiteSpace(f.Folder))
                     .Select(f => f.Folder!.Trim())
                     .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x))
            combo.Items.Add(name);

        var newBox = new TextBox { PlaceholderText = "…or type a new folder", MinWidth = 240 };

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(combo);
        panel.Children.Add(new TextBlock
        {
            Text = "New folder",
            FontSize = 11,
            Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
        });
        panel.Children.Add(newBox);

        var dialog = new ContentDialog
        {
            Title = $"Move '{feed.Name}'",
            Content = panel,
            PrimaryButtonText = "Move",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };

        App.WindowService.SetTextInputActive(true);
        App.Window.Activate();
        try
        {
            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary) return;
        }
        finally
        {
            App.WindowService.SetTextInputActive(false);
        }

        string? target;
        if (!string.IsNullOrWhiteSpace(newBox.Text)) target = newBox.Text.Trim();
        else if (combo.SelectedItem is string picked && picked != "(No folder)") target = picked;
        else return; // nothing chosen

        feed.Folder = string.Equals(target, "(No folder)", StringComparison.OrdinalIgnoreCase) ? null : target;
        RssStore.SaveFeeds(_feeds);
        RenderSidebar();
    }

    private async void RemoveFeedWithConfirm(RssFeed feed)
    {
        if (XamlRoot == null) return;

        int articleCount = _articles.Count(a => a.FeedId == feed.Id);
        var dialog = new ContentDialog
        {
            Title = $"Remove '{feed.Name}'?",
            Content = $"This removes the feed and its {articleCount} stored articles.",
            PrimaryButtonText = "Remove",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary) return;

        _feeds.Remove(feed);
        int removed = _articles.RemoveAll(a => a.FeedId == feed.Id);
        RssStore.SaveFeeds(_feeds);
        RssStore.SaveArticles(_articles);

        if (_selectedFeedId == feed.Id)
        {
            _selectedFeedId = "all";
            ClearArticleSelection(keepReader: false);
        }
        Logger.Info($"[FEED] removed '{feed.Name}' ({removed} articles).");
        RenderSidebar();
        RenderFilterPills();
        RenderArticleList();
        StartAutoRefresh();
    }

    private int UnreadFor(string feedId) => _articles.Count(a => !a.IsRead && a.FeedId == feedId);
    private int TotalUnread() => _articles.Count(a => !a.IsRead);

    // ── Filters / sort ─────────────────────────────────────────────────────

    private void Filter_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not string tag || tag == _filter) return;
        _filter = tag;
        ClearArticleSelection(keepReader: true);
        RenderFilterPills();
        RenderArticleList();

        // STEP 7 revision: if the open article isn't in the newly filtered
        // list, close the reader and show the list instead.
        if (_selected != null && _visibleList.All(a => a.Id != _selected.Id))
            CloseReaderView();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _search = (SearchBox.Text ?? "").Trim();
        RenderArticleList();
    }

    /// <summary>STEP 7 (user): clear the active search when the feed/smart scope changes.</summary>
    private void ClearSearch()
    {
        _search = "";
        if (SearchBox != null) SearchBox.Text = "";
    }

    private void RenderFilterPills()
    {
        foreach (var child in FindTaggedButtons(this).OfType<Button>())
        {
            bool active = child.Tag is string t && t == _filter;
            child.Background = active
                ? (Brush)Application.Current.Resources["AccentBrush"]
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            child.Foreground = active
                ? (Brush)Application.Current.Resources["TextPrimaryBrush"]
                : (Brush)Application.Current.Resources["TextSecondaryBrush"];
        }
    }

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

    private void SortToggle_Click(object sender, RoutedEventArgs e) => SortFlyout.ShowAt(SortButton);

    private void Sort_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleMenuFlyoutItem item) return;
        bool newest = item.Tag as string == "newest";
        if (_newestFirst == newest && newest) return;

        foreach (var mi in SortFlyout.Items.OfType<ToggleMenuFlyoutItem>())
            mi.IsChecked = mi == item;

        _newestFirst = newest;
        SortButton.Content = newest ? "Newest ▼" : "Oldest ▼";
        CloseReaderView();
        RenderArticleList();
    }

    // ── Article list ───────────────────────────────────────────────────────

    private List<RssArticle> ComputeVisible()
    {
        IEnumerable<RssArticle> q = _articles;

        if (_selectedFeedId != "all")
            q = q.Where(a => a.FeedId == _selectedFeedId);

        // STEP 7 revision (user): smart views override the feed scope.
        var today = DateTime.Today;
        switch (_smartView)
        {
            case "today":
                q = q.Where(a => a.PublishedAtUtc.ToLocalTime().Date == today);
                break;
            case "readlater":
                q = q.Where(a => a.ReadLater);
                break;
            case "recentlyread":
                q = q.Where(a => a.IsRead && a.ReadAtUtc != null);
                return q.OrderByDescending(a => a.ReadAtUtc).ToList();
        }

        q = _filter switch
        {
            "unread" => q.Where(a => !a.IsRead),
            "starred" => q.Where(a => a.IsStarred),
            _ => q,
        };

        if (!string.IsNullOrWhiteSpace(_search))
        {
            string term = _search;
            q = q.Where(a =>
                (a.Title != null && a.Title.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
                (SourceName(a.FeedId) != null && SourceName(a.FeedId).Contains(term, StringComparison.OrdinalIgnoreCase)));
        }

        return (_newestFirst
                ? q.OrderByDescending(a => a.PublishedAtUtc)
                : q.OrderBy(a => a.PublishedAtUtc))
            .ToList();
    }

    private void RenderArticleList()
    {
        _visibleList = ComputeVisible();

        if (_selectedIndex >= _visibleList.Count) _selectedIndex = -1;
        if (_selectedIndex >= 0 && _visibleList.Count > 0)
            _selected = _visibleList[_selectedIndex];

        double scrollRestore = ArticlesScroll.VerticalOffset;
        _preparedRows.Clear();

        bool noFeeds = _feeds.Count == 0;
        string note = noFeeds ? "No RSS feeds yet."
            : _smartView switch
            {
                "today" => "No articles published today.",
                "readlater" => "Nothing saved for later. Use the bookmark on an article.",
                "recentlyread" => "Nothing read yet.",
                _ => "",
            };
        if (note.Length == 0)
            note = _filter switch
            {
                "unread" => _articles.Any() ? "You're all caught up." : "No articles found.",
                "starred" => "No starred articles.",
                _ => "No articles found.",
            };
        ArticleEmptyNote.Text = note;
        if (!string.IsNullOrWhiteSpace(_search) && _visibleList.Count == 0)
            ArticleEmptyNote.Text = $"No articles match \"{_search}\".";
        ArticleEmptyNote.Visibility = _visibleList.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        ArticleListHost.ItemsSource = _visibleList;

        RenderPosition();   // keep "n of m" fresh when the visible set changes

        ArticlesScroll.UpdateLayout();
        ArticlesScroll.ChangeView(null, scrollRestore, null, disableAnimation: true);
    }

    /// <summary>Re-styles only the currently-visible rows (cheap) after a
    /// selection / read-state change — avoids rebuilding the whole list.</summary>
    private void RefreshSelectionVisuals()
    {
        foreach (var kv in _preparedRows)
        {
            var article = _visibleList.FirstOrDefault(a => a.Id == kv.Key);
            if (article != null) ConfigureArticleRow(kv.Value, article);
        }
    }

    private void OnArticleElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs e)
    {
        if (e.Element is not Border border || border.DataContext is not RssArticle article) return;
        border.Tag = article;
        _preparedRows[article.Id] = border;
        ConfigureArticleRow(border, article);
        border.Tapped -= OnArticleRowTapped;
        border.Tapped += OnArticleRowTapped;
    }

    private void OnArticleRowTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is Border b && b.Tag is RssArticle a) SelectArticle(a);
    }

    private void OnArticleRowKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is Border b && b.Tag is RssArticle a &&
            (e.Key == Windows.System.VirtualKey.Enter || e.Key == Windows.System.VirtualKey.Space))
        {
            e.Handled = true;
            SelectArticle(a);
        }
    }

    private void ConfigureArticleRow(Border border, RssArticle article)
    {
        bool isSelected = _selected != null && _selected.Id == article.Id;
        var feedName = SourceName(article.FeedId);

        // STEP 7 (user): keyboard + screen-reader accessibility for article rows.
        border.IsTabStop = true;
        border.UseSystemFocusVisuals = true;
        var a11yName = article.Title + (article.IsRead ? ". Read" : ". Unread");
        if (!string.IsNullOrEmpty(feedName)) a11yName += ". " + feedName;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(border, a11yName);
        border.KeyDown -= OnArticleRowKeyDown;
        border.KeyDown += OnArticleRowKeyDown;

        border.Padding = new Thickness(9, 8, 8, 8);
        border.CornerRadius = new CornerRadius(10);
        border.Background = (Brush)Application.Current.Resources["Semantic.Surface.CardTint"];
        border.BorderThickness = new Thickness(isSelected ? 1 : 0, isSelected ? 1 : 0, isSelected ? 1 : 0, isSelected ? 1 : 0);
        border.BorderBrush = (Brush)Application.Current.Resources["AccentBrush"];
        if (isSelected)
            border.Background = new SolidColorBrush(
                BlendWithAccent(((SolidColorBrush)Application.Current.Resources["Semantic.Surface.CardTint"]).Color, 26));

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Unread dot
        var dot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = (Brush)Application.Current.Resources["AccentBrush"],
            Opacity = article.IsRead ? 0 : 1,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 5, 0, 0),
        };
        Grid.SetColumn(dot, 0);
        grid.Children.Add(dot);

        // Title + sub line
        var textStack = new StackPanel { Spacing = 2 };
        textStack.Children.Add(new TextBlock
        {
            Text = article.Title,
            FontSize = 12,
            FontWeight = article.IsRead ? Microsoft.UI.Text.FontWeights.Normal : Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources[article.IsRead ? "TextSecondaryBrush" : "TextPrimaryBrush"],
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var metaGrid = new Grid { ColumnDefinitions = { }, ColumnSpacing = 8 };
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var feedText = new TextBlock
        {
            Text = feedName,
            FontSize = 10,
            Foreground = FeedColorBrush(_feeds.FirstOrDefault(f => f.Id == article.FeedId)),
        };
        var timeText = new TextBlock
        {
            Text = RelativeTime(article.PublishedAtUtc),
            FontSize = 10,
            Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        Grid.SetColumn(feedText, 0);
        Grid.SetColumn(timeText, 1);
        metaGrid.Children.Add(feedText);
        metaGrid.Children.Add(timeText);
        textStack.Children.Add(metaGrid);

        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);

        // Thumbnail
        var thumb = new Border
        {
            Width = 50,
            Height = 50,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(20, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (!string.IsNullOrWhiteSpace(article.ImageUrl))
        {
            try
            {
                // ImageBrush inside the rounded border → corners clip correctly.
                thumb.Background = new ImageBrush
                {
                    ImageSource = new BitmapImage(new Uri(article.ImageUrl)) { DecodePixelWidth = 100 },
                    Stretch = Stretch.UniformToFill,
                };
            }
            catch
            {
                thumb.Child = PlaceholderGlyph();
            }
        }
        else
        {
            thumb.Child = PlaceholderGlyph();
        }
        Grid.SetColumn(thumb, 2);
        grid.Children.Add(thumb);

        border.Child = grid;
    }

    private static Controls.AppIcon PlaceholderGlyph()
        => new()
        {
            Kind = AppIconKind.Document,
            Width = 16,
            Height = 16,
            Fill = (Brush)Application.Current.Resources["TextSecondaryBrush"],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

    // ── Selection / reader ─────────────────────────────────────────────────

    private void SelectArticle(RssArticle article)
    {
        _selected = article;
        _selectedIndex = _visibleList.FindIndex(a => a.Id == article.Id);

        if (!article.IsRead)
        {
            article.IsRead = true;
            article.ReadAtUtc = DateTime.UtcNow;   // STEP 7 revision: drives Recently read
            RssStore.SaveArticles(_articles);
            RenderSidebar();          // counts change
        }

        RefreshSelectionVisuals();    // re-style only the visible rows (no full rebuild)
        RenderPosition();             // keep "n of m" fresh
        OpenReaderView(article);      // STEP 7 revision (user): slide-in view page
    }

    /// <summary>STEP 7 revision (user): the reader replaces the list as a full
    /// content-area view page; sidebar stays. Back returns to the list.</summary>
    private void OpenReaderView(RssArticle article)
    {
        ArticleListView.Visibility = Visibility.Collapsed;
        ReaderView.Visibility = Visibility.Visible;
        RenderReader(article);

        // Slide-in: fade + 24px right-to-left glide.
        try
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var translate = new TranslateTransform { X = 24 };
            ReaderView.RenderTransform = translate;
            ReaderView.Opacity = 0;

            var fade = new DoubleAnimation { From = 0, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(180)), EnableDependentAnimation = true };
            var slide = new DoubleAnimation { From = 24, To = 0, Duration = new Duration(TimeSpan.FromMilliseconds(180)), EasingFunction = ease, EnableDependentAnimation = true };
            Storyboard.SetTarget(fade, ReaderView);
            Storyboard.SetTargetProperty(fade, "Opacity");
            Storyboard.SetTarget(slide, translate);
            Storyboard.SetTargetProperty(slide, "X");
            var sb = new Storyboard();
            sb.Children.Add(fade);
            sb.Children.Add(slide);
            sb.Begin();
        }
        catch { }
    }

    private void CloseReaderView()
    {
        if (ReaderView.Visibility != Visibility.Visible) return;
        ReaderView.Visibility = Visibility.Collapsed;
        ArticleListView.Visibility = Visibility.Visible;
        RenderReader(null);
        // STEP 7 (user): surface any data a background refresh fetched while the
        // reader was open (the list wasn't re-rendered during reading).
        RenderArticleList();
    }

    /// <summary>STEP 7 revision (user): reader back button — return to the article list.</summary>
    private void ReaderBack_Click(object sender, RoutedEventArgs e) => CloseReaderView();

    private void ClearArticleSelection(bool keepReader)
    {
        _selected = null;
        _selectedIndex = -1;
        if (!keepReader)
        {
            CloseReaderView();
            RenderReader(null);
        }
    }

    private void RenderReader(RssArticle? article)
    {
        ReaderEmptyNote.Text = article == null ? "Select an article to read it here." : "";
        ReaderEmptyNote.Visibility = article == null ? Visibility.Visible : Visibility.Collapsed;
        ReaderContentHost.Children.Clear();
        HeroBorder.Visibility = Visibility.Collapsed;
        ReaderCategoryChip.Visibility = Visibility.Collapsed;

        if (article == null)
        {
            ReaderTitle.Text = "";
            ReaderMeta.Text = "";
            ReaderSourceLabel.Text = "";
            PositionText.Text = "";
            PrevButton.IsEnabled = false;
            NextButton.IsEnabled = false;
            UpdateStarIcon(false);
            UpdateReadLaterIcon(false);
            // STEP 7 (user): reset the read-state button — UpdateReadStateIcon()
            // early-returns when _selected is null, so reset it explicitly here.
            ReadStateIcon.Fill = (Brush)Application.Current.Resources["TextSecondaryBrush"];
            ToolTipService.SetToolTip(ReadStateButton, "Mark as read");
            ReadStateButton.IsEnabled = false;
            return;
        }

        UpdateStarIcon(article.IsStarred);
        UpdateReadLaterIcon(article.ReadLater);
        UpdateReadStateIcon();
        ReadStateButton.IsEnabled = true;

        var feed = _feeds.FirstOrDefault(f => f.Id == article.FeedId);
        ReaderSourceLabel.Text = feed?.Name.ToUpperInvariant() ?? "";

        ReaderTitle.Text = article.Title;

        ReaderMeta.Inlines.Clear();
        var srcRun = new Microsoft.UI.Xaml.Documents.Run
        {
            Text = (feed?.Name ?? ""),
            Foreground = FeedColorBrush(feed),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        };
        ReaderMeta.Inlines.Add(srcRun);
        ReaderMeta.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
        {
            Text = $"   ·  {article.PublishedAtUtc.ToLocalTime().ToString("MMM d, yyyy")}  ·  {article.ReadingTimeMinutes} min read",
        });

        // Hero image (hidden when absent or failing to load).
        if (!string.IsNullOrWhiteSpace(article.ImageUrl))
        {
            try
            {
                HeroImageBrush.ImageSource = new BitmapImage(new Uri(article.ImageUrl));
                HeroBorder.Visibility = Visibility.Visible;
                HeroImageBrush.ImageFailed += (_, _) => HeroBorder.Visibility = Visibility.Collapsed;
            }
            catch
            {
                HeroBorder.Visibility = Visibility.Collapsed;
            }
        }

        // Content paragraphs.
        var paragraphs = RssService.HtmlToParagraphs(
            string.IsNullOrWhiteSpace(article.Content) ? article.Description : article.Content);
        if (paragraphs.Count == 0 && !string.IsNullOrWhiteSpace(article.Description))
            paragraphs.Add(article.Description);

        foreach (var p in paragraphs.Take(40))
        {
            ReaderContentHost.Children.Add(new TextBlock
            {
                Text = p,
                FontSize = 12,
                LineHeight = 18,
                Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"],
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.92,
            });
        }

        if (paragraphs.Count < 3 && !string.IsNullOrWhiteSpace(article.ArticleUrl))
        {
            var openFull = new HyperlinkButton
            {
                Content = "Open full article ↗",
                Padding = new Thickness(0),
                FontSize = 11,
            };
            openFull.Click += (_, _) => LaunchExternal(article.ArticleUrl);
            ReaderContentHost.Children.Add(openFull);
        }

        if (!string.IsNullOrWhiteSpace(article.Category))
        {
            ReaderCategoryText.Text = article.Category;
            ReaderCategoryChip.Visibility = Visibility.Visible;
        }

        RenderPosition();
    }

    private void RenderPosition()
    {
        int total = _visibleList.Count;
        PositionText.Text = _selected == null || total == 0
            ? ""
            : $"{_selectedIndex + 1} of {total}";
        PrevButton.IsEnabled = _selectedIndex > 0;
        NextButton.IsEnabled = _selectedIndex >= 0 && _selectedIndex < total - 1;
    }

    private void Prev_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedIndex > 0) SelectArticle(_visibleList[_selectedIndex - 1]);
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedIndex >= 0 && _selectedIndex < _visibleList.Count - 1)
            SelectArticle(_visibleList[_selectedIndex + 1]);
    }

    private void Star_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        _selected.IsStarred = !_selected.IsStarred;
        RssStore.SaveArticles(_articles);
        UpdateStarIcon(_selected.IsStarred);
        if (_filter == "starred") RenderArticleList();
    }

    private void UpdateStarIcon(bool starred)
    {
        StarIcon.Fill = starred
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 200, 90))
            : (Brush)Application.Current.Resources["TextSecondaryBrush"];
        ToolTipService.SetToolTip(StarButton, starred ? "Unstar" : "Star");
    }

    /// <summary>STEP 7 revision (user): read-later bookmark toggle in the reader.</summary>
    private void ReadLater_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        _selected.ReadLater = !_selected.ReadLater;
        RssStore.SaveArticles(_articles);
        UpdateReadLaterIcon(_selected.ReadLater);
        RenderSidebar();          // count changes
        if (_smartView == "readlater" && !_selected.ReadLater) RenderArticleList();
    }

    /// <summary>STEP 7 (user): toggle the read state so an article can be sent
    /// back to unread (one-way read was a gap).</summary>
    private void ToggleRead_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        _selected.IsRead = !_selected.IsRead;
        _selected.ReadAtUtc = _selected.IsRead ? DateTime.UtcNow : null;
        RssStore.SaveArticles(_articles);
        RenderSidebar();            // unread counts change
        RefreshSelectionVisuals();  // dot / title weight on the visible row
        RenderPosition();
        UpdateReadStateIcon();
    }

    private void UpdateReadStateIcon()
    {
        if (_selected == null) return;
        ReadStateIcon.Fill = _selected.IsRead
            ? (Brush)Application.Current.Resources["TextSecondaryBrush"]
            : (Brush)Application.Current.Resources["AccentBrush"];
        ToolTipService.SetToolTip(ReadStateButton, _selected.IsRead ? "Mark as unread" : "Mark as read");
    }

    private void UpdateReadLaterIcon(bool saved)
    {
        ReadLaterIcon.Fill = saved
            ? (Brush)Application.Current.Resources["AccentBrush"]
            : (Brush)Application.Current.Resources["TextSecondaryBrush"];
        ToolTipService.SetToolTip(ReadLaterButton, saved ? "Remove from read later" : "Read later");
    }

    private void Share_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null || string.IsNullOrWhiteSpace(_selected.ArticleUrl)) return;
        try
        {
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetText(_selected.ArticleUrl);
            Clipboard.SetContent(package);
            Clipboard.Flush();
        }
        catch { }
    }

    private async void OpenExternal_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null || string.IsNullOrWhiteSpace(_selected.ArticleUrl)) return;
        await LaunchExternal(_selected.ArticleUrl);
    }

    private static async Task LaunchExternal(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                await Windows.System.Launcher.LaunchUriAsync(uri);
        }
        catch { }
    }

    // ── Refresh / more ─────────────────────────────────────────────────────

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = RefreshAllAsync();

    private async Task RefreshAllAsync()
    {
        if (_feeds.Count == 0) return;
        SetSpinner(true);
        try
        {
            await RssService.RefreshAllAsync(_feeds).ConfigureAwait(true);
        }
        finally
        {
            SetSpinner(false);
        }
        LoadData();
        RenderAll(preserveSelection: true);
    }

    private void RetryFailed_Click(object sender, RoutedEventArgs e)
    {
        var failed = _feeds.Where(f => !string.IsNullOrEmpty(f.LastError)).ToList();
        if (failed.Count == 0) return;
        _ = RunRefresh(() => RssService.RefreshAllAsync(failed, _feeds));
    }

    private void MoreMenu_Click(object sender, RoutedEventArgs e)
    {
        SyncAutoRefreshUi();
        MoreFlyout.ShowAt((Button)sender);
    }

    private void SyncAutoRefreshUi()
    {
        AutoRefreshToggle.IsChecked = AppSettings.RssAutoRefreshEnabled;
        int mins = AppSettings.RssAutoRefreshMinutes;
        Interval15.IsChecked = mins == 15;
        Interval30.IsChecked = mins == 30;
        Interval60.IsChecked = mins == 60;
    }

    private void AutoRefreshToggle_Click(object sender, RoutedEventArgs e)
    {
        bool on = AutoRefreshToggle.IsChecked == true;
        AppSettings.SetRssAutoRefreshEnabled(on);
        StartAutoRefresh();
    }

    private void Interval_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as ToggleMenuFlyoutItem)?.Tag is not string tag) return;
        if (!int.TryParse(tag, out int mins)) return;
        AppSettings.SetRssAutoRefreshMinutes(mins);
        AppSettings.SetRssAutoRefreshEnabled(true);
        SyncAutoRefreshUi();
    }

    private async Task RunRefresh(Func<Task> pass)
    {
        SetSpinner(true);
        try { await pass().ConfigureAwait(true); } finally { SetSpinner(false); }
        LoadData();
        RenderAll(preserveSelection: true);
    }

    private void SetSpinner(bool on)
    {
        RefreshButton.IsEnabled = !on;
        if (on)
        {
            if (_spinnerStoryboard != null) return;
            var anim = new DoubleAnimation
            {
                From = 0,
                To = 360,
                Duration = new Duration(TimeSpan.FromMilliseconds(900)),
                RepeatBehavior = RepeatBehavior.Forever,
                EnableDependentAnimation = true,
            };
            Storyboard.SetTarget(anim, RefreshIconRotate);
            Storyboard.SetTargetProperty(anim, "Angle");
            _spinnerStoryboard = new Storyboard();
            _spinnerStoryboard.Children.Add(anim);
            _spinnerStoryboard.Begin();
        }
        else
        {
            _spinnerStoryboard?.Stop();
            _spinnerStoryboard = null;
        }
    }

    // ── Add feed dialog ────────────────────────────────────────────────────

    private async void ShowAddFeedDialog()
    {
        if (XamlRoot == null) return;

        var nameBox = new TextBox { PlaceholderText = "e.g. TechCrunch", MinWidth = 260 };
        var urlBox = new TextBox { PlaceholderText = "https://example.com/rss", MinWidth = 260 };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = "RSS / Atom URL",
            FontSize = 11,
            Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
        });
        panel.Children.Add(urlBox);
        panel.Children.Add(new TextBlock
        {
            Text = "Feed name",
            FontSize = 11,
            Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
        });
        panel.Children.Add(nameBox);
        // STEP 7 (user feedback): live duplicate-URL warning.
        var dupWarning = new TextBlock
        {
            Text = "This feed URL is already added.",
            FontSize = 10,
            Foreground = (Brush)Application.Current.Resources["WarningBrush"],
            Visibility = Visibility.Collapsed,
        };
        panel.Children.Add(dupWarning);
        urlBox.TextChanged += (_, _) =>
            dupWarning.Visibility = IsDuplicateUrl(urlBox.Text) ? Visibility.Visible : Visibility.Collapsed;

        // STEP 7 revision (user): optional folder assignment at add time.
        var folderBox = new TextBox { PlaceholderText = "e.g. TECH, Business (optional)", MinWidth = 260 };
        panel.Children.Add(new TextBlock
        {
            Text = "Folder",
            FontSize = 11,
            Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
        });
        panel.Children.Add(folderBox);

        var dialog = new ContentDialog
        {
            Title = "Add RSS Feed",
            Content = panel,
            PrimaryButtonText = "Add",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };
        dialog.IsPrimaryButtonEnabled = IsValidUrl(urlBox.Text);
        urlBox.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = IsValidUrl(urlBox.Text);

        // STEP 7 fix: the dock is WS_EX_NOACTIVATE, so its controls can never
        // take keyboard focus on click — lift it while the dialog is up
        // (same pattern as the focus-settings H/M/S inputs).
        App.WindowService.SetTextInputActive(true);
        App.Window.Activate();

        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        finally
        {
            App.WindowService.SetTextInputActive(false);
            this.Focus(FocusState.Programmatic);
        }
        if (result != ContentDialogResult.Primary) return;

        // STEP 7 (user feedback): reject duplicates — select the existing feed
        // and refresh it instead of adding a second entry.
        var existing = _feeds.FirstOrDefault(f => SameUrl(f.Url, urlBox.Text));
        if (existing != null)
        {
            _selectedFeedId = existing.Id;
            ClearArticleSelection(keepReader: false);
            RenderSidebar();
            RenderArticleList();
            RenderReader(null);
            if (!string.IsNullOrEmpty(existing.LastError))
                _ = RunRefresh(() => RssService.RefreshFeedAsync(_feeds, existing));
            return;
        }

        var feed = new RssFeed
        {
            Name = string.IsNullOrWhiteSpace(nameBox.Text) ? "Untitled feed" : nameBox.Text.Trim(),
            Url = urlBox.Text.Trim(),
            ColorHex = PaletteColorFor(_feeds.Count),
            Folder = string.IsNullOrWhiteSpace(folderBox.Text) ? null : folderBox.Text.Trim(),
        };
        _feeds.Add(feed);
        RssStore.SaveFeeds(_feeds);
        _selectedFeedId = feed.Id;
        RenderSidebar();
        RenderArticleList();
        StartAutoRefresh();   // first feed may have just appeared
        _ = RunRefresh(() => RssService.RefreshFeedAsync(_feeds, feed));
    }

    // ── Edit feed dialog (user): rename / folder / color, plus delete ───────

    private async void ShowEditFeedDialog(RssFeed feed)
    {
        if (XamlRoot == null) return;

        var nameBox = new TextBox { Text = feed.Name, PlaceholderText = "Feed name", MinWidth = 260 };
        var folderBox = new TextBox { Text = feed.Folder ?? "", PlaceholderText = "Folder (optional)", MinWidth = 260 };

        string chosen = string.IsNullOrWhiteSpace(feed.ColorHex) ? PaletteColorFor(0) : feed.ColorHex;
        double[] hues = { 210, 145, 35, 275, 0, 165, 315, 80 };
        var presets = new List<string>(hues.Select(h =>
        {
            var c = HslToColor(h, 0.60, 0.62);
            return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        }));
        if (!presets.Any(p => p.Equals(chosen, StringComparison.OrdinalIgnoreCase)))
            presets.Insert(0, chosen);

        var swatchRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var swatches = new List<(Border border, string hex)>();
        foreach (var hex in presets)
        {
            TryParseHexColor(hex, out var col);
            var border = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Background = new SolidColorBrush(col),
                BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(2),
            };
            border.Tapped += (_, _) =>
            {
                chosen = hex;
                foreach (var s in swatches)
                    s.border.BorderBrush = new SolidColorBrush(
                        s.hex.Equals(chosen, StringComparison.OrdinalIgnoreCase)
                            ? Windows.UI.Color.FromArgb(255, 255, 255, 255)
                            : Microsoft.UI.Colors.Transparent);
            };
            swatches.Add((border, hex));
            swatchRow.Children.Add(border);
        }
        foreach (var s in swatches)
            s.border.BorderBrush = new SolidColorBrush(
                s.hex.Equals(chosen, StringComparison.OrdinalIgnoreCase)
                    ? Windows.UI.Color.FromArgb(255, 255, 255, 255)
                    : Microsoft.UI.Colors.Transparent);

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(MakeLabel("Feed name"));
        panel.Children.Add(nameBox);
        panel.Children.Add(MakeLabel("Folder"));
        panel.Children.Add(folderBox);
        panel.Children.Add(MakeLabel("Color"));
        panel.Children.Add(swatchRow);

        var dialog = new ContentDialog
        {
            Title = "Edit feed",
            Content = panel,
            PrimaryButtonText = "Save",
            SecondaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };

        App.WindowService.SetTextInputActive(true);
        App.Window.Activate();
        ContentDialogResult result;
        try { result = await dialog.ShowAsync(); }
        finally { App.WindowService.SetTextInputActive(false); this.Focus(FocusState.Programmatic); }

        // Delete branch reuses the confirm dialog + removal logic.
        if (result == ContentDialogResult.Secondary) { RemoveFeedWithConfirm(feed); return; }
        if (result != ContentDialogResult.Primary) return;

        feed.Name = string.IsNullOrWhiteSpace(nameBox.Text) ? feed.Name : nameBox.Text.Trim();
        feed.Folder = string.IsNullOrWhiteSpace(folderBox.Text) ? null : folderBox.Text.Trim();
        feed.ColorHex = chosen;
        RssStore.SaveFeeds(_feeds);
        RenderSidebar();
        RenderArticleList();
    }

    private static TextBlock MakeLabel(string text) => new()
    {
        Text = text,
        FontSize = 11,
        Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
    };

    private static bool IsValidUrl(string s)
        => Uri.TryCreate(s?.Trim(), UriKind.Absolute, out var u)
           && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    /// <summary>STEP 7: trailing-slash/case-insensitive feed URL comparison.</summary>
    private static bool SameUrl(string a, string b)
        => string.Equals((a ?? "").Trim().TrimEnd('/'), (b ?? "").Trim().TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase);

    private bool IsDuplicateUrl(string url)
        => _feeds.Any(f => SameUrl(f.Url, url));

    // ── Mark all ───────────────────────────────────────────────────────────
    // (handler defined with sidebar section above)

    // ── Keyboard ───────────────────────────────────────────────────────────

    private void RssPanel_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Don't hijack keys while the user is typing in a field (e.g. Add-Feed dialog).
        try
        {
            if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement() is TextBox) return;
        }
        catch { }

        switch (e.Key)
        {
            case Windows.System.VirtualKey.Down when _visibleList.Count > 0:
                SelectArticle(_visibleList[Math.Min(_selectedIndex + 1, _visibleList.Count - 1)]);
                e.Handled = true;
                break;
            case Windows.System.VirtualKey.Up when _visibleList.Count > 0:
                SelectArticle(_visibleList[Math.Max(_selectedIndex - 1, 0)]);
                e.Handled = true;
                break;
            case Windows.System.VirtualKey.Right:
                Next_Click(this, e);
                e.Handled = true;
                break;
            case Windows.System.VirtualKey.Left:
                Prev_Click(this, e);
                e.Handled = true;
                break;
            case Windows.System.VirtualKey.R:
                _ = RefreshAllAsync();
                e.Handled = true;
                break;
            case Windows.System.VirtualKey.S:
                Star_Click(this, e);
                e.Handled = true;
                break;
        }
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    private void RenderAll(bool preserveSelection)
    {
        RenderSidebar();
        RenderFilterPills();
        RenderArticleList();
        RenderReader(preserveSelection ? _selected : null);
    }

    private string SourceName(string feedId)
        => _feeds.FirstOrDefault(f => f.Id == feedId)?.Name ?? "";

    private Brush FeedColorBrush(RssFeed? feed)
    {
        if (feed != null && TryParseHexColor(feed.ColorHex, out var c))
            return new SolidColorBrush(c);

        // Deterministic pleasant hue from the feed name.
        if (feed != null)
        {
            int hash = 0;
            foreach (char ch in feed.Name) hash = hash * 31 + ch;
            double[] hues = { 210, 145, 35, 275, 0, 165, 315, 80 };
            double hue = hues[Math.Abs(hash) % hues.Length];
            return new SolidColorBrush(HslToColor(hue, 0.60, 0.62));
        }
        return (Brush)Application.Current.Resources["AccentBrush"];
    }

    /// <summary>HSL (hue in degrees) → WinUI color.</summary>
    private static Windows.UI.Color HslToColor(double hue, double s, double l)
    {
        double h = (hue % 360 + 360) % 360 / 360;
        double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        double p = 2 * l - q;
        static double channel(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1 / 6.0) return p + (q - p) * 6 * t;
            if (t < 1 / 2.0) return q;
            if (t < 2 / 3.0) return p + (q - p) * (2 / 3.0 - t) * 6;
            return p;
        }
        return Windows.UI.Color.FromArgb(
            255,
            (byte)Math.Round(channel(p, q, h + 1 / 3.0) * 255),
            (byte)Math.Round(channel(p, q, h) * 255),
            (byte)Math.Round(channel(p, q, h - 1 / 3.0) * 255));
    }

    private static Windows.UI.Color BlendWithAccent(Windows.UI.Color baseColor, byte accentAlpha)
    {
        var accent = (SolidColorBrush)Application.Current.Resources["AccentBrush"];
        return Windows.UI.Color.FromArgb(
            (byte)Math.Max(baseColor.A, accentAlpha),
            (byte)((baseColor.R * 3 + accent.Color.R) / 4),
            (byte)((baseColor.G * 3 + accent.Color.G) / 4),
            (byte)((baseColor.B * 3 + accent.Color.B) / 4));
    }

    /// <summary>STEP 7: parses "#RRGGBB" / "#AARRGGBB". Returns false on anything else.</summary>
    private static bool TryParseHexColor(string? hex, out Windows.UI.Color color)
    {
        color = Windows.UI.Color.FromArgb(255, 255, 255, 255);
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var s = hex.Trim().TrimStart('#');
        try
        {
            if (s.Length == 6)
            {
                color = Windows.UI.Color.FromArgb(255,
                    Convert.ToByte(s[..2], 16), Convert.ToByte(s.Substring(2, 2), 16), Convert.ToByte(s.Substring(4, 2), 16));
                return true;
            }
            if (s.Length == 8)
            {
                color = Windows.UI.Color.FromArgb(
                    Convert.ToByte(s[..2], 16), Convert.ToByte(s.Substring(2, 2), 16),
                    Convert.ToByte(s.Substring(4, 2), 16), Convert.ToByte(s.Substring(6, 2), 16));
                return true;
            }
        }
        catch { }
        return false;
    }

    private static string RelativeTime(DateTime utc)
    {
        var local = utc.ToLocalTime();
        var delta = DateTime.Now - local;
        if (delta.TotalMinutes < 1) return "now";
        if (delta.TotalMinutes < 60) return $"{(int)delta.TotalMinutes}m ago";
        if (delta.TotalHours < 24) return $"{(int)delta.TotalHours}h ago";
        if (delta.TotalDays < 2) return "Yesterday";
        if (delta.TotalDays < 7) return $"{(int)delta.TotalDays}d ago";
        return local.ToString("MMM d");
    }

    /// <summary>Deterministic accent-ish tint for new feeds, as "#RRGGBB".</summary>
    private static string PaletteColorFor(int index)
    {
        double[] hues = { 210, 145, 35, 275, 0, 165, 315, 80 };
        var c = HslToColor(hues[index % hues.Length], 0.60, 0.62);
        return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    }
}


