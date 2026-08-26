using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using DynamicIsland.Helpers;

namespace DynamicIsland.Services;

/// <summary>
/// Manages window sizing, positioning, and taskbar-docking behavior.
///
/// Design contract:
///  - Window is permanently docked at the start of the taskbar's free zone —
///    its X and width come from CompactLayoutController (<see cref="HaloX"/> and
///    <see cref="HaloWidth"/>), never from a screen-relative offset. The pill
///    always stays right of the reserved cluster (Start/Search) and left of the tray.
///  - No drag, no free positioning, no inertia.
///  - Z-order is actively maintained by a lightweight guard timer so the
///    widget always stays visually above the taskbar regardless of shell focus.
///  - WS_EX_TOOLWINDOW ensures the widget never appears in Alt+Tab or the taskbar.
/// </summary>
public class WindowService
{
    private readonly Window _window;
    private readonly AppWindow _appWindow;
    private readonly IntPtr _hwnd;

    // Sole authority for compact geometry. WindowService only consumes its
    // CurrentWidth and animates on WidthChanged — it never computes compact width.
    private readonly CompactLayoutController _compactLayout;

    // Last profile applied via SetProfile. Used to keep width adaptation from
    // touching the window while the expanded dashboard is showing.
    private WindowProfile _currentProfile = WindowProfile.Collapsed;

    private double _cachedScale = 1.0;
    private DisplayArea? _cachedDisplayArea;

    // X is owned by CompactLayoutController (HaloX); the window is never
    // positioned from a screen-relative constant.

    // Actual taskbar dock edge, read from APPBARDATA.uEdge (see
    // ComputeTaskbarHeightDips). Bottom is the Win11 default.
    // Volatile: also read by the dedicated auto-hide slide thread.
    private volatile TaskbarEdge _taskbarEdge = TaskbarEdge.Bottom;

    // Actual taskbar thickness (DIPs) measured ALONG the window's strip axis:
    // bottom/top → the rect height (horizontal strip), left/right → the rect
    // width (a vertical taskbar's rect spans the full screen height). Detected
    // from DisplayArea on init.
    private int _taskbarHeightDips = 48;

    // Auto-hide state (ABM_GETSTATE & ABS_AUTOHIDE). Distinguishes an
    // expectedly-hidden taskbar from one that is genuinely gone (Explorer down /
    // restarting): auto-hide → hold normal geometry; unavailable → freeze.
    // Volatile: also written by the dedicated auto-hide slide thread.
    private volatile bool _taskbarAutoHide;

    // Last FULL-SIZE taskbar thickness (DIPs) measured from ABM_GETTASKBARPOS,
    // held while auto-hide collapses the taskbar to a sliver so the pill keeps
    // its docked thickness instead of shrinking toward the minimum. Seeded with
    // the existing 48-DIP default and replaced by the first full-size
    // measurement — never a substitute for a real measurement when one exists.
    private int _lastVisibleTaskbarHeightDips = 48;

    // Last resolved profile target; SetProfile dedupes against this so state changes
    // that keep the same enum (e.g. media toggling while Collapsed) still re-apply.
    private (int Width, int Height)? _lastProfileTarget;

    // Optional width override for the collapsed pill, supplied by PillDashboard
    // (sum of visible card widths). When set, ResolveProfileSize caps the compact
    // width to this value but never exceeds the CompactLayoutController's width.
    private double? _overrideCollapsedWidth;

    /// <summary>
    /// Sets the collapsed pill width override on the fly, or null to restore the
    /// adaptive CompactLayoutController width. Must be called on the UI thread.
    /// </summary>
    public void SetOverrideCollapsedWidth(double? width)
        => _overrideCollapsedWidth = width;

    // Fixed-duration tween for smooth size animation. Position is NOT animated:
    // X is stateless, derived from CompactLayoutController.HaloX on every frame
    // via GetAnchoredPosition(), so no animation can ever restore a stale X.
    // The previous spring simulation settled nondeterministically (0.9–2.4 s,
    // 64–242 frames) and could stall for seconds when the deduped rect stopped
    // invalidating the compositor — replaced by a deterministic cubic ease-out
    // driven by composition frames. Pass 35 (final V1 motion): expand 260 → 280 ms,
    // collapse 220 → 230 ms, and the fresh-segment curve becomes the simple
    // native Windows easeOutCubic 1-(1-t)³ (replacing Pass 33's aggressive
    // cubic-bezier(0.16, 1.0, 0.3, 1.0), which read as mechanical). Retarget
    // segments keep the generalized cubic seeded with the interrupted
    // velocity, so Pass 9 velocity-aware reversal continuity is preserved.
    // HALO_P26_EXPAND_MS / HALO_P26_COLLAPSE_MS override the durations for A/B
    // testing without a rebuild.
    private double _currentWidthDip;
    private double _currentHeightDip;
    private double _animFromWidth, _animFromHeight;
    private double _animTargetWidth, _animTargetHeight;
    private long _animStartMs;
    // PASS 19 (flyout): native Windows flyout timing — open ~240 ms, close
    // ~190 ms (pass targets 180-240 / 140-200; set near the top of the range
    // so the settle reads as deliberate rather than rushed). Combined with the
    // easeOutCubic curve (quick response, gentle settle, zero overshoot) the
    // dashboard reads as one restrained popup surface arriving from the pill.
    private const double DefaultExpandAnimMs = 240;
    private const double DefaultCollapseAnimMs = 190;
    private static readonly double ExpandAnimMs = ParseDurationMs("HALO_P26_EXPAND_MS", DefaultExpandAnimMs);
    private static readonly double CollapseAnimMs = ParseDurationMs("HALO_P26_COLLAPSE_MS", DefaultCollapseAnimMs);

    private bool _isAnimating = false;
    private readonly System.Diagnostics.Stopwatch _stopwatch = new();

    private DispatcherQueueTimer? _zOrderTimer;
    private DispatcherQueueTimer? _dragRouteTimer;
    // Step 4: tick counter gating the display-change probe on the z-order guard
    // (~900 ms cadence — cheap safety net for topology changes that don't move
    // the window; AppWindow.Changed catches DPI changes immediately).
    private int _displayProbeTick;

    // Step 4.1 diagnostic: consecutive deferrals without an apply (a stuck
    // deferral means a detected change never gets applied — the exact failure
    // mode this step exists to find).
    private int _deferralStallCount;

    private WinEventDelegate? _winEventDelegate;
    private IntPtr _hWinEventHook = IntPtr.Zero;

    // Keeps the managed callback referenced so the GC never collects it while hooked.
    private LowLevelMouseProc? _mouseHookDelegate;
    private IntPtr _mouseHook = IntPtr.Zero;
    private Microsoft.UI.Dispatching.DispatcherQueue? _dispatcherQueue;

    // PASS 47 (GOAL 2): the native OLE drop target that routes Explorer file
    // drags into the File Shelf (the XAML AllowDrop pipeline does not deliver
    // them on this bridge-hosted, region-clipped window). Held here so the CCW
    // stays alive for the lifetime of the window.
    private Helpers.OleDropTarget? _oleDropTarget;

    // PASS 53: dedicated invisible drop-target overlay (see PillDropOverlay).
    // Covers the live SetWindowRgn shape BELOW the main HWND so Explorer drags
    // resolve to a non-alpha-0 window at the pill and reach the OLE target.
    private PillDropOverlay? _dropOverlay;

    /// <summary>Fires (on the UI thread) when a mouse-button press lands outside the dock window.</summary>
    public event EventHandler? MouseClickedOutside;

    public event EventHandler<bool>? FullscreenStateChanged;
    private bool _lastFullscreenActive = false;
    private volatile bool _isHiddenForFullscreen = false;

    // Fullscreen signal debounce. Taskbar/Explorer churn can flap
    // IsFullscreenModeActive() for a few frames; acting on every flap causes a
    // visible hide/show blink. A candidate state must persist for
    // FullscreenConfirmMs before the window actually hides or shows.
    private bool? _pendingFullscreen;
    private double _pendingFullscreenSinceMs;
    private readonly System.Diagnostics.Stopwatch _fsClock = new();
    private static readonly long FullscreenConfirmMs = 200;

    // Auto-hide visual sync (Step 3.1 + follow-up). The taskbar's ACTUAL
    // on-screen rect (GetWindowRect — a safe cached read, unlike SHAppBarMessage,
    // so it can never reproduce the UI-thread hang) is sampled on a 16 ms
    // cadence from a DEDICATED background thread, and Halo's window is
    // translated in lockstep, giving the SAME slide the taskbar performs: up
    // from below on reveal, down out of view on hide. No debounce needed — the
    // pill mirrors the taskbar's position in real time.
    //
    // A dedicated thread (not a DispatcherQueueTimer) is used so the slide is
    // immune to UI-thread stalls (pre-existing 150 ms service timers, per-move
    // window processing) — the DispatcherQueueTimer version lagged the taskbar
    // by ~100-150 ms because the 16 ms tick starved while the dispatcher was
    // busy. GetWindowRect/SetWindowPos are safe from any thread; AppWindow
    // Show/Hide and the drop-overlay sync are marshaled to the dispatcher.
    // All state shared across the two threads below is volatile.
    private Thread? _slideThread;
    private volatile bool _slideThreadRunning;
    private IntPtr _taskbarHwnd;
    private volatile int _observedTaskbarFullPx;
    private volatile int _slideOffsetPx;              // currently applied window offset
    private volatile bool _overlayHiddenForSlide;     // drop overlay stashed while sliding
    private readonly System.Diagnostics.Stopwatch _slideClock = new();
    private static readonly TimeSpan SlideTick = TimeSpan.FromMilliseconds(16);
    private static readonly int SlideMaxDeltaPerTick = 8; // px, smooths catch-up jumps
    private const int SlideHiddenThresholdPx = 4;         // within 4 px of full → hide
    private const int SlideRevealStartThicknessPx = 8;    // tray past the sliver → it is sliding out
    

    // Display-geometry snapshots consumed by the slide thread. Kept as volatile
    // ints so the thread never reads the struct DisplayArea or the scale across
    // threads; refreshed on init and on DPI/display change.
    private volatile int _slideScreenLeftPx;
    private volatile int _slideScreenTopPx;
    private volatile int _slideScreenRightPx;
    private volatile int _slideScreenBottomPx;
    private volatile int _slideFullPxSnapshot;

    // Base anchor (physical px) the slide returns to at off=0 — the envelope's
    // FixedInit position. Set by InitializeWindow, read by the slide thread.
    private volatile int _slideBaseLeftPx;
    private volatile int _slideBaseTopPx;

    // Set false at each reveal; set true once the UI thread re-asserts topmost
    // with the pill at rest. Written by the slide thread, read by the same.
    private volatile bool _topmostReasserted;

    // The window is currently hidden from the desktop — either because a
    // fullscreen app took over or because the auto-hidden taskbar tucked away.
    // Both reasons must clear before Show() is issued again.
    // Volatile: owned by the dispatcher (fullscreen/animations) but also read
    // and written by the auto-hide slide thread.
    private volatile bool _isHiddenCurrently;

    // Last geometry handed to the OS — used to log only real moves, keeping the
    // [MOVE] instrumentation quiet while unchanged frames are re-applied.
    private RectInt32 _lastApplied;

    // Step 4.1: the intended fixed envelope (DIP geometry × live scale) written
    // ONLY by InitializeWindow / ExecuteDisplayRefresh. The slide thread and the
    // at-rest re-anchor update _lastApplied from live GetWindowRect reads, so a
    // WinUI-resized HWND could otherwise "adopt" the corrupted size into the
    // drift comparison; this immutable target is the source of truth instead.
    private RectInt32 _intendedEnvelope;

    // Step 4 (DPI/display-change) coordination. Set when a real display change
    // is detected (DisplayArea bounds/scale diff via the cheap probe, or the
    // AppWindow_Changed scale/DisplayArea diff) while a size animation or the
    // auto-hide slide is mid-flight; the refresh then runs at the next quiescent
    // point (animation settle or slide at-rest) so the envelope resize never
    // fights the tween or the slide thread and the settled frame always uses the
    // current DPI.
    // Written on the UI thread, read by the slide thread (at-rest hook).
    private volatile bool _refreshPending;
    // Re-entrancy guard for the detection → refresh funnel: a burst of events
    // from one OS display change coalesces into a single refresh.
    private bool _refreshInProgress;
    // True once the window closes — suppresses any late deferred refresh.
    private bool _closed;

    // Pass 13 diagnostic: HALO_P13_YOFFSET (DIPs) × scale = physical pixels
    // added to the final Y inside ApplyGeometry only. The whole existing motion
    // (initialize, every animation frame, settle) is displaced consistently
    // because ApplyGeometry is the single geometry funnel. 0 by default.
    private int _p13OffsetPx;

    // ── P/Invoke ───────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uCallbackMessage;
        public int uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    [DllImport("shell32.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern IntPtr SHAppBarMessage(int dwMessage, ref APPBARDATA pData);

    private const int ABM_GETTASKBARPOS = 5;

    // Appbar edge values (shellapi.h). NOT the same ordering as TaskbarEdge:
    // ABE_LEFT=0, ABE_TOP=1, ABE_RIGHT=2, ABE_BOTTOM=3.
    private const int ABE_LEFT = 0;
    private const int ABE_TOP = 1;
    private const int ABE_RIGHT = 2;
    private const int ABE_BOTTOM = 3;

    // Appbar state queries. ABM_GETSTATE returns 0 for a normal visible
    // taskbar, ABS_AUTOHIDE (0x1) when auto-hide is on, and 0 when Explorer is
    // not running — so auto-hide is detected by the flag while availability is
    // determined by the ABM_GETTASKBARPOS rect.
    private const int ABM_GETSTATE = 4;
    private const long ABS_AUTOHIDE = 0x00000001;
    private const long ABS_ALWAYSONTOP = 0x00000002;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern bool GetLayeredWindowAttributes(IntPtr hwnd, out int crKey, out byte bAlpha, out uint dwFlags);

    // PASS 38 (GOAL 1) forensics: DWMWA_EXTENDED_FRAME_BOUNDS is the window
    // rect WITHOUT the DWM drop shadow (documented: GetWindowRect includes the
    // shadow on Vista+). extFrame != windowRect → a shadow/frame is present.
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const uint LWA_ALPHA = 0x00000002;
    private const uint LWA_COLORKEY = 0x00000001;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWinEventHook(
        uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    // Attach-thread trick: Windows denies SetForegroundWindow from a background
    // process; attaching our input queue to the current foreground thread's
    // makes the call succeed reliably (standard dock/launcher pattern).
    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    // ── PASS 40 (GOAL 1/4): HWND attribution + process window census ──────
    // GetWindowLongPtr covers GWL_STYLE/GWL_EXSTYLE/GWL_HWNDPARENT with the
    // 64-bit-safe width; EnumWindows + GetWindowThreadProcessId enumerate every
    // top-level window of this process so a rogue second HWND (backdrop host,
    // XAML island helper, stale popup, duplicate MainWindow) is ruled out as
    // the rectangle's painter.
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT pt);

    [DllImport("user32.dll")]
    private static extern IntPtr ChildWindowFromPoint(IntPtr hWnd, POINT pt);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT pt);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int X, int Y);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    // PASS 42: the desktop bridge test hides the Microsoft.UI.Content.
    // DesktopChildSiteBridge child window (SW_HIDE) — nothing is destroyed, the
    // main HWND stays alive; only the compositor surface hosting the XAML
    // island stops presenting.
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private const int SW_SHOWNOACTIVATE = 4; // PASS 44: restore without stealing focus

    // PASS 53: the PillDropOverlay is a raw RegisterClassW + CreateWindowExW
    // window (not a WinUI island) so it exists on the true top-level HWND
    // layer with a native hit-test OLE can see.
    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassW(ref WNDCLASSW lpWndClass);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(int dwExStyle, string lpClassName, string lpWindowName,
        int dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT pt);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSW
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    // PASS 43: force a compositor/window redraw WITHOUT changing geometry —
    // InvalidateRect + RedrawWindow + DwmFlush re-present the window surface so
    // the binary tests measure the real post-intervention desktop pixels.
    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, bool bErase);

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    private const uint RDW_INVALIDATE = 0x0001;
    private const uint RDW_UPDATENOW = 0x0100;
    private const uint RDW_ALLCHILDREN = 0x0080;

    private const int GWL_HWNDPARENT = -8;
    private const uint GA_ROOT = 2;
    private const uint GA_ROOTOWNER = 3;
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("shcore.dll", SetLastError = true)]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    private const int MDT_EFFECTIVE_DPI = 0;

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    // PASS 39 (GOAL 1): the real applied region is read back from the OS via
    // GetWindowRgn — the live truth for what is visible + hit-testable.
    [DllImport("user32.dll")]
    private static extern int GetWindowRgn(IntPtr hWnd, IntPtr hRgn);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);

    [DllImport("user32.dll")]
    private static extern bool SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

    [DllImport("gdi32.dll")]
    private static extern bool GetRgnBox(IntPtr rgn, out RECT rect);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PtInRegion(IntPtr hrgn, int x, int y);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    private const uint GW_HWNDPREV = 3;

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    // ── Constants ──────────────────────────────────────────────────────────

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOMOVE   = 0x0002;
    private const uint SWP_NOSIZE   = 0x0001;
    private const uint SWP_NOZORDER = 0x0004; // Keep current z-order
    private const uint SWP_NOACTIVATE = 0x0010; // Don't steal focus when repositioning
    private const uint SWP_FRAMECHANGED = 0x0020; // Recalculate the NC frame/shadow after style changes

    private const int GWL_STYLE         = -16;
    private const int GWL_EXSTYLE       = -20;
    private const int WS_EX_TOOLWINDOW  = 0x00000080; // Hides from Alt+Tab & taskbar button
    private const int WS_EX_NOACTIVATE  = 0x08000000; // Prevents focus steal on click
    private const int WS_EX_LAYERED     = 0x00080000; // No DWM shadow; per-pixel alpha
    private const int WS_EX_TRANSPARENT = 0x00000020; // Mouse events pass to windows below (WS_EX_LAYERED windows)
    private const int WS_EX_TOPMOST     = 0x00000008; // PASS 53: overlay lives in the topmost band

    // PASS 39 (GOAL 1) style-bit decoding for the [P39-SURFACE] dump.
    private const int WS_POPUP      = unchecked((int)0x80000000);
    private const int WS_CHILD      = unchecked((int)0x40000000);
    private const int WS_CAPTION    = 0x00C00000; // WS_BORDER | WS_DLGFRAME
    private const int WS_THICKFRAME = 0x00040000;
    private const int WS_BORDER     = 0x00800000;
    private const int WS_DLGFRAME   = 0x00400000;
    // GetWindowRgn return values.
    private const int RGN_ERROR         = 0;
    private const int RGN_NULLREGION    = 1;
    private const int RGN_SIMPLEREGION  = 2;
    private const int RGN_COMPLEXREGION = 3;

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_COLOR_NONE   = -2;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;

    // Low-level mouse hook: detect clicks landing outside the dock.
    private const int WH_MOUSE_LL   = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;

    // PASS 53 drop-target overlay window.
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int MA_NOACTIVATE    = 3;
    private const int WM_ERASEBKGND    = 0x0014;
    private const double DropOverlayRegionRadiusDip = 24; // pill radius — matches HaloGeometry.PillRadiusDip (pill not redesigned)
    private const string DropOverlayClass = "DynowinDropOverlay";

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;
    private const int QUNS_PRESENTATION_MODE = 4;

    // Suppress DWM drop shadow
    private const int DWMWA_NCRENDERING_POLICY = 2;
    private const int DWMNCRP_DISABLED = 1;
    // PASS 46 (GOAL 1): DONOTROUND is the PRODUCTION corner preference. The
    // visible rounding is owned by SetWindowRgn (CreateRoundRectRgn with the
    // region radius — 16 for the dashboard, 24 for the pill, per
    // HaloGeometry) — DWMWCP_ROUND made DWM additionally draw its own
    // rounded-corner fringe AROUND the region shape (the dark edge P45 proved
    // follows the region, is content-independent, and has no envelope seam).
    private const int DWMWCP_DONOTROUND = 1;

    // ── Constructor ────────────────────────────────────────────────────────

    public WindowService(Window window, CompactLayoutController compactLayout)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _compactLayout = compactLayout ?? throw new ArgumentNullException(nameof(compactLayout));
        _compactLayout.WidthChanged += OnCompactWidthChanged;
        _hwnd   = WinRT.Interop.WindowNative.GetWindowHandle(_window);

        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        
        _appWindow.Changed += AppWindow_Changed;

        // PASS 32: stop the animation render loop when the window closes. A
        // final CompositionTarget.Rendering tick against the already-closed
        // window used to throw "The WinUI Desktop Window object has already
        // been closed" from ApplyGeometry during app teardown (observed after
        // the diagnostic auto-cycles exit). Unsubscribing here means the tick
        // never fires; ApplyGeometry also guards against it defensively.
        _window.Closed += (_, _) =>
        {
            _closed = true;
            StopAnimations();
            StopSlideThread();
            _zOrderTimer?.Stop();
        };

        _cachedScale       = GetScaleFactor();
        _cachedDisplayArea = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        _compactLayout.Scale = _cachedScale;
        // Push the taskbar edge BEFORE CompactLayoutController.Start() runs
        // (App.xaml.cs starts the controller before InitializeWindow), so its
        // first MeasureAvailableWidthDips poll reads the correct orientation.
        _taskbarEdge = ReadTaskbarEdge();
        _compactLayout.Edge = _taskbarEdge;

        _currentWidthDip = _compactLayout.CurrentWidth;
        _currentHeightDip = 48;

        _fsClock.Start();

        // Pass 11: confirm the primary monitor's refresh rate so the frame-pacing
        // thresholds are interpreted correctly (144 Hz → 6.94 ms per frame).
        MotionDiagnostics.LogRefreshRate();

        // Pass 11.5: passive idle/static cadence probe (env HALO_P11_5=1).
        MotionDiagnostics.EnableCadenceProbe();
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!(args.DidPositionChange || args.DidSizeChange)) return;

        // The auto-hide slide moves the window every 16 ms, so position/size
        // events fire ~60/s. Only a real display change passes the cheap checks
        // below (GetDpiForWindow + DisplayArea bounds — no SHAppBarMessage):
        // SHAppBarMessage (ComputeTaskbarHeightDips) must NEVER run per move —
        // its unbounded SendMessage to the shell starved the slide tick and
        // produced the 0xC000027B hang. The full refresh is coalesced anyway.
        if (DisplayGeometryChanged())
            RefreshDisplayGeometry("AppWindow.Changed");

        // Step 4.1: WinUI 3 can auto-resize the HWND to the XAML content's DIP
        // size using a rasterization scale of 1.0 even on a 120-DPI monitor
        // (reproduced: fixed envelope 779x864 silently became 623x691 = exactly
        // 96/120). GetScaleFactor() still returns 1.25 afterwards, so the scale
        // probe never fires and the drift is invisible until the pill/region
        // lands at the wrong physical position. A pure size change with an
        // intact scale is that drift — re-assert the fixed envelope immediately.
        if (args.DidSizeChange)
            ReassertEnvelopeIfDrifted("AppWindow.Changed");
    }

    /// <summary>
    /// Step 4.1: if the HWND size no longer matches the intended fixed envelope,
    /// WinUI resized it (DIP-content auto-size at rasterization scale 1.0).
    /// Re-assert MoveAndResize so the envelope stays physical-size-correct.
    /// Runs only on actual size changes (rare) — never per slide move.
    /// </summary>
    private void ReassertEnvelopeIfDrifted(string reason)
    {
        if (_closed || _refreshInProgress) return;
        if (_intendedEnvelope.Width < 1 || _intendedEnvelope.Height < 1) return;
        if (!GetWindowRect(_hwnd, out RECT rc)) return;
        if (rc.Right - rc.Left == _intendedEnvelope.Width
            && rc.Bottom - rc.Top == _intendedEnvelope.Height)
            return;

        Logger.Info($"[DPI-STATE] sizeDrift ({reason}) hwnd=({rc.Left},{rc.Top},{rc.Right - rc.Left}x{rc.Bottom - rc.Top}) " +
                    $"intended=({_intendedEnvelope.X},{_intendedEnvelope.Y},{_intendedEnvelope.Width}x{_intendedEnvelope.Height}) — re-asserting envelope.");
        _lastApplied = _intendedEnvelope;
        _appWindow.MoveAndResize(_intendedEnvelope);
        if (GetWindowRect(_hwnd, out RECT after))
            Logger.Info($"[DPI-STATE] sizeDrift corrected hwnd=({after.Left},{after.Top},{after.Right - after.Left}x{after.Bottom - after.Top}).");
    }

    /// <summary>
    /// Cheap display-change probe (no SHAppBarMessage): true when the window's
    /// DPI scale or the geometry of the display it lives on differs from the
    /// cached values. Compares bounds, NOT reference identity — WinAppSDK
    /// returns a fresh DisplayArea instance per call, but the same display has
    /// stable OuterBounds/WorkArea, so the probe is a true no-op at rest and
    /// fires on monitor connect/disconnect, resolution and primary changes even
    /// when the scale is unchanged.
    /// </summary>
    private bool DisplayGeometryChanged()
    {
        double newScale = GetScaleFactor();
        var newDa = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        return newScale != _cachedScale
            || !newDa.OuterBounds.Equals(_cachedDisplayArea.OuterBounds)
            || !newDa.WorkArea.Equals(_cachedDisplayArea.WorkArea);
    }

    // ── DPI / display-change refresh (Step 4) ──────────────────────────────

    /// <summary>
    /// Funnel for every real display change (DPI scale, resolution, monitor
    /// connect/disconnect, primary change). Records the change and applies it
    /// immediately when the window is quiescent (no size animation, slide at
    /// rest); otherwise defers via <see cref="_refreshPending"/> until the next
    /// quiescent point (animation settle or slide at-rest), so the envelope
    /// resize never fights the tween or the slide thread and the settled frame
    /// always uses the current DPI.
    /// </summary>
    private void RefreshDisplayGeometry(string reason)
    {
        if (_closed || _refreshInProgress) return;
        _refreshInProgress = true;
        try
        {
            double newScale = GetScaleFactor();
            if (newScale != _cachedScale)
                Logger.Info($"[DISPLAY] scale change {_cachedScale:F3} → {newScale:F3} ({reason}).");

            // Quiesce the probe immediately: record the detected values NOW so a
            // deferred apply doesn't re-detect the same change on every watchdog
            // tick (the pre-fix behavior logged a "scale change" line ~60×/min
            // and re-entered the deferral path forever). ExecuteDisplayRefresh
            // re-reads the live values at execution time, so recording here
            // never makes the applied result stale.
            if (newScale != _cachedScale)
                _cachedScale = newScale;
            var daNow = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
            if (!daNow.OuterBounds.Equals(_cachedDisplayArea.OuterBounds)
                || !daNow.WorkArea.Equals(_cachedDisplayArea.WorkArea))
                _cachedDisplayArea = daNow;

            if (_isAnimating || _slideOffsetPx != 0)
            {
                bool wasPending = _refreshPending;
                _refreshPending = true;
                _deferralStallCount++;
                if (!wasPending || _deferralStallCount % 30 == 0)
                {
                    string hwndRect = "n/a";
                    if (GetWindowRect(_hwnd, out RECT dbgRect))
                        hwndRect = $"({dbgRect.Left},{dbgRect.Top},{dbgRect.Right - dbgRect.Left}x{dbgRect.Bottom - dbgRect.Top})";
                    Logger.Info($"[DPI-STATE] deferred#{_deferralStallCount} ({reason}) animating={_isAnimating} slideOffset={_slideOffsetPx}px " +
                                $"cachedScale={_cachedScale:F3} liveScale={newScale:F3} hwndRect={hwndRect}");
                }
                // Safety net: if the window is NOT animating, a stuck slide
                // offset must never block a detected display change forever.
                // The slide thread only tracks the taskbar's on-screen size; if
                // it is wedged, the apply below resets the slide base/offset and
                // re-anchors the window to the correct display geometry.
                if (!_isAnimating && _deferralStallCount >= 10)
                {
                    Logger.Info($"[DPI-STATE] FORCE-APPLY after {_deferralStallCount} deferrals — slide wedge suspected (slideOffset={_slideOffsetPx}px).");
                    _deferralStallCount = 0;
                    ExecuteDisplayRefresh(reason);
                }
                return;
            }
            _deferralStallCount = 0;

            ExecuteDisplayRefresh(reason);
        }
        finally
        {
            _refreshInProgress = false;
        }
    }

    /// <summary>
    /// Applies a DPI/display change to the live geometry: scale, DisplayArea,
    /// taskbar snapshot (edge/auto-hide/thickness), the fixed HWND envelope,
    /// the slide base/anchors and the MainWindow region. Only runs when the
    /// window is quiescent — never while an animation or the slide is moving.
    /// </summary>
    private void ExecuteDisplayRefresh(string reason)
    {
        if (_closed) return;

        _cachedScale = GetScaleFactor();
        _compactLayout.Scale = _cachedScale;
        // Re-acquire the display the window lives on NOW — the cached one is
        // stale when a monitor changed. Reference-equal to the pre-change value
        // when nothing moved, so the display-probe quiesces.
        _cachedDisplayArea = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        _taskbarHeightDips = ComputeTaskbarHeightDips();
        _p13OffsetPx = (int)Math.Round(MotionDiagnostics.PositionYOffsetDips * _cachedScale);

        // Step 4.1 diagnostic: one compact snapshot per applied refresh.
        if (GetWindowRect(_hwnd, out RECT preRect))
        {
            var d = _cachedDisplayArea;
            Logger.Info($"[DPI] applied({reason}) scale={_cachedScale:F3} dpi={GetDpiForWindow(_hwnd)} " +
                        $"outer=({d.OuterBounds.X},{d.OuterBounds.Y},{d.OuterBounds.Width}x{d.OuterBounds.Height}) " +
                        $"work=({d.WorkArea.X},{d.WorkArea.Y},{d.WorkArea.Width}x{d.WorkArea.Height}) " +
                        $"taskbarDips={_taskbarHeightDips} edge={_taskbarEdge} autoHide={_taskbarAutoHide} " +
                        $"preRect=({preRect.Left},{preRect.Top},{preRect.Right - preRect.Left}x{preRect.Bottom - preRect.Top})");
        }

        // Re-size the fixed expanded envelope exactly like InitializeWindow so
        // the HWND physical size matches the DIP geometry at the new DPI.
        var expanded = ResolveProfileSize(WindowProfile.Expanded);
        int expW = (int)Math.Round(expanded.Width * _cachedScale);
        int expH = (int)Math.Round(expanded.Height * _cachedScale);
        int lift = (int)Math.Round(_taskbarHeightDips * _cachedScale);
        int winH = expH + lift;
        var da = _cachedDisplayArea ?? DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        int fx = da.WorkArea.X + (int)Math.Round(_compactLayout.HaloX * _cachedScale);
        int fy = _taskbarEdge == TaskbarEdge.Top
            ? da.WorkArea.Y
            : da.OuterBounds.Y + da.OuterBounds.Height - winH;

        // Set _lastApplied BEFORE MoveAndResize: AppWindow.Changed fires
        // synchronously during the call, and ReassertEnvelopeIfDrifted must see
        // the new intended rect (not the stale one) or it re-asserts the old size.
        _lastApplied = new RectInt32(fx, fy, expW, winH);
        _intendedEnvelope = _lastApplied;
        _appWindow.MoveAndResize(_lastApplied);
        _slideBaseLeftPx = fx;
        _slideBaseTopPx = fy;
        // We only execute at a quiescent point (slide at rest), so the window is
        // at the new base and the slide offset starts clean at 0.
        _slideOffsetPx = 0;
        UpdateSlideAnchors();
        ReassertDwmAttributes();

        _refreshPending = false;
        Logger.Info($"[DISPLAY] refresh applied ({reason}): scale={_cachedScale:F3} taskbarDips={_taskbarHeightDips} edge={_taskbarEdge} " +
                    $"envelope=({fx},{fy},{expW}x{winH})");
        if (GetWindowRect(_hwnd, out RECT postRect))
            Logger.Info($"[DPI] postRect=({postRect.Left},{postRect.Top},{postRect.Right - postRect.Left}x{postRect.Bottom - postRect.Top})");

        App.Window?.OnDisplayMetricsChanged();
    }

    // ── Initialization ─────────────────────────────────────────────────────

    /// <summary>
    /// Configures the window as a borderless, permanently docked taskbar widget.
    /// The height parameter is ignored — the real taskbar height is auto-detected.
    /// </summary>
    public void InitializeWindow(int width, int _ignoredHeight)
    {
        _cachedScale       = GetScaleFactor();
        _cachedDisplayArea = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        _compactLayout.Scale = _cachedScale;

        _taskbarHeightDips = ComputeTaskbarHeightDips();

        _currentWidthDip = width;
        _currentHeightDip = _taskbarHeightDips;

        int rawWidth  = (int)Math.Round(width              * _cachedScale);
        int rawHeight = (int)Math.Round(_taskbarHeightDips * _cachedScale);
        var start     = GetAnchoredPosition(rawWidth, rawHeight);

        // Pass 13: fix the physical-pixel displacement once per session (scale is
        // stable during a run). offset=0 → control; ApplyGeometry's y += 0 no-op.
        _p13OffsetPx = (int)Math.Round(MotionDiagnostics.PositionYOffsetDips * _cachedScale);

        ConfigureBorderless();
        SetAlwaysOnTop(true);

        // Stable-window production (Pass 23/24 validated, Pass 25 promoted): the
        // HWND is pre-sized ONCE to the fixed expanded envelope — the expanded
        // dashboard plus the taskbar-lift strip, bottom edge at the screen
        // bottom so the compact pill sits exactly where it always has. The HWND
        // is NEVER resized again: the animation runs inside the window (clip
        // reveal + pill translate + rounded region driven by MainWindow),
        // eliminating the per-frame native surface regrowth that produced the
        // black leading-edge band. _currentWidthDip/_currentHeightDip track the
        // LOGICAL pill/dashboard dimensions (not the HWND) so the shared-progress
        // tween and ResolveProfileSize stay in sync with the visual stage.
        var expanded = ResolveProfileSize(WindowProfile.Expanded);
        int expW = (int)Math.Round(expanded.Width * _cachedScale);
        int expH = (int)Math.Round(expanded.Height * _cachedScale);
        int lift = (int)Math.Round(_taskbarHeightDips * _cachedScale);
        int winH = expH + lift;
        var da = _cachedDisplayArea ?? DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        int fx = da.WorkArea.X + (int)Math.Round(_compactLayout.HaloX * _cachedScale);
        // Top-docked taskbar: hang the fixed envelope from the work area's TOP
        // edge (below the taskbar) instead of pinning it to the screen bottom —
        // the expanded dashboard then sits coherently just below the taskbar
        // and the collapsed pill is never bottom-anchored.
        int fy = _taskbarEdge == TaskbarEdge.Top
            ? da.WorkArea.Y
            : da.OuterBounds.Y + da.OuterBounds.Height - winH;
        _currentWidthDip = ResolveProfileSize(WindowProfile.Collapsed).Width;
        _currentHeightDip = _taskbarHeightDips;
        // Set _lastApplied BEFORE MoveAndResize: AppWindow.Changed fires
        // synchronously during the call, and ReassertEnvelopeIfDrifted must see
        // the new intended rect (not the stale default) or it re-asserts it.
        _lastApplied = new RectInt32(fx, fy, expW, winH);
        _intendedEnvelope = _lastApplied;
        _appWindow.MoveAndResize(_lastApplied);
        // Base anchor for the slide: the envelope's exact resting position. The
        // slide moves the window RELATIVELY (delta from the current rect), so if
        // anything shifts the window during a cycle the pill's base drifts — the
        // atRest block snaps it back to these coordinates.
        _slideBaseLeftPx = fx;
        _slideBaseTopPx = fy;
        Logger.Info($"[WINDOW] FixedInit rect=({fx},{fy},{expW}x{winH}) taskbarDips={_taskbarHeightDips} tMs={Environment.TickCount64}");
        Logger.Info($"[WINDOW] MotionDurations expandMs={ExpandAnimMs:F0} collapseMs={CollapseAnimMs:F0} curve=easeOutCubic v0={MotionDiagnostics.FreshV0:F1}");

        // Pass 26: AppWindow.MoveAndResize can reset the DWM non-client
        // attributes applied in ApplyDwmAttributes — re-assert here so the
        // pre-Activate state is already shadow/border-free (the post-Activate
        // re-assert and the 150 ms guard close the remaining gaps).
        ReassertDwmAttributes();

        Logger.Info($"InitializeWindow: taskbarHeight={_taskbarHeightDips} dips, anchor=({start.X},{start.Y})");

        if (MotionDiagnostics.EnableP13)
        {
            // Diagnostic POSITION line: normalY = the anchor math's Y (source of
            // truth), effectiveY = what was actually handed to the OS.
            string mode = _p13OffsetPx == 0 ? "control" : "offset";
            Logger.Info($"[MOTION-P13] POSITION mode={mode} offset={MotionDiagnostics.PositionYOffsetDips} " +
                        $"normalY={start.Y} effectiveY={start.Y + _p13OffsetPx} x={start.X} w={rawWidth} h={rawHeight}");
            LogP13Region("startup-compact");
        }
    }

    private void ConfigureBorderless()
    {
        if (_appWindow.Presenter is OverlappedPresenter p)
        {
            p.IsResizable   = false;
            p.IsMinimizable = false;
            p.IsMaximizable = false;
            // PASS 36: tell DWM this window has NO non-client frame or title
            // bar. The window style was already WS_POPUP, but the presenter
            // kept its default frame configuration — on some machines DWM still
            // renders the non-client drop shadow / frame for the fixed
            // 1000×890 HWND envelope (the persistent dark rectangle the user
            // reports, which survived WS_EX_LAYERED and the region because the
            // shadow is drawn for the WINDOW RECT, not the visible region).
            // SetBorderAndTitleBar(false, false) is the documented source-level
            // fix for borderless WinUI 3 overlay windows.
            p.SetBorderAndTitleBar(false, false);
        }
    }

    /// <summary>
    /// Applies all DWM and Win32 window behavior attributes.
    /// Must be called BEFORE the window is first shown (while hidden), so the
    /// first presented frame is already borderless, popup, toolwindow and owner-anchored.
    /// </summary>
    /// <param name="dispatcherQueue">UI dispatcher used to run the z-order guard timer.</param>
    public void ApplyDwmAttributes(DispatcherQueue dispatcherQueue)
    {
        ApplyDwmCornerPreference();
        SuppressBorder();
        SuppressShadow();
        ApplyToolWindowStyle();

        // Anchor to the taskbar window as its owner so we always render on top of it.
        // Pass 12 diagnostic: HALO_NOOWNER=1 skips ownership so the composition-rate
        // effect of GWLP_HWNDPARENT (taskbar 60 Hz path vs panel 144 Hz) can be
        // isolated in a controlled A/B run. Default behavior is unchanged.
        if (MotionDiagnostics.DisableTaskbarOwnership)
        {
            Logger.Info("[P12] HALO_NOOWNER=1 — taskbar ownership skipped (diagnostic).");
        }
        else
        {
            IntPtr taskbarHwnd = FindWindow("Shell_TrayWnd", null);
            if (taskbarHwnd != IntPtr.Zero)
            {
                SetWindowLongPtr(_hwnd, -8, taskbarHwnd); // GWLP_HWNDPARENT = -8
                Logger.Info($"SetWindowLongPtr owner to taskbar (0x{taskbarHwnd.ToInt64():X}) succeeded.");
                // PASS 38 (GOAL 1): ownership is also window data — re-frame so
                // DWM recomputes the frame for the new owner chain.
                ReFrameWindow();
            }
        }

        // Initialize WinEvent hook for foreground window changes
        _winEventDelegate = new WinEventDelegate(WinEventProc);
        _hWinEventHook = SetWinEventHook(
            EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _winEventDelegate, 0, 0, WINEVENT_OUTOFCONTEXT);
        Logger.Info("WinEventHook (EVENT_SYSTEM_FOREGROUND) registered successfully.");

        // Low-level mouse hook: the dock is WS_EX_NOACTIVATE so "click outside"
        // never changes the foreground window — the mouse hook is the reliable signal.
        // Pass 15 diagnostic: HALO_P15_NOMOUSE=1 skips registration so the idle
        // render stream can be attributed to the hook vs. other sustainers.
        _dispatcherQueue = dispatcherQueue;
        if (MotionDiagnostics.P15NoMouseHook)
        {
            Logger.Info("[P15] mouse hook disabled (HALO_P15_NOMOUSE=1, diagnostic).");
        }
        else
        {
            _mouseHookDelegate = MouseHookProc;
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseHookDelegate, IntPtr.Zero, 0);
            Logger.Info(_mouseHook == IntPtr.Zero
                ? "MouseHook (WH_MOUSE_LL) failed to register."
                : $"MouseHook (WH_MOUSE_LL) registered: 0x{_mouseHook.ToInt64():X}");
        }

        StartZOrderGuard(dispatcherQueue);
        ForceAboveTaskbar(); // Immediate push to top of TOPMOST z-order.

        // Fix for the long-standing "input boxes need several clicks" bug:
        // one window-global rule now lifts WS_EX_NOACTIVATE whenever any
        // text-entry control holds focus (see EnableGlobalTextInputActivation).
        EnableGlobalTextInputActivation();
    }

    /// <summary>
    /// PASS 46 (GOAL 1): sets the DWM corner preference to DONOTROUND. The
    /// visible shape rounding is owned by the SetWindowRgn region
    /// (CreateRoundRectRgn — 16 for the dashboard / 24 for the pill, per
    /// HaloGeometry), so DWM must NOT round the window itself: DWMWCP_ROUND made
    /// Windows 11 DWM draw a dark rounded-corner fringe around the region shape
    /// (P45: boundaryFollows=shape, surfaceDependent=false — present with fully
    /// transparent content, no envelope seam). DONOTROUND removes it while the
    /// region keeps the true rounded silhouette and true transparency outside.
    /// </summary>
    private void ApplyDwmCornerPreference()
    {
        int pref = DWMWCP_DONOTROUND;
        DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
    }

    private void SuppressBorder()
    {
        int none = DWMWA_COLOR_NONE;
        DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref none, sizeof(int));
    }

    private void SuppressShadow()
    {
        // Disable the DWM non-client rendering so no floating drop-shadow appears.
        // The widget sits inside the taskbar and should have no shadow of its own.
        int policy = DWMNCRP_DISABLED;
        DwmSetWindowAttribute(_hwnd, DWMWA_NCRENDERING_POLICY, ref policy, sizeof(int));
    }

    private static bool _dwmReassertLogged;

    /// <summary>
    /// Re-asserts the DWM non-client window attributes (DONOTROUND corner
    /// preference, no border, no shadow). Kept as cheap defensive insurance
    /// only: the guard tick re-applies them because MoveAndResize/presenter
    /// changes can reset DWM attributes. PASS 46: the corner preference is now
    /// DONOTROUND — DWM must not add its own rounded-corner fringe around the
    /// SetWindowRgn region shape.
    /// </summary>
    public void ReassertDwmAttributes()
    {
        ApplyDwmCornerPreference();
        SuppressBorder();
        SuppressShadow();
        if (!_dwmReassertLogged)
        {
            _dwmReassertLogged = true;
            Logger.Info("[WINDOW] DWM non-client attributes re-asserted (DONOTROUND corners/border/shadow) — guard tick active.");
        }
    }

    // ── PASS 42 — black-rectangle FINAL OWNER isolation (diagnostic only) ──
    // Hard binary test NO_DWM_FRAME: temporarily disable the DWM non-client
    // frame on the LIVE HWND and log every attribute before/after so the effect
    // (or lack of it) is proven on the real desktop, never assumed. If the
    // black rectangle disappears ⇒ DWM non-client rendering is the source; if
    // it persists ⇒ the source is the window surface / bridge / compositor.

    /// <summary>
    /// PASS 42 (GOAL 1): applies the NO_DWM_FRAME diagnostic — NCRENDERING_POLICY
    /// DISABLED, WINDOW_CORNER_PREFERENCE DONOTROUND, BORDER_COLOR NONE — and
    /// logs each attribute + the extended-frame-bounds before and after. The
    /// "after" values are read back from the OS, not assumed from the call.
    /// Env-gated: only runs under HALO_P42_NO_DWM_FRAME=1.
    /// </summary>
    public void ApplyP42NoDwmFrame()
    {
        try
        {
            string AttrString()
            {
                int corner = -1, border = -1, policy = -1;
                bool cornerOk = DwmGetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, out corner, sizeof(int)) == 0;
                bool borderOk = DwmGetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, out border, sizeof(int)) == 0;
                bool policyOk = DwmGetWindowAttribute(_hwnd, DWMWA_NCRENDERING_POLICY, out policy, sizeof(int)) == 0;
                string ext = "n/a";
                if (DwmGetWindowAttribute(_hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT e, Marshal.SizeOf<RECT>()) == 0)
                    ext = $"({e.Left},{e.Top},{e.Right - e.Left}x{e.Bottom - e.Top})";
                return $"corner=0x{corner:X}(ok={cornerOk}) border=0x{border:X}(ok={borderOk}) policy=0x{policy:X}(ok={policyOk}) extFrame={ext}";
            }

            Logger.Info($"[P42-DWM] BEFORE {AttrString()} hwnd=0x{_hwnd.ToInt64():X}");
            int none = DWMWA_COLOR_NONE;
            int corner = DWMWCP_DONOTROUND;
            int policy = DWMNCRP_DISABLED;
            int r1 = DwmSetWindowAttribute(_hwnd, DWMWA_NCRENDERING_POLICY, ref policy, sizeof(int));
            int r2 = DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            int r3 = DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref none, sizeof(int));
            Logger.Info($"[P42-DWM] SET ncrPolicy={r1} corner={r2} border={r3}");
            Logger.Info($"[P42-DWM] AFTER {AttrString()}");
        }
        catch (Exception ex)
        {
            Logger.Error("[P42-DWM] apply failed", ex);
        }
    }

    /// <summary>
    /// PASS 42 (GOAL 1): hard binary test NO_CONTENT_BRIDGE. Enumerates every
    /// child of the main HWND (the Microsoft.UI.Content.DesktopChildSiteBridge
    /// is the one that hosts the XAML compositor surface) and hides it with
    /// ShowWindow(SW_HIDE). Nothing is destroyed and the main HWND stays alive.
    /// Rectangle disappears ⇒ the bridge/compositor surface is the source;
    /// persists ⇒ top-level HWND/DWM/non-client. Env-gated: HALO_P42_NO_CONTENT_BRIDGE=1.
    /// </summary>
    public void HideP42ContentBridge()
    {
        try
        {
            var children = new List<(IntPtr hwnd, string cls, RECT rc, int style, int ex, bool visible)>();
            EnumChildWindows(_hwnd, (h, l) =>
            {
                var sb = new StringBuilder(256);
                GetClassName(h, sb, sb.Capacity);
                string cls = sb.ToString();
                GetWindowRect(h, out RECT rc);
                int style = GetWindowLong(h, GWL_STYLE);
                int ex = GetWindowLong(h, GWL_EXSTYLE);
                children.Add((h, cls, rc, style, ex, IsWindowVisible(h)));
                return true;
            }, IntPtr.Zero);

            Logger.Info($"[P42-BRIDGE] mainHwnd=0x{_hwnd.ToInt64():X} childCount={children.Count}");
            foreach (var (h, cls, rc, style, ex, visible) in children)
                Logger.Info($"[P42-BRIDGE] CHILD hwnd=0x{h.ToInt64():X} class={cls} rect=({rc.Left},{rc.Top},{rc.Right - rc.Left}x{rc.Bottom - rc.Top}) " +
                            $"style=0x{style:X} ex=0x{ex:X} visible={visible}");

            int hidden = 0;
            foreach (var (h, cls, rc, style, ex, visible) in children)
            {
                if (!cls.Contains("DesktopChildSiteBridge", StringComparison.OrdinalIgnoreCase)) continue;
                bool ok = ShowWindow(h, SW_HIDE);
                Logger.Info($"[P42-BRIDGE] HIDE hwnd=0x{h.ToInt64():X} class={cls} ret={ok} nowVisible={IsWindowVisible(h)}");
                hidden++;
            }
            Logger.Info($"[P42-BRIDGE] hidBridges={hidden}");
        }
        catch (Exception ex)
        {
            Logger.Error("[P42-BRIDGE] hide failed", ex);
        }
    }

    // ── PASS 43 — binary-test primitives (apply/restore/redraw) ────────────
    // Each binary test in MainWindow.RunP42BinaryTests needs an idempotent
    // apply + an exact restore so the next test starts from a clean baseline.
    // These three primitives are the only surface they touch.

    private IntPtr _p42BridgeHwnd = IntPtr.Zero;

    private IntPtr FindP42Bridge()
    {
        IntPtr found = IntPtr.Zero;
        EnumChildWindows(_hwnd, (h, l) =>
        {
            var sb = new StringBuilder(256);
            GetClassName(h, sb, sb.Capacity);
            if (sb.ToString().Contains("DesktopChildSiteBridge", StringComparison.OrdinalIgnoreCase))
            {
                found = h;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// PASS 43: show or hide the Microsoft.UI.Content.DesktopChildSiteBridge
    /// child (SW_SHOW / SW_HIDE). Nothing is destroyed; the main HWND stays
    /// alive and the XAML/content infrastructure stays fully intact. Logs the
    /// result so the state change is provable.
    /// </summary>
    public void SetP42BridgeVisible(bool visible)
    {
        try
        {
            if (_p42BridgeHwnd == IntPtr.Zero) _p42BridgeHwnd = FindP42Bridge();
            IntPtr h = _p42BridgeHwnd;
            if (h == IntPtr.Zero)
            {
                Logger.Info("[P42-BRIDGE] no DesktopChildSiteBridge child found");
                return;
            }
            bool ret = ShowWindow(h, visible ? SW_SHOW : SW_HIDE);
            Logger.Info($"[P42-BRIDGE] {(visible ? "SHOW" : "HIDE")} hwnd=0x{h.ToInt64():X} ret={ret} nowVisible={IsWindowVisible(h)}");
        }
        catch (Exception ex)
        {
            Logger.Error("[P42-BRIDGE] set-visible failed", ex);
        }
    }

    // ── PASS 47 (GOAL 2) — native OLE drop target ──────────────────────────
    // Explorer file drags never surface as XAML DragEnter on this window (the
    // XAML tree is hosted in the DesktopChildSiteBridge child of a fixed,
    // region-clipped, layered HWND), so the drag signal is received by a real
    // OLE IDropTarget registered on the Halo HWND AND its bridge child — the
    // deepest window the OLE hit-test resolves. DragEnter/DragOver only probe
    // the payload for shell-file formats (never resolve); Drop resolves paths
    // and routes them to the File Shelf.

    private List<IntPtr> EnumerateBridgeChildren()
    {
        var bridges = new List<IntPtr>();
        EnumChildWindows(_hwnd, (h, l) =>
        {
            var sb = new StringBuilder(256);
            GetClassName(h, sb, sb.Capacity);
            if (sb.ToString().Contains("DesktopChildSiteBridge", StringComparison.OrdinalIgnoreCase))
                bridges.Add(h);
            return true;
        }, IntPtr.Zero);
        return bridges;
    }

    /// <summary>
    /// Registers the native OLE drop target on the Halo HWND and its
    /// DesktopChildSiteBridge child(ren). Idempotent. Must run after the first
    /// Activate so the bridge child exists and so this registration is the last
    /// (winning) one on the top-level HWND. Drag signals are routed to the File
    /// Shelf via IslandController.
    /// </summary>
    public void ArmOleDropTarget()
    {
        try
        {
            if (_oleDropTarget != null) return;

            Helpers.OleDropTarget.EnsureOleInitialized();
            ApplyOleStyleDiagnostics();
            var target = new Helpers.OleDropTarget(
                _dispatcherQueue ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
            target.FileDragEntered += (_, _) =>
            {
                Logger.Info("[DRAG-EVENT] FileDragEntered raised → IslandController.NotifyFileDragEnter");
                App.IslandController.NotifyFileDragEnter();
            };
            target.FileDragLeft += (_, _) =>
            {
                Logger.Info("[DRAG-EVENT] FileDragLeft raised → IslandController.NotifyFileDragLeave");
                App.IslandController.NotifyFileDragLeave();
            };
            target.FilesDropped += (_, paths) =>
            {
                Logger.Info($"[DRAG-EVENT] FilesDropped raised ({paths.Length} path(s)) → IslandController.NotifyFilesDropped");
                App.IslandController.NotifyFilesDropped(paths);
            };

            // PASS 50: the DesktopChildSiteBridge is the AUTHORITATIVE native OLE
            // drop target — it is the HWND that renders the pill and that
            // WindowFromPoint resolves to at the pill (the layered main HWND is
            // transparent to the native hit-test). Production registers the bridge
            // FIRST (primary) and keeps the main HWND registration as a secondary
            // fallback for any drag that resolves to the top-level window.
            // HALO_OLE_MAIN_ONLY=1 / HALO_OLE_BRIDGE_ONLY=1 still isolate one layer
            // (diagnostic only, OFF by default).
            bool mainOnly = Helpers.MotionDiagnostics.OleMainOnly && !Helpers.MotionDiagnostics.OleBridgeOnly;
            bool bridgeOnly = Helpers.MotionDiagnostics.OleBridgeOnly && !Helpers.MotionDiagnostics.OleMainOnly;
            int registered = 0;
            if (!bridgeOnly)
            {
                foreach (var bridge in EnumerateBridgeChildren())
                {
                    target.Register(bridge, _hwnd);
                    registered++;
                }
            }
            if (!mainOnly)
            {
                target.Register(_hwnd, _hwnd);
                registered++;
            }

            // PASS 53: the invisible drop-target overlay. Created once and
            // registered alongside the bridge so ANY drag that resolves to it
            // (WindowFromPoint at the pill, where the alpha-0 layered main is
            // skipped by the native hit-test) reaches the SAME OLE target and
            // keeps the File Shelf open. Skipped in HALO_OLE_BRIDGE_ONLY
            // diagnostic mode so the A/B stays a pure bridge test.
            if (!bridgeOnly)
            {
                _dropOverlay = PillDropOverlay.Create(_hwnd);
                if (_dropOverlay != null)
                {
                    target.Register(_dropOverlay.Hwnd, _hwnd);
                    registered++;
                    UpdateDropOverlayFromWindow();
                }
            }

            _oleDropTarget = target;
            Logger.Info($"[DRAG] OLE drop target armed on {registered} HWND(s) " +
                        $"mode={(mainOnly ? "MAIN_ONLY" : bridgeOnly ? "BRIDGE_ONLY" : "BOTH")}.");
            ArmDragRouteTimer();
            RunDragAutoProbe();
        }
        catch (Exception ex)
        {
            Logger.Error("[DRAG] OLE drop target arm failed", ex);
        }
    }

    /// <summary>
    /// PASS 53: called on every settled layout (from MainWindow.ApplyStableRegion)
    /// with the LIVE SetWindowRgn rect + settle state. The overlay mirrors that
    /// exact geometry so it is a drop target exactly where the pill is visible.
    /// During an active drop session the shelf's drag-grown region stays a
    /// target (the OLE session gates acceptance), so the drop continues working
    /// while the pill animates collapsed→expanded.
    /// </summary>
    public void UpdateDropOverlay(int regX, int regY, int regW, int regH, bool collapsed)
    {
        try
        {
            if (_dropOverlay == null) return;
            bool show = (collapsed || _oleDropTarget?.IsDragActive == true) && !_isHiddenCurrently;
            _dropOverlay.Update(regX, regY, regW, regH, show);
        }
        catch (Exception ex)
        {
            Logger.Error("[DROP-OVERLAY] update failed", ex);
        }
    }

    private void UpdateDropOverlayFromWindow()
    {
        var (rx, ry, rw, rh, collapsed) = App.Window.GetRegionState();
        UpdateDropOverlay(rx, ry, rw, rh, collapsed);
    }

    /// <summary>
    /// PASS 47B (STEP 6): temporary diagnostic — clears ONE extended style on
    /// the main Halo HWND (WS_EX_LAYERED and/or WS_EX_NOACTIVATE) when the
    /// matching env flag is set, to prove whether that style blocks OLE routing.
    /// OFF by default; no-op in production. Restart without the env flag to
    /// restore the normal styles (nothing is persisted).
    /// </summary>
    private void ApplyOleStyleDiagnostics()
    {
        if (!Helpers.MotionDiagnostics.OleClearLayered && !Helpers.MotionDiagnostics.OleClearNoActivate)
            return;
        int clear = 0;
        if (Helpers.MotionDiagnostics.OleClearLayered) clear |= WS_EX_LAYERED;
        if (Helpers.MotionDiagnostics.OleClearNoActivate) clear |= WS_EX_NOACTIVATE;
        int ex = (int)GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr(ex & ~clear));
        Logger.Info($"[DRAG] diagnostic style clear applied to main HWND " +
                    $"(ex=0x{ex & ~clear:X8} cleared=0x{clear:X8}) — TEMPORARY, restart to restore.");
    }

    /// <summary>
    /// PASS 47B (STEP 1): continuous hit-test logger, armed only when
    /// HALO_DRAG_ROUTE=1. A 50 ms DispatcherQueue timer logs [DRAG-ROUTE] only
    /// while the cursor is inside the Halo envelope — the actual HWND Windows
    /// reports under the cursor during a real Explorer drag, plus class/root/
    /// child identity and styles. Stops logging the moment the cursor leaves
    /// the envelope. Proves whether Windows routes the drag over the main Halo
    /// HWND, the bridge, or an unrelated intercepting HWND.
    /// </summary>
    private void ArmDragRouteTimer()
    {
        if (!Helpers.MotionDiagnostics.EnableDragRoute) return;
        var dq = _dispatcherQueue ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _dragRouteTimer?.Stop();
        _dragRouteTimer = dq.CreateTimer();
        _dragRouteTimer.Interval = TimeSpan.FromMilliseconds(50);
        _dragRouteTimer.IsRepeating = true;
        _dragRouteTimer.Tick += (_, _) => DragRouteTick();
        _dragRouteTimer.Start();
        Logger.Info("[DRAG-ROUTE] hit-test logger armed (50 ms; logs only while cursor is over the Halo envelope).");
    }

    private void DragRouteTick()
    {
        try
        {
            if (!GetCursorPos(out POINT pt)) return;
            if (!GetWindowRect(_hwnd, out RECT halo)) return;
            bool insideHaloRect = pt.X >= halo.Left && pt.X <= halo.Right
                && pt.Y >= halo.Top && pt.Y <= halo.Bottom;
            if (!insideHaloRect) return; // stop logging when cursor leaves Halo bounds

            IntPtr wfp = WindowFromPoint(pt);
            IntPtr root = GetAncestor(wfp, GA_ROOT);
            IntPtr child = ChildWindowFromPoint(_hwnd, new POINT { X = pt.X - halo.Left, Y = pt.Y - halo.Top });

            var (pillX, pillY, pillW, pillH) = App.Window.GetPillScreenRect() ?? (0, 0, 0, 0);
            bool insidePill = pillW > 0
                && pt.X >= pillX && pt.X <= pillX + pillW
                && pt.Y >= pillY && pt.Y <= pillY + pillH;

            Logger.Info(
                "[DRAG-ROUTE] " +
                $"cursor=({pt.X},{pt.Y}) " +
                $"WindowFromPoint=0x{wfp.ToInt64():X} windowClass=\"{P40Class(wfp)}\" " +
                $"rect={P40RectStr(wfp)} style=0x{GetWindowLong(wfp, GWL_STYLE):X8} " +
                $"exStyle=0x{GetWindowLong(wfp, GWL_EXSTYLE):X8} " +
                $"root=0x{root.ToInt64():X} rootClass=\"{P40Class(root)}\" " +
                $"child=0x{child.ToInt64():X} childClass=\"{P40Class(child)}\" " +
                $"haloMain=0x{_hwnd.ToInt64():X} haloBridge=0x{FindRegisteredBridge().ToInt64():X} " +
                $"insideHaloRect={insideHaloRect} insidePill={insidePill}");

            // PASS 48 (STEP 3): the live native-region dump — whether the ACTUAL
            // SetWindowRgn region covers the VISIBLE XAML pill at this cursor
            // point (GetWindowRgn/GetRgnBox/type, rendered pill rect, z-order vs
            // the taskbar). Additive; armed only by HALO_DRAG_REGION=1.
            if (Helpers.MotionDiagnostics.EnableDragRegion)
                Logger.Info(App.Window.DescribeRegionHitTest(pt.X, pt.Y));
        }
        catch (Exception ex)
        {
            Logger.Error("[DRAG-ROUTE] tick failed", ex);
        }
    }

    private IntPtr FindRegisteredBridge()
    {
        if (_oleDropTarget == null) return IntPtr.Zero;
        foreach (var h in _oleDropTarget.RegisteredHwnds)
            if (P40Class(h).Contains("DesktopChildSiteBridge", StringComparison.OrdinalIgnoreCase))
                return h;
        return IntPtr.Zero;
    }

    /// <summary>
    /// PASS 49: HALO_DRAG_AUTOPROBE=1 — FINAL drag hit-test A/B. One shot,
    /// runs on the UI thread right after the OLE drop target is armed. Waits
    /// ~450 ms (three 150 ms z-order-guard ticks) so the steady-state Z-order
    /// is asserted — a probe captured immediately after Activate() can report
    /// the taskbar above the Halo purely because the guard has not ticked yet.
    /// Then parks the cursor on the compact-pill center and IMMEDIATELY
    /// (synchronously, while still parked) performs the native hit-test at the
    /// parked coordinate and logs ONE authoritative [DRAG-PROBE-RESULT] line.
    /// No reliance on the 50 ms [DRAG-ROUTE] timer. Then restores the original
    /// cursor position. Observation-only: no style, region, geometry, z-order,
    /// XAML, bridge, or OLE changes.
    /// </summary>
    private void RunDragAutoProbe()
    {
        if (!Helpers.MotionDiagnostics.EnableDragAutoProbe) return;
        var rect = App.Window.GetPillScreenRect();
        if (rect is not (int pillX, int pillY, int pillW, int pillH) || pillW <= 0)
        {
            Logger.Info("[DRAG-PROBE] aborted — pill rect not available (not in compact state?).");
            return;
        }
        if (!GetCursorPos(out POINT home))
        {
            Logger.Info("[DRAG-PROBE] aborted — GetCursorPos failed.");
            return;
        }

        int x = pillX + pillW / 2;
        int y = pillY + pillH / 2;
        var dq = _dispatcherQueue ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        var timer = dq.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(450);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => RunDragAutoProbeAt(x, y, home);
        timer.Start();
    }

    private void RunDragAutoProbeAt(int x, int y, POINT home)
    {
        SetCursorPos(x, y);
        Logger.Info($"[DRAG-PROBE] parked cursor at pill center ({x},{y}).");
        try
        {
            LogDragProbeResult(x, y);
        }
        catch (Exception ex)
        {
            Logger.Error("[DRAG-PROBE] result failed", ex);
        }
        finally
        {
            SetCursorPos(home.X, home.Y);
            Logger.Info($"[DRAG-PROBE] done — cursor restored to ({home.X},{home.Y}).");
        }
    }

    /// <summary>
    /// PASS 49: the single authoritative [DRAG-PROBE-RESULT] line, captured at
    /// the parked pill-center coordinate while the cursor is still there.
    /// mode reflects whether HALO_OLE_CLEAR_LAYERED=1 was applied (the A/B).
    /// </summary>
    private void LogDragProbeResult(int x, int y)
    {
        string mode = Helpers.MotionDiagnostics.OleClearLayered ? "CLEAR_LAYERED" : "NORMAL";
        var pt = new POINT { X = x, Y = y };

        IntPtr wfp = WindowFromPoint(pt);
        IntPtr parent = GetParent(wfp);
        IntPtr root = GetAncestor(wfp, GA_ROOT);
        GetWindowRect(_hwnd, out RECT halo);
        IntPtr child = ChildWindowFromPoint(_hwnd, new POINT { X = x - halo.Left, Y = y - halo.Top });
        int wfpEx = GetWindowLong(wfp, GWL_EXSTYLE);

        // LIVE native region at the parked point (window-relative).
        IntPtr rgn = CreateRectRgn(0, 0, 0, 0);
        int rgnType = GetWindowRgn(_hwnd, rgn);
        bool insideRegion = rgnType > 0 && PtInRegion(rgn, x - halo.Left, y - halo.Top);
        DeleteObject(rgn);

        // Pill containment — by construction the parked point IS the pill center.
        bool insidePill = true;

        // Z-order: is Shell_TrayWnd above the Halo? GW_HWNDPREV walks upward.
        bool haloBelowTaskbar = false;
        IntPtr tray = FindWindow("Shell_TrayWnd", null);
        if (tray != IntPtr.Zero)
        {
            IntPtr cur = _hwnd;
            while ((cur = GetWindow(cur, GW_HWNDPREV)) != IntPtr.Zero)
                if (cur == tray) { haloBelowTaskbar = true; break; }
        }

        Logger.Info(
            "[DRAG-PROBE-RESULT] " +
            $"mode={mode} " +
            $"point=({x},{y}) " +
            $"windowFromPoint=0x{wfp.ToInt64():X} windowClass=\"{P40Class(wfp)}\" " +
            $"windowRect={P40RectStr(wfp)} " +
            $"parent=0x{parent.ToInt64():X} " +
            $"root=0x{root.ToInt64():X} rootClass=\"{P40Class(root)}\" " +
            $"child=0x{child.ToInt64():X} childClass=\"{P40Class(child)}\" " +
            $"haloMain=0x{_hwnd.ToInt64():X} haloBridge=0x{FindRegisteredBridge().ToInt64():X} " +
            $"insidePill={insidePill} insideRegion={insideRegion} " +
            $"haloBelowTaskbar={haloBelowTaskbar} " +
            $"exStyle=0x{wfpEx:X8} " +
            $"layered={(wfpEx & WS_EX_LAYERED) != 0} " +
            $"noActivate={(wfpEx & WS_EX_NOACTIVATE) != 0} " +
            $"transparent={(wfpEx & WS_EX_TRANSPARENT) != 0}");
    }

    /// <summary>
    /// PASS 44: hides or restores the ENTIRE main Halo HWND. visible=false →
    /// ShowWindow(SW_HIDE) with the 150 ms z-order guard suspended so nothing
    /// re-presents or re-styles the window during the measurement; visible=true
    /// → ShowWindow(SW_SHOWNOACTIVATE) (no focus steal) and the guard resumes.
    /// Nothing is destroyed: no bridge, no DWM attribute, no region, no acrylic,
    /// no geometry change. DwmFlush follows so the desktop composite is up to
    /// date before the caller samples.
    /// </summary>
    public void SetP44HaloVisible(bool visible)
    {
        try
        {
            if (!visible)
            {
                _zOrderTimer?.Stop();
                bool ret = ShowWindow(_hwnd, SW_HIDE);
                DwmFlush();
                Logger.Info($"[P44-SEQ] HIDE mainHwnd=0x{_hwnd.ToInt64():X} ret={ret} visibleNow={IsWindowVisible(_hwnd)} (z-order guard suspended; no geometry/DWM/region/acrylic change)");
            }
            else
            {
                bool ret = ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
                DwmFlush();
                _zOrderTimer?.Start();
                Logger.Info($"[P44-SEQ] SHOW mainHwnd=0x{_hwnd.ToInt64():X} ret={ret} visibleNow={IsWindowVisible(_hwnd)} (SW_SHOWNOACTIVATE; z-order guard resumed)");
            }
        }
        catch (Exception ex)
        {
            Logger.Error("[P44-SEQ] halo visibility failed", ex);
        }
    }

    /// <summary>
    /// PASS 43: enabled=true disables the DWM non-client frame (NCRENDERING_POLICY
    /// DISABLED, CORNER DONOTROUND, BORDER NONE) — the NO_DWM_FRAME test.
    /// enabled=false restores the production non-client configuration (corner
    /// DONOTROUND, border NONE, NCR rendering disabled — identical to the
    /// PASS 46 defaults ReassertDwmAttributes re-applies; the region owns the
    /// visible rounding, so DONOTROUND is production). Values are read back and
    /// logged so the effect is provable.
    /// </summary>
    public void ApplyP42DwmNoFrame(bool enabled)
    {
        try
        {
            int corner = DWMWCP_DONOTROUND;
            int border = DWMWA_COLOR_NONE;   // production already suppresses the border
            int policy = DWMNCRP_DISABLED;   // production already disables NCR rendering
            int r1 = DwmSetWindowAttribute(_hwnd, DWMWA_NCRENDERING_POLICY, ref policy, sizeof(int));
            int r2 = DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            int r3 = DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
            DwmGetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, out int cornerAfter, sizeof(int));
            Logger.Info($"[P42-DWM] {(enabled ? "ENABLE-NOFRAME" : "RESTORE-PRODUCTION")} set={r1}/{r2}/{r3} cornerAfter=0x{cornerAfter:X}");
        }
        catch (Exception ex)
        {
            Logger.Error("[P42-DWM] apply failed", ex);
        }
    }

    /// <summary>
    /// PASS 43: forces a compositor/window redraw + invalidation WITHOUT
    /// changing window geometry — the binary tests sample the real desktop
    /// pixels only after this has re-presented the surface.
    /// </summary>
    public void ForceP42Redraw(IntPtr hwnd)
    {
        try
        {
            InvalidateRect(hwnd, IntPtr.Zero, false);
            RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_UPDATENOW | RDW_ALLCHILDREN);
            DwmFlush();
            Logger.Info("[P42-REDRAW] forced invalidate + redraw + DwmFlush (no geometry change)");
        }
        catch (Exception ex)
        {
            Logger.Error("[P42-REDRAW] failed", ex);
        }
    }

    // ── PASS 38 (GOAL 1) rectangle forensics ────────────────────────────────
    // Test D of the shadow-isolation sequence: dump the actual Win32 window
    // styles, ex-styles, layered per-pixel-alpha mode, presenter/border state
    // and the DWM extended-frame-bounds vs window-rect delta (the shadow
    // extent) so the rectangle's source is attributed by runtime evidence on
    // the user's desktop — never by a headless assumption.

    /// <summary>
    /// Logs a one-line [P38] forensics snapshot of the real Win32 window state.
    /// The critical field is the DWM shadow delta: on Vista+ GetWindowRect
    /// INCLUDES the drop shadow, while DwmGetWindowAttribute(DWMWA_EXTENDED_FRAME_BOUNDS)
    /// returns the true window bounds WITHOUT it — a nonzero delta proves DWM
    /// is still rendering a shadow/frame for the window rect, independent of
    /// SetWindowRgn and the layered style bit. Call once after styling and
    /// again after the first present; HALO_P38_FORENSICS=1 repeats it on a
    /// timer so state can be compared across expand/collapse.
    /// </summary>
    public void LogWindowForensics(string tag)
    {
        try
        {
            int style = GetWindowLong(_hwnd, GWL_STYLE);
            int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
            bool popup = ((uint)style & 0x80000000) != 0;
            bool layered = (ex & WS_EX_LAYERED) != 0;
            bool toolWindow = (ex & WS_EX_TOOLWINDOW) != 0;
            bool noActivate = (ex & WS_EX_NOACTIVATE) != 0;

            bool lwa = GetLayeredWindowAttributes(_hwnd, out int crKey, out byte bAlpha, out uint dwFlags);
            // layered && no LWA_ALPHA/COLORKEY => DirectComposition per-pixel alpha
            // (the only layered mode where the unpainted surface is transparent).
            bool perPixelAlpha = layered && (!lwa || (dwFlags & (LWA_ALPHA | LWA_COLORKEY)) == 0);

            string presenter = _appWindow.Presenter?.GetType().Name ?? "none";
            // OverlappedPresenter exposes no getter for its border/title-bar
            // state — derive it from the window style (WS_CAPTION = 0x00C00000
            // = border + title bar).
            bool hasCaption = ((uint)style & 0x00C00000) != 0;
            string borderBar = $"border={hasCaption}";

            int corner = -1, borderColor = -1;
            bool cornerOk = DwmGetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, out corner, sizeof(int)) == 0;
            bool borderOk = DwmGetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, out borderColor, sizeof(int)) == 0;

            bool extOk = DwmGetWindowAttribute(_hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT ext, Marshal.SizeOf<RECT>()) == 0;
            bool winOk = GetWindowRect(_hwnd, out RECT win);
            string shadow = "n/a";
            if (extOk && winOk)
            {
                // GetWindowRect includes the DWM drop shadow on Vista+; the
                // extended-frame-bounds exclude it → delta = live shadow extent.
                int shadowBottom = Math.Max(0, win.Bottom - ext.Bottom);
                int shadowRight = Math.Max(0, win.Right - ext.Right);
                shadow = $"shadowDelta=(right={shadowRight},bottom={shadowBottom}) " +
                         $"extFrame=({ext.Left},{ext.Top},{ext.Right - ext.Left}x{ext.Bottom - ext.Top})";
            }

            Logger.Info($"[P38] forensics[{tag}] style=0x{style:X} ex=0x{ex:X} popup={popup} layered={layered} " +
                        $"perPixelAlpha={perPixelAlpha} lwa={lwa} lwaFlags=0x{dwFlags:X} " +
                        $"toolWindow={toolWindow} noActivate={noActivate} presenter={presenter} {borderBar} " +
                        $"cornerPref=0x{corner:X}(ok={cornerOk}) borderColor=0x{borderColor:X}(ok={borderOk}) " +
                        $"winRect=({win.Left},{win.Top},{win.Right - win.Left}x{win.Bottom - win.Top}) {shadow}");
        }
        catch (Exception ex)
        {
            Logger.Error("[P38] forensics dump failed", ex);
        }
    }

    /// <summary>
    /// PASS 39 (GOAL 1): the [P39-SURFACE] pixel-source dump. Logs every known
    /// mechanism that can own rectangular pixels on the user's desktop — HWND
    /// style bits, ex-style bits, layered per-pixel-alpha mode, DWM frame /
    /// shadow deltas (GetWindowRect vs DWMWA_EXTENDED_FRAME_BOUNDS), corner
    /// preference, the LIVE region box (GetWindowRgn), the presenter frame and,
    /// via <paramref name="context"/> (filled by App/MainWindow), the backdrop
    /// material + root backgrounds. The desktop recording is ground truth; this
    /// dump attributes the rectangle to one of: A HWND non-client rendering,
    /// B DWM shadow, C system backdrop, D WinUI root background, E DirectComposition
    /// surface, F presenter frame, G another Halo HWND, H popup/secondary HWND,
    /// I acrylic/backdrop material.
    /// </summary>
    public void LogP39Surface(string tag, string context = "")
    {
        try
        {
            int style = GetWindowLong(_hwnd, GWL_STYLE);
            int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
            uint ust = (uint)style;
            uint uex = (uint)ex;

            bool lwa = GetLayeredWindowAttributes(_hwnd, out int crKey, out byte bAlpha, out uint dwFlags);
            bool perPixelAlpha = (uex & WS_EX_LAYERED) != 0
                && (!lwa || (dwFlags & (LWA_ALPHA | LWA_COLORKEY)) == 0);

            string presenter = _appWindow.Presenter?.GetType().Name ?? "none";
            bool hasCaption = (ust & WS_CAPTION) != 0;

            int corner = -1, borderColor = -1;
            bool cornerOk = DwmGetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, out corner, sizeof(int)) == 0;
            bool borderOk = DwmGetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, out borderColor, sizeof(int)) == 0;

            GetWindowRect(_hwnd, out RECT win);
            GetClientRect(_hwnd, out RECT client);
            bool extOk = DwmGetWindowAttribute(_hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT ext, Marshal.SizeOf<RECT>()) == 0;
            int shadowRight = extOk ? Math.Max(0, win.Right - ext.Right) : -1;
            int shadowBottom = extOk ? Math.Max(0, win.Bottom - ext.Bottom) : -1;

            string region = "n/a";
            IntPtr rgn = CreateRectRgn(0, 0, 0, 0);
            if (rgn != IntPtr.Zero)
            {
                int rgnType = GetWindowRgn(_hwnd, rgn);
                if (GetRgnBox(rgn, out RECT rb))
                    region = $"({rb.Left},{rb.Top},{rb.Right - rb.Left}x{rb.Bottom - rb.Top})";
                region += $" type={RgnTypeName(rgnType)}";
                DeleteObject(rgn);
            }

            Logger.Info(
                $"[P39-SURFACE] tag={tag} {context} " +
                $"hwnd=0x{_hwnd.ToInt64():X} " +
                $"style=0x{style:X} popup={(ust & WS_POPUP) != 0} child={(ust & WS_CHILD) != 0} " +
                $"caption={(ust & WS_CAPTION) != 0} thickframe={(ust & WS_THICKFRAME) != 0} " +
                $"border={(ust & WS_BORDER) != 0} dlgframe={(ust & WS_DLGFRAME) != 0} " +
                $"ex=0x{ex:X} layered={(uex & WS_EX_LAYERED) != 0} noActivate={(uex & WS_EX_NOACTIVATE) != 0} " +
                $"toolWindow={(uex & WS_EX_TOOLWINDOW) != 0} transparent={(uex & WS_EX_TRANSPARENT) != 0} " +
                $"windowRect=({win.Left},{win.Top},{win.Right - win.Left}x{win.Bottom - win.Top}) " +
                $"clientRect=({client.Left},{client.Top},{client.Right - client.Left}x{client.Bottom - client.Top}) " +
                $"extFrame=({ext.Left},{ext.Top},{ext.Right - ext.Left}x{ext.Bottom - ext.Top}) " +
                $"dwmShadow=(right={shadowRight},bottom={shadowBottom}) dwmCorner=0x{corner:X}(ok={cornerOk}) " +
                $"borderColor=0x{borderColor:X}(ok={borderOk}) " +
                $"region={region} layeredMode={LayerModeName(perPixelAlpha, lwa, dwFlags, bAlpha)} " +
                $"presenter={presenter} borderBar={hasCaption}");
        }
        catch (Exception ex)
        {
            Logger.Error("[P39-SURFACE] dump failed", ex);
        }
    }

    private static string RgnTypeName(int type) => type switch
    {
        RGN_NULLREGION => "NULL",
        RGN_SIMPLEREGION => "SIMPLE",
        RGN_COMPLEXREGION => "COMPLEX",
        _ => $"ERROR({type})",
    };

    private static string LayerModeName(bool perPixelAlpha, bool lwa, uint dwFlags, byte bAlpha)
        => perPixelAlpha
            ? "perPixelAlpha"
            : lwa
                ? $"lwa(alpha={bAlpha},flags=0x{dwFlags:X})"
                : "none";

    // ── PASS 40 (GOAL 4): HWND attribution + process window census ────────
    // Ruling out "the user's symptom may not be coming from the MainWindow
    // HWND at all": every top-level HWND this process owns is enumerated with
    // class/title/rect/exstyle/parent/owner, and any sampled screen point is
    // attributed to the exact HWND/class that owns its pixels.

    private static string P40Class(IntPtr h)
    {
        var sb = new StringBuilder(256);
        return GetClassName(h, sb, sb.Capacity) > 0 ? sb.ToString() : "(none)";
    }

    private static string P40Title(IntPtr h)
    {
        int len = GetWindowTextLength(h);
        if (len <= 0) return "(none)";
        var sb = new StringBuilder(len + 1);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string P40RectStr(IntPtr h)
        => GetWindowRect(h, out RECT r)
            ? $"({r.Left},{r.Top},{r.Right - r.Left}x{r.Bottom - r.Top})"
            : "n/a";

    /// <summary>
    /// PASS 40 (GOAL 4): census of every top-level window owned by this
    /// process. Proves whether ANY second Halo HWND exists (backdrop host,
    /// XAML island helper, stale popup, tooltip, duplicate MainWindow) that
    /// could paint the black rectangle over the desktop.
    /// </summary>
    public void LogP40WindowCensus()
    {
        try
        {
            uint pid = (uint)Environment.ProcessId;
            Logger.Info($"[P40-HWNDS] census process=Halo pid={pid} haloHwnd=0x{_hwnd.ToInt64():X}");
            EnumWindows((h, l) =>
            {
                GetWindowThreadProcessId(h, out uint wpid);
                if (wpid != pid) return true;
                int ex = (int)GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
                int style = (int)GetWindowLongPtr(h, GWL_STYLE).ToInt64();
                IntPtr owner = GetWindowLongPtr(h, GWL_HWNDPARENT);
                Logger.Info($"[P40-HWNDS] hwnd=0x{h.ToInt64():X} class={P40Class(h)} title=\"{P40Title(h)}\" " +
                            $"rect={P40RectStr(h)} style=0x{style:X} ex=0x{ex:X} " +
                            $"owner=0x{owner.ToInt64():X} parent=0x{GetParent(h).ToInt64():X} root=0x{GetAncestor(h, GA_ROOT).ToInt64():X} " +
                            $"rootOwner=0x{GetAncestor(h, GA_ROOTOWNER).ToInt64():X} visible={IsWindowVisible(h)}");
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Logger.Error("[P40-HWNDS] census failed", ex);
        }
    }

    /// <summary>
    /// PASS 41 (GOAL 3): census of every top-level AND child window owned by
    /// this process, each logged with its rect and whether it overlaps the
    /// suspicious rectangle (the detected anomalous-dark bbox). Pays particular
    /// attention to any WinUI/compositor helper HWND whose rectangle overlaps
    /// the Halo envelope — such a sibling (backdrop host, XAML island bridge,
    /// input site) can be the black rectangle's actual painter.
    /// </summary>
    public void LogP41WindowCensus(int suspX0, int suspY0, int suspX1, int suspY1)
    {
        try
        {
            uint pid = (uint)Environment.ProcessId;
            Logger.Info($"[P41-HWNDS] census process=Halo pid={pid} haloHwnd=0x{_hwnd.ToInt64():X} " +
                        $"suspiciousRect=({suspX0},{suspY0},{suspX1 - suspX0}x{suspY1 - suspY0})");

            void DumpOne(IntPtr h, string indent)
            {
                GetWindowThreadProcessId(h, out uint wpid);
                int ex = (int)GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
                int style = (int)GetWindowLongPtr(h, GWL_STYLE).ToInt64();
                IntPtr owner = GetWindowLongPtr(h, GWL_HWNDPARENT);
                bool overlaps = false;
                if (GetWindowRect(h, out RECT r))
                    overlaps = r.Left < suspX1 && r.Right > suspX0 && r.Top < suspY1 && r.Bottom > suspY0;
                Logger.Info($"[P41-HWNDS] {indent}hwnd=0x{h.ToInt64():X} class={P40Class(h)} title=\"{P40Title(h)}\" " +
                            $"rect={P40RectStr(h)} style=0x{style:X} ex=0x{ex:X} " +
                            $"owner=0x{owner.ToInt64():X} parent=0x{GetParent(h).ToInt64():X} " +
                            $"root=0x{GetAncestor(h, GA_ROOT).ToInt64():X} rootOwner=0x{GetAncestor(h, GA_ROOTOWNER).ToInt64():X} " +
                            $"pid={wpid} visible={IsWindowVisible(h)} overlapsSuspicious={overlaps}");
            }

            EnumWindows((h, l) =>
            {
                GetWindowThreadProcessId(h, out uint wpid);
                if (wpid != pid) return true;
                DumpOne(h, "TOP");
                EnumChildWindows(h, (c, cl) => { DumpOne(c, " CHILD"); return true; }, IntPtr.Zero);
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Logger.Error("[P41-HWNDS] census failed", ex);
        }
    }

    /// <summary>
    /// PASS 40 (GOAL 4): full HWND attribution for one sampled screen point —
    /// the [P40-HIT] log. Answers "which HWND owns the black pixels the user
    /// sees" at that coordinate (windowFromPoint / root / rootOwner / parent /
    /// class / title / rect / exstyle / pid).
    /// </summary>
    public void LogP40Hit(int x, int y, string tag)
    {
        try
        {
            IntPtr wfp = WindowFromPoint(new POINT { X = x, Y = y });
            uint wpid = 0;
            if (wfp != IntPtr.Zero) GetWindowThreadProcessId(wfp, out wpid);
            int ex = wfp != IntPtr.Zero ? (int)GetWindowLongPtr(wfp, GWL_EXSTYLE).ToInt64() : -1;
            IntPtr owner = wfp != IntPtr.Zero ? GetWindowLongPtr(wfp, GWL_HWNDPARENT) : IntPtr.Zero;
            bool halo = wfp == _hwnd;
            Logger.Info($"[P40-HIT] tag={tag} coord=({x},{y}) hwnd=0x{wfp.ToInt64():X} " +
                        $"class={P40Class(wfp)} title=\"{P40Title(wfp)}\" rect={P40RectStr(wfp)} " +
                        $"ex=0x{ex:X} owner=0x{owner.ToInt64():X} parent=0x{GetParent(wfp).ToInt64():X} " +
                        $"root=0x{GetAncestor(wfp, GA_ROOT).ToInt64():X} rootOwner=0x{GetAncestor(wfp, GA_ROOTOWNER).ToInt64():X} " +
                        $"pid={wpid} isHalo={halo}");
        }
        catch (Exception ex)
        {
            Logger.Error("[P40-HIT] attribution failed", ex);
        }
    }

    /// <summary>
    /// Applies WS_EX_TOOLWINDOW (hide from Alt+Tab and taskbar button strip)
    /// and WS_EX_NOACTIVATE (never steal keyboard focus from the active app).
    /// </summary>
    private void ApplyToolWindowStyle()
    {
        // Strip WS_OVERLAPPEDWINDOW and add WS_POPUP to completely disable any OS window frames/outlines
        int style = GetWindowLong(_hwnd, GWL_STYLE);
        int newStyle = (style & ~0x00CF0000) | unchecked((int)0x80000000); // 0x80000000 is WS_POPUP
        SetWindowLong(_hwnd, GWL_STYLE, newStyle);

        int current = GetWindowLong(_hwnd, GWL_EXSTYLE);
        int updated = current | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        // PASS 31 (GOAL 1): WS_EX_LAYERED is now ALWAYS applied. Two effects:
        //  1. Per-pixel alpha — DWM composites the DirectComposition surface
        //     with the XAML alpha channel, so the unpainted window surface is
        //     genuinely transparent and the desktop shows through everywhere
        //     outside the visible Halo shape (the fixed 623×691 envelope no
        //     longer clears to the opaque theme color — the persistent black
        //     surface behind the pill/dashboard, Pass 29-30). This is the only
        //     mechanism that satisfies "desktop visible outside the visible
        //     Halo shape" with the stable-HWND architecture.
        //  2. Layered windows cast no DWM drop shadow — the faint envelope
        //     rectangle (Pass 26/30 GOAL 2) is removed by the same flag.
        // Pass 30 shipped this gated behind HALO_P30_NOSHADOW=1 for a desktop
        // A/B; Pass 31 promotes it to default. HALO_NO_LAYERED=1 restores the
        // old opaque-surface behavior as an escape hatch.
        // PASS 39 (GOAL 1): MODE B (HALO_P39_NO_LAYERED=1) and MODE C
        // (HALO_P39_RAW_WINDOW=1) skip the layered style so the black rectangle
        // can be attributed: if it is a DWM drop shadow / frame for the fixed
        // envelope it disappears only when WS_EX_LAYERED is off (shadow on).
        bool p39NoLayered = Helpers.MotionDiagnostics.EnableP39NoLayered
            || Helpers.MotionDiagnostics.EnableP39RawWindow;
        if (Environment.GetEnvironmentVariable("HALO_NO_LAYERED") != "1" && !p39NoLayered)
        {
            updated |= WS_EX_LAYERED;
            Logger.Info("[WINDOW] WS_EX_LAYERED applied (per-pixel alpha: transparent window surface; no DWM shadow).");
        }
        else if (p39NoLayered)
        {
            Logger.Info("[WINDOW] WS_EX_LAYERED SKIPPED (PASS 39 MODE B/C — layered disabled for pixel-source isolation).");
        }
        SetWindowLong(_hwnd, GWL_EXSTYLE, updated);
        Logger.Info($"ApplyToolWindowStyle: style 0x{style:X} → 0x{newStyle:X}, exStyle 0x{current:X} → 0x{updated:X}");

        // PASS 38 (GOAL 1): the SetWindowLong style mutations above only fully
        // reach DWM after a SWP_FRAMECHANGED re-frame — the documented
        // requirement for changing window data via SetWindowLong ("you must
        // call SetWindowPos for the changes to take effect"). Without it DWM
        // keeps its cached non-client frame/shadow for the fixed 623×691
        // envelope rect, which is the machine-specific dark rectangle around
        // the Halo: the style bits (WS_POPUP / WS_EX_LAYERED) read correctly
        // from GetWindowLong, so every previous headless probe looked clean,
        // while the real compositor still draws the frame/shadow for the
        // window rect. The re-frame makes DWM recompute the NC area — no
        // caption, no shadow — before the first present.
        ReFrameWindow();
        LogWindowForensics("post-styles");
    }

    /// <summary>
    /// PASS 38 (GOAL 1): tells DWM to re-evaluate the non-client frame after
    /// any SetWindowLong/SetWindowLongPtr style or ownership mutation. Per the
    /// SetWindowPos docs, style changes applied with SetWindowLong do not take
    /// effect for the frame/shadow until the window is re-framed with
    /// SWP_FRAMECHANGED (which forces a WM_NCCALCSIZE regardless of size).
    /// Safe no-op when nothing needs recomputing — the flags are the canonical
    /// NOMOVE|NOSIZE|NOZORDER|FRAMECHANGED|NOACTIVATE combination.
    /// </summary>
    private void ReFrameWindow()
    {
        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED | SWP_NOACTIVATE);
    }

    // ── Global text-input activation ────────────────────────────────────────
    // The dock is WS_EX_NOACTIVATE, so clicking a TextBox focuses it inside the
    // window but the OS keeps keyboard input routed to the previously-active
    // app — text "never registers" until several clicks. The old fix wired
    // GotFocus/LostFocus to six individual boxes and raced itself (Lost of the
    // old field firing after Got of the new one restored NOACTIVATE mid-edit).
    //
    // This replaces that with ONE window-level rule derived from actual focus:
    // whenever ANY text-entry control holds XAML focus, lift WS_EX_NOACTIVATE,
    // force ourselves foreground, and keep it that way until focus moves to
    // something non-textual. Covers every current and future field, including
    // flyout content, because FocusManager events are window-global.

    private bool _textInputActive;
    private bool _globalTextInputHooked;

    /// <summary>
    /// Subscribes the window-global focus events once. Called during service
    /// construction; safe to call again.
    /// </summary>
    public void EnableGlobalTextInputActivation()
    {
        if (_globalTextInputHooked) return;
        try
        {
            Microsoft.UI.Xaml.Input.FocusManager.GettingFocus += OnGettingFocusForTextInput;
            Microsoft.UI.Xaml.Input.FocusManager.GotFocus += (_, _) => EvaluateTextInputState();
            Microsoft.UI.Xaml.Input.FocusManager.LostFocus += (_, _) => EvaluateTextInputState();
            _globalTextInputHooked = true;
            HookPointerPressedForTextActivation();
            Logger.Info("[FOCUS] Global text-input activation watcher armed (GettingFocus + PointerPressed).");
        }
        catch (Exception ex)
        {
            // Never let input hardening break startup.
            Logger.Info($"[FOCUS] watcher deferred: {ex.Message}");
        }
    }

    private void OnGettingFocusForTextInput(object? sender, Microsoft.UI.Xaml.Input.GettingFocusEventArgs e)
    {
        // Fires BEFORE focus moves — lift WS_EX_NOACTIVATE in time for the
        // pending TextBox to actually receive keyboard input on the first click.
        // Without this, the NOACTIVATE window eats the first click (no GotFocus).
        if (IsTextEntryElement(e.NewFocusedElement))
            ApplyTextInputState(true);
    }

    private void HookPointerPressedForTextActivation()
    {
        try
        {
            if (App.Window?.Content is Microsoft.UI.Xaml.UIElement root)
            {
                // Tunneling preview: fires before XAML tries to move focus, even
                // when the hit target lives inside a Flyout/Popup tree that
                // FocusManager events still cover via GettingFocus above.
                // handledEventsToo=true so we see the press even if the TextBox
                // marks it handled.
                root.AddHandler(
                    Microsoft.UI.Xaml.UIElement.PointerPressedEvent,
                    new Microsoft.UI.Xaml.Input.PointerEventHandler(OnPointerPressedForTextInput),
                    true);
            }
            else
            {
                // Content not ready yet — retry on next tick.
                _dispatcherQueue?.TryEnqueue(() => HookPointerPressedForTextActivation());
            }
        }
        catch { /* best effort */ }
    }

    private void OnPointerPressedForTextInput(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        try
        {
            var point = e.GetCurrentPoint(null).Position;
            // Hit-test the entire XAML tree (includes Popup/Flyout content via
            // FindElementsInHostCoordinates which walks all open Popups).
            var hits = Microsoft.UI.Xaml.Media.VisualTreeHelper.FindElementsInHostCoordinates(
                point, App.Window.Content);
            foreach (var el in hits)
            {
                if (IsTextEntryElement(el))
                {
                    ApplyTextInputState(true);
                    break;
                }
                // Walk up ancestors — FindElements may return inner TextBlock/Border
                // inside the TextBox template rather than the TextBox itself.
                var parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(el);
                while (parent != null)
                {
                    if (IsTextEntryElement(parent)) { ApplyTextInputState(true); return; }
                    parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(parent);
                }
            }
        }
        catch { /* hit-test can throw during teardown */ }
    }

    /// <summary>True when the focused element is any control that accepts typed input.</summary>
    private static bool IsTextEntryElement(object? focused) => focused switch
    {
        Microsoft.UI.Xaml.Controls.TextBox or
        Microsoft.UI.Xaml.Controls.AutoSuggestBox or
        Microsoft.UI.Xaml.Controls.PasswordBox or
        Microsoft.UI.Xaml.Controls.RichEditBox or
        Microsoft.UI.Xaml.Controls.NumberBox or
        Microsoft.UI.Xaml.Controls.ComboBox => true,
        _ => false
    };

    private void EvaluateTextInputState()
    {
        object? focused = null;
        try { focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(); }
        catch { /* no focus yet / teardown */ }

        // Idempotent: no-ops when the requested state already holds.
        ApplyTextInputState(IsTextEntryElement(focused));
    }

    private void ApplyTextInputState(bool active)
    {
        _textInputActive = active;
        if (_hwnd == IntPtr.Zero) return;

        int current = GetWindowLong(_hwnd, GWL_EXSTYLE);
        int updated = active
            ? (current & ~WS_EX_NOACTIVATE)
            : (current | WS_EX_NOACTIVATE);

        if (updated != current)
        {
            SetWindowLong(_hwnd, GWL_EXSTYLE, updated);
            // Pass 26: style changes can reset the DWM non-client attributes too —
            // re-assert so no shadow/border flash appears while typing.
            ReassertDwmAttributes();
            Logger.Info($"[FOCUS] TextInputActive({active}): exStyle 0x{current:X} → 0x{updated:X}");
        }

        if (active)
        {
            try { App.Window.Activate(); } catch { /* window may be closing */ }
            ForceForegroundForInput();
        }
    }

    /// <summary>
    /// Deterministic SetForegroundWindow: attaches our thread's input queue to
    /// the current foreground thread first, which satisfies the foreground-lock
    /// checks WinUI's Activate() alone can trip over.
    /// </summary>
    private void ForceForegroundForInput()
    {
        try
        {
            IntPtr fore = GetForegroundWindow();
            if (fore == _hwnd) return;
            uint curThread = GetCurrentThreadId();
            uint foreThread = GetWindowThreadProcessId(fore, out _);
            bool attached = false;
            try
            {
                if (foreThread != 0 && foreThread != curThread)
                    attached = AttachThreadInput(curThread, foreThread, true);
                SetForegroundWindow(_hwnd);
            }
            finally
            {
                if (attached) AttachThreadInput(curThread, foreThread, false);
            }
        }
        catch (Exception ex)
        {
            Logger.Info($"[FOCUS] ForceForegroundForInput failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Lifts/restores WS_EX_NOACTIVATE for text editing. Kept public: legacy
    /// per-control callers route through here and are now idempotent — the
    /// flag only flips when the requested state actually differs.
    /// </summary>
    public void SetTextInputActive(bool active)
    {
        if (_textInputActive == active) return;
        ApplyTextInputState(active);
    }

    /// <summary>
    /// Starts a 150 ms repeating timer that re-asserts HWND_TOPMOST.
    /// This is the most reliable mechanism to stay above the Windows taskbar
    /// in WinUI 3, where WinEventHook delivery to the XAML dispatcher is not
    /// guaranteed. The overhead is one Win32 call per tick (~1 µs each).
    /// </summary>
    private void StartZOrderGuard(DispatcherQueue dispatcherQueue)
    {
        // Pass 15 diagnostic: HALO_P15_NOZGUARD=1 skips the repeating timer so
        // the idle render stream can be attributed to the guard vs. other
        // sustainers. Default behavior unchanged.
        if (MotionDiagnostics.P15NoZGuard)
        {
            Logger.Info("[P15] z-order guard disabled (HALO_P15_NOZGUARD=1, diagnostic).");
            return;
        }
        _zOrderTimer?.Stop();
        _zOrderTimer = dispatcherQueue.CreateTimer();
        _zOrderTimer.Interval = TimeSpan.FromMilliseconds(150);
        _zOrderTimer.IsRepeating = true;
        // Step 4: the guard also probes for display changes (cheap — no
        // SHAppBarMessage). Gated to every 6th tick (~900 ms) so the DIP/scale
        // compare never fattens the 150 ms tick; the AppWindow.Changed scale
        // diff catches DPI changes immediately and this is only the safety net
        // for topology changes that don't move/resize the window (same-DPI
        // resolution change, primary change, monitor disconnect).
        _zOrderTimer.Tick += (_, _) =>
        {
            ForceAboveTaskbar();
            // Step 4.1 backstop: WinUI 3 can resize the HWND to the XAML content's
            // DIP size using a rasterization scale of 1.0 (a silent 0.8× shrink on
            // a 120-DPI monitor). This does not always raise AppWindow.Changed, so
            // re-assert the fixed envelope on the same cadence as the display probe.
            ReassertEnvelopeIfDrifted("z-guard watchdog");
            // Step 4.1: re-enter the deferral path while a refresh is pending.
            // The probe quiesces as soon as the scale is committed, so without
            // this the FORCE-APPLY threshold is never reached and a scale change
            // stalls until an unrelated animation settles (observed: 20s at
            // 10:39:42→10:40:02 in the user's 100% test). Re-entering here lets
            // the stall counter accumulate and FORCE-APPLY fire in ~1.5s.
            if (_refreshPending && !_isAnimating)
                RefreshDisplayGeometry("z-guard pending retry");
            if (++_displayProbeTick % 6 == 0 && DisplayGeometryChanged())
                RefreshDisplayGeometry("z-guard watchdog");
        };
        _zOrderTimer.Start();
        Logger.Info("Z-order guard timer started (150 ms).");

        // Step 3.1: a dedicated background thread mirrors the auto-hidden
        // taskbar's slide in real time at a 16 ms cadence (GetWindowRect only —
        // no SHAppBarMessage, so it cannot hang; SetWindowPos from any thread is
        // safe). A thread — not a DispatcherQueueTimer — keeps the slide ticking
        // even while the UI thread is busy, so Halo rides the taskbar's slide
        // instead of trailing/pop-popping.
        UpdateSlideAnchors();
        StartSlideThread();
    }

    /// <summary>
    /// Promotes any XAML Popup/Flyout HWNDs owned by this process to HWND_TOPMOST.
    /// DatePicker/TimePicker's calendar/time popups are separate Popup windows;
    /// the 150ms Z-order guard would otherwise push the main Halo HWND over them
    /// so they appear "behind the app". Called every guard tick and on Flyout open.
    /// </summary>
    public void PromotePopupZOrder()
    {
        try
        {
            GetWindowThreadProcessId(_hwnd, out uint mainPid);
            EnumWindows((hWnd, lParam) =>
            {
                if (hWnd == _hwnd) return true;
                if (_dropOverlay != null && hWnd == _dropOverlay.Hwnd) return true;
                if (!IsWindowVisible(hWnd)) return true;
                GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid != mainPid) return true;

                // Owned popup detection: owner chain leads back to main, or class
                // name is a XAML Popup/Flyout surface.
                IntPtr owner = GetWindowLongPtr(hWnd, GWL_HWNDPARENT);
                bool isOwned = false;
                IntPtr cur = owner;
                int depth = 0;
                while (cur != IntPtr.Zero && depth < 5)
                {
                    if (cur == _hwnd) { isOwned = true; break; }
                    cur = GetParent(cur);
                    depth++;
                }

                StringBuilder sb = new StringBuilder(260);
                GetClassName(hWnd, sb, sb.Capacity);
                string cls = sb.ToString();
                bool isPopupClass = cls.IndexOf("Popup", StringComparison.OrdinalIgnoreCase) >= 0
                    || cls.IndexOf("Flyout", StringComparison.OrdinalIgnoreCase) >= 0
                    || cls.IndexOf("Calendar", StringComparison.OrdinalIgnoreCase) >= 0;

                if (isOwned || isPopupClass)
                {
                    GetWindowRect(hWnd, out RECT rc);
                    int w = rc.Right - rc.Left;
                    int h = rc.Bottom - rc.Top;
                    if (w > 0 && h > 0 && w < 2500 && h < 2500)
                        SetWindowPos(hWnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
    }

    private void ForceAboveTaskbar()
    {
        SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

        PromotePopupZOrder();

        // PASS 53: keep the drop-target overlay directly BELOW the main HWND in
        // the topmost band (and hidden whenever the main is hidden, so no OLE
        // drop can resolve to an invisible target).
        _dropOverlay?.ReassertZOrder(_hwnd, _isHiddenCurrently);

        // Pass 26/27: SetWindowPos z-order re-asserts (and Show/Hide/Activate)
        // can reset the DWM non-client attributes. Pass 27 proved the visible
        // full-envelope rectangle was the DWM system backdrop (ignores
        // SetWindowRgn — removed in MainWindow), not the DWM shadow; these
        // re-asserts remain as cheap defensive insurance for the border/corners.
        ReassertDwmAttributes();

        // Evaluate fullscreen mode state changes — hide/show AppWindow directly so the acrylic surface is fully removed.
        // Debounced: the state must persist for FullscreenConfirmMs before acting, so transient taskbar-churn flaps
        // (IsFullscreenModeActive() flickering for a few frames) never produce a hide/show blink.
        bool isFullscreen = IsFullscreenModeActive();
        if (isFullscreen != _lastFullscreenActive)
        {
            if (_pendingFullscreen != isFullscreen)
            {
                _pendingFullscreen = isFullscreen;
                _pendingFullscreenSinceMs = _fsClock.Elapsed.TotalMilliseconds;
            }
            else if (_fsClock.Elapsed.TotalMilliseconds - _pendingFullscreenSinceMs >= FullscreenConfirmMs)
            {
                _lastFullscreenActive = isFullscreen;
                _pendingFullscreen = null;
                _isHiddenForFullscreen = isFullscreen;
                ApplyVisibilityState("fullscreen");
                FullscreenStateChanged?.Invoke(this, isFullscreen);
            }
        }
        else if (_pendingFullscreen != null)
        {
            // Signal returned to the committed state before the confirm window —
            // this was a transient flap. Drop the candidate without acting.
            _pendingFullscreen = null;
        }

        // Skip SetWindowPos when hidden — window is not visible. (Auto-hide
        // sliding + hide/show is owned by the 16 ms slide thread.)
        if (_isHiddenCurrently) return;
    }

    /// <summary>
    /// Step 3.1: dedicated background thread (16 ms cadence) that mirrors the
    /// auto-hidden taskbar in real time. GetWindowRect is a cached
    /// window-manager read (no message to the shell), so this cannot reproduce
    /// the SHAppBarMessage UI-thread hang; SetWindowPos is safe from any
    /// thread. The window is translated along the dock axis by the same offset
    /// the taskbar has slid, so Halo rides the taskbar's own slide animation —
    /// up from below on reveal, down out of view on hide — instead of popping
    /// in/out. AppWindow Show/Hide and the drop-overlay sync are marshaled to
    /// the dispatcher via <see cref="_dispatcherQueue"/>.
    /// </summary>
    private void FollowTaskbarSlideCore()
    {
        if (_isHiddenForFullscreen)   // fullscreen owns visibility
        {
            return;
        }
        if (_hwnd == IntPtr.Zero) return;

        // Read the taskbar's live on-screen rect (physical px, matching the
        // app's DPI-aware coordinate space used by SetWindowPos).
        if (_taskbarHwnd == IntPtr.Zero || !GetWindowRect(_taskbarHwnd, out RECT rc))
        {
            _taskbarHwnd = FindWindow("Shell_TrayWnd", null);
            if (_taskbarHwnd == IntPtr.Zero || !GetWindowRect(_taskbarHwnd, out rc)) return;
        }

        int fullPx = Math.Max(_slideFullPxSnapshot, _observedTaskbarFullPx);
        int thickness = _taskbarEdge is TaskbarEdge.Left or TaskbarEdge.Right
            ? Math.Max(0, Math.Min(rc.Right, _slideScreenRightPx) - Math.Max(rc.Left, _slideScreenLeftPx))
            : Math.Max(0, Math.Min(rc.Bottom, _slideScreenBottomPx) - Math.Max(rc.Top, _slideScreenTopPx));
        if (thickness >= fullPx / 2)
        {
            // Revealed (or auto-hide off): refresh the full-thickness reference
            // so the offset/hide threshold self-calibrate across DPI/taskbar
            // changes.
            _observedTaskbarFullPx = Math.Max(_observedTaskbarFullPx, thickness);
        }
        else if (thickness > 0)
        {
            _taskbarAutoHide = true;           // a sliver proves auto-hide is on
        }
        if (thickness <= 0) return;

        // Desired slide offset along the dock axis (0 = taskbar fully visible,
        // fullPx = fully tucked). Suppressed while the dashboard is expanded so
        // the in-use island is never yanked away from the pointer.
        bool expanded = App.IslandController.IsExpanded;
        int target = 0;
        if (!expanded)
        {
            target = _taskbarEdge switch
            {
                TaskbarEdge.Bottom => rc.Top - (_slideScreenBottomPx - fullPx),
                TaskbarEdge.Top => (_slideScreenTopPx + fullPx) - rc.Bottom,
                TaskbarEdge.Right => rc.Left - (_slideScreenRightPx - fullPx),
                TaskbarEdge.Left => (_slideScreenLeftPx + fullPx) - rc.Right,
            };
            target = Math.Clamp(target, 0, fullPx);
        }

        // Move toward the target by at most SlideMaxDeltaPerTick px, so even a
        // catch-up jump (expanded guard released while the taskbar was already
        // tucked) still animates smoothly instead of snapping.
        int delta = Math.Clamp(target - _slideOffsetPx, -SlideMaxDeltaPerTick, SlideMaxDeltaPerTick);
        if (delta != 0)
        {
            if (_isHiddenCurrently && thickness > SlideRevealStartThicknessPx)
            {
                // A reveal is starting: the tray has genuinely risen past the
                // sliver. Show the window with a native ShowWindow — instant
                // and thread-safe (AppWindow.Show re-inits the render surface
                // and was measured ~190 ms slow; native SW_SHOWNOACTIVATE is
                // ~µs), so the pill appears the moment the tray starts rising
                // and glides up in lockstep instead of trailing it. Re-assert
                // DWM attributes (Show resets them). NO SetWindowPos(TOPMOST)
                // here: re-entering the topmost band costs ~160-200 ms of DWM
                // work, and this thread must never block — the pill would sit
                // frozen at the tuck position until it finished (measured).
                // Topmost is restored once, on the UI thread, when the pill
                // reaches rest (see atRest block below).
                _isHiddenCurrently = false;
                _topmostReasserted = false;
                Logger.Info("[WINDOW] shown (auto-hide slide).");
                ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
                ReassertDwmAttributes();
                // Re-sync the slide's offset to the ACTUAL window displacement so
                // a drift inherited from a previous cycle (e.g. InitializeWindow
                // or another actor moved the window while off-tracking was stale)
                // is absorbed by the slide itself: the pill then lands EXACTLY on
                // the base anchor instead of a few px off. Only when the window is
                // genuinely at a tuck-like position (valid slide range), so startup
                // transients never hijack the offset.
                if (GetWindowRect(_hwnd, out RECT driftRect))
                {
                    int drift = (_taskbarEdge is TaskbarEdge.Left or TaskbarEdge.Right)
                        ? driftRect.Left - _slideBaseLeftPx
                        : driftRect.Top - _slideBaseTopPx;
                    if (drift >= 0 && drift <= _slideFullPxSnapshot)
                        _slideOffsetPx = drift;
                }
            }
            if (!MoveWindowBy(delta)) return;
            _slideOffsetPx += delta;
        }

        // Hide when the pill has slid fully out of view below the screen edge.
        bool fullyHidden = !expanded && _slideOffsetPx >= fullPx - SlideHiddenThresholdPx;
        if (fullyHidden && !_isHiddenCurrently)
        {
            _isHiddenCurrently = true;
            Logger.Info("[WINDOW] hidden (auto-hide).");
            ShowWindow(_hwnd, SW_HIDE);
        }

        // Drop overlay: stashed for the whole slide (a moving pill is not a
        // drop target), re-synced to the window's resting position on return.
        bool atRest = _slideOffsetPx == 0 && !expanded;
        if (atRest && !_isHiddenCurrently)
        {
            if (!_topmostReasserted)
            {
                // The pill is back at base after a reveal. Re-enter the topmost
                // band exactly once, off the slide thread (SetWindowPos(TOPMOST)
                // costs ~160-200 ms of DWM work on a just-shown window; running it
                // here, on the UI thread via the dispatcher, keeps the slide thread
                // unblocked). Once in the band, the 150 ms z-order guard's re-asserts
                // are fast no-ops.
                _topmostReasserted = true;
                Logger.Info("[WINDOW] topmost re-assert queued (pill at rest).");
                _dispatcherQueue?.TryEnqueue(ForceAboveTaskbar);
            }
            // Re-anchor the pill to the envelope's exact base position. The slide
            // moves the window relatively, so external shifts (startup transients,
            // DWM) can leave the base a few px off; snap once per rest so the pill
            // always settles at the dock geometry. Plain SetWindowPos (no z-order
            // change) is ~µs on the slide thread — only the TOPMOST transition is
            // slow, and that never runs here.
            if (GetWindowRect(_hwnd, out RECT baseRect)
                && (baseRect.Left != _slideBaseLeftPx || baseRect.Top != _slideBaseTopPx))
            {
                SetWindowPos(_hwnd, IntPtr.Zero, _slideBaseLeftPx, _slideBaseTopPx, 0, 0,
                    SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                // Preserve the intended envelope size (never the live rect — see MoveWindowBy).
                var intended = _intendedEnvelope;
                _lastApplied = new RectInt32(_slideBaseLeftPx, _slideBaseTopPx,
                    intended.Width, intended.Height);
                Logger.Info($"[WINDOW] re-anchored to base ({_slideBaseLeftPx},{_slideBaseTopPx}).");
            }
            // Step 4: a deferred display-change refresh becomes safe now that the
            // slide has returned to rest — run it on the UI thread exactly once
            // (the flag is cleared here, before the enqueue).
            if (_refreshPending)
            {
                _refreshPending = false;
                _dispatcherQueue?.TryEnqueue(() => RefreshDisplayGeometry("deferred (slide at rest)"));
            }
        }
        if (!atRest && !_overlayHiddenForSlide)
        {
            _overlayHiddenForSlide = true;
            var hwnd = _hwnd;
            _dispatcherQueue?.TryEnqueue(() => _dropOverlay?.ReassertZOrder(hwnd, true));
        }
        else if (atRest && _overlayHiddenForSlide)
        {
            _overlayHiddenForSlide = false;
            var hwnd = _hwnd;
            _dispatcherQueue?.TryEnqueue(() =>
            {
                _dropOverlay?.ReassertZOrder(hwnd, false);
                UpdateDropOverlayFromWindow();
            });
        }
    }

    private void StartSlideThread()
    {
        if (_slideThreadRunning) return;
        _slideThreadRunning = true;
        _slideThread = new Thread(SlideThreadLoop) { IsBackground = true, Name = "AutoHideSlide" };
        _slideThread.Start();
        Logger.Info("Auto-hide slide thread started (16 ms cadence).");
    }

    private void StopSlideThread()
    {
        _slideThreadRunning = false;
        _slideThread?.Join(500);
        _slideThread = null;
    }

    private void SlideThreadLoop()
    {
        _slideClock.Restart();
        long next = 0;
        while (_slideThreadRunning)
        {
            try { FollowTaskbarSlideCore(); }
            catch { /* a transient error must never kill the slide */ }
            next += (long)SlideTick.TotalMilliseconds;
            long elapsed = _slideClock.ElapsedMilliseconds;
            long wait = next - elapsed;
            if (wait > 0) Thread.Sleep((int)wait);
            else if (wait < -SlideMaxDeltaPerTick) next = elapsed; // resync after a stall
        }
    }

    /// <summary>
    /// Refreshes the display-geometry snapshots the slide thread reads (volatile
    /// ints — the thread never touches the struct DisplayArea or the scale
    /// directly). Called on init and whenever the DPI/display changes.
    /// </summary>
    private void UpdateSlideAnchors()
    {
        var da = _cachedDisplayArea ?? DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        _slideScreenLeftPx = da.OuterBounds.X;
        _slideScreenTopPx = da.OuterBounds.Y;
        _slideScreenRightPx = da.OuterBounds.X + da.OuterBounds.Width;
        _slideScreenBottomPx = da.OuterBounds.Y + da.OuterBounds.Height;
        _slideFullPxSnapshot = Math.Max(32, (int)Math.Round(_taskbarHeightDips * _cachedScale));
    }

    /// <summary>Moves the window by <paramref name="delta"/> px along the dock
    /// axis (y for top/bottom taskbars, x for left/right), keeping the drop
    /// overlay in lockstep (it derives its position via ClientToScreen).</summary>
    private bool MoveWindowBy(int delta)
    {
        if (!GetWindowRect(_hwnd, out RECT r)) return false;
        int x = r.Left, y = r.Top;
        if (_taskbarEdge is TaskbarEdge.Left or TaskbarEdge.Right) x += delta;
        else y += delta;
        SetWindowPos(_hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        // Keep the INTENDED envelope size, never the live rect: once WinUI 3
        // auto-shrinks the HWND to the compact pill (132x46) the live size would
        // poison _lastApplied/_intendedEnvelope and disable the drift re-assert.
        // _intendedEnvelope is copied to a local first to avoid a torn read if
        // ExecuteDisplayRefresh writes it on another thread mid-copy.
        var intended = _intendedEnvelope;
        _lastApplied = new RectInt32(x, y, intended.Width, intended.Height);
        return true;
    }

    /// <summary>
    /// Single hide/show funnel for every reason (fullscreen takeover, taskbar
    /// auto-hide). The window stays hidden until ALL reasons clear. Show() re-
    /// asserts TOPMOST + DWM attributes (both reset by Show/Hide) and unhides
    /// the drop-target overlay so OLE drops keep resolving to it.
    /// </summary>
    private void ApplyVisibilityState(string reason)
    {
        bool shouldHide = _isHiddenForFullscreen;
        if (shouldHide && !_isHiddenCurrently)
        {
            _isHiddenCurrently = true;
            Logger.Info($"[WINDOW] hidden ({reason}).");
            _appWindow.Hide();
        }
        else if (!shouldHide && _isHiddenCurrently)
        {
            _isHiddenCurrently = false;
            Logger.Info($"[WINDOW] shown ({reason}).");
            _appWindow.Show();
            // Re-assert TOPMOST after Show(), since Show() may reset Z-order
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            ReassertDwmAttributes(); // Show() can also reset the DWM frame attributes
            UpdateDropOverlayFromWindow(); // PASS 53: unhide the overlay
        }
    }

    private void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (eventType == EVENT_SYSTEM_FOREGROUND)
        {
            ForceAboveTaskbar();
        }
    }

    /// <summary>
    /// Fires on every mouse-button press system-wide (low-level hook). When the
    /// press lands outside the dock window we raise <see cref="MouseClickedOutside"/>
    /// on the UI thread so the expanded island can collapse immediately.
    /// </summary>
    private IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            if (msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN || msg == WM_MBUTTONDOWN)
            {
                if (lParam != IntPtr.Zero)
                {
                    var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    bool outsideWindowRect = !GetWindowRect(_hwnd, out RECT rect)
                        || data.pt.X < rect.Left || data.pt.X > rect.Right
                        || data.pt.Y < rect.Top || data.pt.Y > rect.Bottom;

                    _dispatcherQueue?.TryEnqueue(() =>
                    {
                        // PASS 47 (GOAL 1): a press is "outside" when it lands
                        // outside the CURRENT visible region — the actual
                        // interactive shape — never the fixed 1000x890 HWND
                        // envelope. A press on the taskbar strip below the
                        // expanded dashboard, or in the transparent envelope
                        // margins, is inside the envelope but OUTSIDE the
                        // region: it must collapse the island. The region is
                        // UI-thread state, so the classification runs inside
                        // this enqueued callback.
                        if (!outsideWindowRect && App.Window.IsPointInCurrentRegion(data.pt.X, data.pt.Y))
                            return;

                        // Pass 13 diagnostics (env-gated): confirm the outside-click reached the hook.
                        if (Helpers.MotionDiagnostics.EnableP13)
                            Logger.Info($"[P13DBG] hook outside-click at ({data.pt.X},{data.pt.Y}) winRect=({rect.Left},{rect.Top},{rect.Right - rect.Left}x{rect.Bottom - rect.Top})");

                        // Stable-window production: the per-frame SetWindowRgn
                        // updates can leave WinUI's PointerExited undelivered, so
                        // _mouseIsOver can be stuck true and block the outside-click
                        // collapse. The hook has PROVEN the pointer is outside the
                        // visible region — clear the stale hover state first.
                        App.IslandController.NotifyMouseLeave();
                        MouseClickedOutside?.Invoke(this, EventArgs.Empty);
                    });
                }
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    ~WindowService()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
        }
        if (_hWinEventHook != IntPtr.Zero)
        {
            UnhookWinEvent(_hWinEventHook);
        }
        try
        {
            _oleDropTarget?.RevokeAll();
        }
        catch
        {
            // Best-effort teardown — never throw from a finalizer.
        }
    }

    public void SetAlwaysOnTop(bool alwaysOnTop)
    {
        if (_appWindow.Presenter is OverlappedPresenter p)
            p.IsAlwaysOnTop = alwaysOnTop;
    }

    // ── Taskbar height detection ───────────────────────────────────────────

    private int ComputeTaskbarHeightDips()
    {
        var data = new APPBARDATA();
        data.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
        SHAppBarMessage(ABM_GETTASKBARPOS, ref data);

        // Auto-hide is the one legitimate reason the taskbar rect collapses to
        // a sliver. Detected explicitly (ABM_GETSTATE, not inferred from the
        // rect) so an auto-hidden taskbar is never mistaken for a broken or
        // missing one. Change-only log — never per-frame.
        bool autoHide = QueryAutoHideState();
        if (autoHide != _taskbarAutoHide)
        {
            _taskbarAutoHide = autoHide;
            Logger.Info($"Taskbar auto-hide {(autoHide ? "ENABLED" : "disabled")} (ABM_GETSTATE).");
        }

        // Only trust uEdge when the query returned a real rectangle; a failed
        // query yields a zero rect and a meaningless edge, in which case the
        // WorkArea fallback below derives the thickness geometrically from the
        // already-known _taskbarEdge.
        if (data.rc.Right > data.rc.Left && data.rc.Bottom > data.rc.Top)
        {
            _taskbarEdge = MapTaskbarEdge(data.uEdge);
            _compactLayout.Edge = _taskbarEdge;
        }

        // The strip Halo Bar lives in is measured ALONG the taskbar's dock axis:
        // a bottom/top taskbar contributes its rect HEIGHT (horizontal strip),
        // while a left/right taskbar contributes its rect WIDTH — its rect
        // spans the full screen height, and treating that as a pill height
        // would make the pill screen-height-sized.
        int taskbarPhysical = _taskbarEdge is TaskbarEdge.Left or TaskbarEdge.Right
            ? data.rc.Right - data.rc.Left
            : data.rc.Bottom - data.rc.Top;

        // Auto-hide: a collapsed sliver (thickness far below the held normal
        // thickness) is the taskbar's on-screen size only while hidden — using
        // it would shrink the pill toward the minimum and detach it. Hold the
        // last full-size thickness instead; any real full-size rect refreshes
        // the held value so the moment auto-hide is disabled (or the taskbar
        // reveals) the measured thickness is current again.
        int heldPhysical = (int)Math.Round(_lastVisibleTaskbarHeightDips * _cachedScale);
        if (_taskbarAutoHide && taskbarPhysical > 0 && taskbarPhysical < heldPhysical / 2)
        {
            taskbarPhysical = heldPhysical;
        }
        else if (taskbarPhysical > 0)
        {
            _lastVisibleTaskbarHeightDips = Math.Max(32, (int)Math.Round(taskbarPhysical / _cachedScale));
        }

        if (taskbarPhysical <= 0)
        {
            var da = _cachedDisplayArea ?? DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
            taskbarPhysical = _taskbarEdge switch
            {
                TaskbarEdge.Top => da.WorkArea.Y - da.OuterBounds.Y,
                TaskbarEdge.Left => da.WorkArea.X - da.OuterBounds.X,
                TaskbarEdge.Right => (da.OuterBounds.X + da.OuterBounds.Width) - (da.WorkArea.X + da.WorkArea.Width),
                _ => da.OuterBounds.Height - (da.WorkArea.Y + da.WorkArea.Height),
            };
            if (taskbarPhysical > 0)
                _lastVisibleTaskbarHeightDips = Math.Max(32, (int)Math.Round(taskbarPhysical / _cachedScale));
        }

        if (taskbarPhysical <= 0)
        {
            Logger.Info("ComputeTaskbarHeightDips: fallback to 48 DIPs.");
            return 48;
        }

        int dips = (int)Math.Round(taskbarPhysical / _cachedScale);
        Logger.Info($"ComputeTaskbarHeightDips (P/Invoke): uEdge={data.uEdge} edge={_taskbarEdge} autoHide={_taskbarAutoHide} {taskbarPhysical}px → {dips} DIPs.");
        return Math.Max(32, dips);
    }

    private bool QueryAutoHideState()
    {
        var data = new APPBARDATA { cbSize = Marshal.SizeOf(typeof(APPBARDATA)) };
        IntPtr state = SHAppBarMessage(ABM_GETSTATE, ref data);
        return (state.ToInt64() & ABS_AUTOHIDE) != 0;
    }

    private static TaskbarEdge MapTaskbarEdge(int uEdge) => uEdge switch
    {
        ABE_LEFT => TaskbarEdge.Left,
        ABE_TOP => TaskbarEdge.Top,
        ABE_RIGHT => TaskbarEdge.Right,
        _ => TaskbarEdge.Bottom, // ABE_BOTTOM and any unrecognized value
    };

    private TaskbarEdge ReadTaskbarEdge()
    {
        var data = new APPBARDATA { cbSize = Marshal.SizeOf(typeof(APPBARDATA)) };
        SHAppBarMessage(ABM_GETTASKBARPOS, ref data);
        return data.rc.Right > data.rc.Left && data.rc.Bottom > data.rc.Top
            ? MapTaskbarEdge(data.uEdge)
            : _taskbarEdge;
    }

    // ── Profile counters (temporary — remove after profiling).
    private int _profileFrameCount;
    private int _profileAppliedCount;
    private long _profileStartMs;
    private long _profileFirstFrameMs;

    // ── Pass 8 [MOTION-P8] forensics state (temporary instrumentation).
    // Direction of the current segment, recorded for the [WINDOW] start/complete
    // evidence logs (the stable window never changes native geometry, so the
    // segment direction is the only per-segment geometry state left).
    private string _motionLastDir = "";
    private string _animDir = "";

    // ── Pass 9 shared-progress choreography state (temporary instrumentation).
    // Initial normalized velocity of the current tween segment: 1.8 by default
    // for fresh segments (Pass 20 jitter fix — gentler start), or the
    // interrupted segment's velocity for retargets (velocity-aware reversal).
    // Always overwritten by StartSizeAnimation before OnRendering reads it.
    private double _animV0 = 1.8;
    private double _motionInterruptProgress;
    private double _motionInterruptVelocity;

    // ── Pass 10 frame-pacing forensics (temporary instrumentation).
    private readonly System.Diagnostics.Stopwatch _geomClock = new();

    // ── Pass 9 shared motion events ────────────────────────────────────────

    /// <summary>
    /// Describes one window-geometry animation segment (a retarget starts a new
    /// segment). <see cref="IsDashboardTransition"/> distinguishes real
    /// compact↔expanded profile transitions from compact-width tweaks and the
    /// legacy clipboard preview, which must not trigger content choreography.
    /// </summary>
    public sealed record MotionSegment(bool Expanding, double FromWidth, double FromHeight, double TargetWidth, double TargetHeight, bool IsDashboardTransition);

    /// <summary>Fired on the UI thread when a size-animation segment starts.</summary>
    public event Action<MotionSegment>? MotionSegmentStarted;

    /// <summary>Fired on the UI thread every animation frame with eased progress (0→1).</summary>
    public event Action<double>? MotionProgressChanged;

    // ── Pass 35 native-ease curve ──────────────────────────────────────────
    // A simple, controlled Windows-style ease-out: eased = 1 - (1-t)³
    // (easeOutCubic). Pass 33's cubic-bezier(0.16, 1.0, 0.3, 1.0) opened with
    // an initial velocity of ~6.25 (BezY1/BezX1), which read on the desktop as
    // aggressive / mechanical. easeOutCubic halves that initial burst to a
    // natural 3.0 while keeping the native-flyout feel — quick response,
    // smooth acceleration, fast reveal, gentle settle, zero overshoot and no
    // bounce. Fresh segments run this curve; retarget segments run the
    // generalized cubic seeded with the interrupted velocity (velocity-aware
    // reversal). The generalized cubic with v0 = 3.0 IS exactly easeOutCubic,
    // so interrupted chains converge on the same curve family.

    // True while the current segment runs the fresh ease-out (fresh segments).
    // Retargets (wasAnimating) run the generalized cubic seeded with the
    // interrupted velocity; _animIsFresh remembers which curve the CURRENT
    // segment uses so the next interrupt computes the exact derivative.
    private bool _animIsFresh = true;

    /// <summary>Eased progress (0→1) for wall-clock progress t∈[0,1] — easeOutCubic.</summary>
    private static double BezierEase(double t)
    {
        double u = Math.Clamp(t, 0.0, 1.0);
        double s = 1.0 - u;
        return 1.0 - s * s * s;
    }

    /// <summary>
    /// Normalized velocity d(eased)/dt of the ease-out at progress t — the
    /// interrupted-segment velocity used to seed a retarget (Pass 9).
    /// </summary>
    private static double BezierSlope(double t)
    {
        double u = Math.Clamp(t, 0.0, 1.0);
        return 3.0 * (1.0 - u) * (1.0 - u);
    }

    // ── Animation ──────────────────────────────────────────────────────────

    private void StopAnimations()
    {
        if (_isAnimating)
        {
            _isAnimating = false;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnRendering;
        }
        if (_refreshPending)
            RefreshDisplayGeometry("deferred (StopAnimations)");
    }

    /// <summary>
    /// Animates the window to a new size.
    /// Position is derived from height — the bottom edge never moves.
    /// </summary>
    public void StartSizeAnimation(int targetWidth, int targetHeight, bool dashboardTransition = false)
    {
        // Was an animation already flagged before the stale-snap guard below ran?
        // Used for [MOTION-P8] segment classification and the Pass 9
        // velocity-aware retarget.
        bool wasAnimating = _isAnimating;

        // Robustness guard: if a previous tween is still flagged as running but
        // its fixed wall-clock duration has already elapsed, the composition
        // loop must have starved on fully-deduped frames before the settle
        // condition could run (the dedupe keep-alive is an indirect
        // invalidation and is not guaranteed). Snap the stale state to its own
        // target so this retarget starts from correct geometry instead of a
        // frozen mid-animation size.
        if (_isAnimating)
        {
            long staleElapsed = Environment.TickCount64 - _animStartMs;
            double staleDuration = _animTargetHeight >= _animFromHeight ? ExpandAnimMs : CollapseAnimMs;
            if (staleElapsed >= staleDuration)
            {
                _currentWidthDip = _animTargetWidth;
                _currentHeightDip = _animTargetHeight;
                _isAnimating = false;
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnRendering;
            }
        }

        // Pass 9 velocity-aware retarget: a new segment starts with the
        // interrupted segment's normalized velocity (3(1-t)^2 for the cubic
        // ease-out), scaled by the duration ratio, instead of restarting at
        // peak velocity (3.0) — that was the reversal "whip". Fresh segments use
        // v0 = 1.8 by default (Pass 20: video-confirmed jitter fix — the 3.0
        // front-loading moved the edges 100-280 px per frame at the ~60 Hz
        // effective cadence; 1.8 cuts early steps ~40% with identical duration
        // and monotonicity). HALO_V0 overrides for A/B. Clamped to [0,3] so the
        // curve stays monotonic (no overshoot).
        double v0 = MotionDiagnostics.FreshV0;
        if (wasAnimating)
        {
            long interruptedAtMs = Environment.TickCount64 - _animStartMs; // old segment elapsed
            double oldDuration = _animTargetHeight >= _animFromHeight ? ExpandAnimMs : CollapseAnimMs;
            double tOld = Math.Clamp(interruptedAtMs / oldDuration, 0.0, 1.0);
            // Exact interrupt velocity of the ACTUAL interrupted segment, which
            // may itself have been a retarget with _animV0 < 3 (rapid chains) —
            // not the fresh ease-out derivative 3(1-t)^2. _animIsFresh selects
            // the interrupted curve's derivative: the fresh ease-out (fresh
            // segments) or the generalized cubic (retarget chains). _animV0 still
            // holds the old segment's value here; it is only overwritten below.
            double oldVel = _animIsFresh
                ? BezierSlope(tOld)
                : 3.0 * (_animV0 - 2) * tOld * tOld
                  + 2.0 * (3.0 - 2.0 * _animV0) * tOld
                  + _animV0;
            double newDuration = targetHeight >= _currentHeightDip ? ExpandAnimMs : CollapseAnimMs;
            v0 = Math.Clamp(oldVel * newDuration / oldDuration, 0.0, 3.0);
            _motionInterruptProgress = tOld;
            _motionInterruptVelocity = oldVel;
        }
        else
        {
            _motionInterruptProgress = 0;
            _motionInterruptVelocity = 0;
        }
        _animV0 = v0;
        // PASS 35: a retarget (wasAnimating) continues on the generalized cubic
        // seeded with the interrupted velocity; a fresh segment runs the
        // natural easeOutCubic.
        _animIsFresh = !wasAnimating;

        // Retarget from the CURRENT geometry: an interrupt mid-animation simply
        // re-bases the tween (no stacked/overlapping loops — the Rendering
        // subscription is created once and never duplicated).
        _animFromWidth = _currentWidthDip;
        _animFromHeight = _currentHeightDip;
        _animTargetWidth = targetWidth;
        _animTargetHeight = targetHeight;
        _animStartMs = Environment.TickCount64;

        // Pass 8 motion forensics: classify this segment (new / restarted / reversed)
        // and reset the easing-bucket sampler for it.
        bool expanding = _animTargetHeight >= _animFromHeight;
        string dir = expanding ? "expand" : "collapse";
        string oldDir = _motionLastDir;
        string segment = !wasAnimating ? "GeometryAnimationStarted"
            : (!string.IsNullOrEmpty(oldDir) && oldDir != dir
                ? "AnimationReversed"
                : "AnimationRestarted");
        Logger.Info($"[MOTION-P8] {segment} dir={dir} from={(int)Math.Round(_animFromWidth)}x{(int)Math.Round(_animFromHeight)} to={targetWidth}x{targetHeight}");
        _motionLastDir = dir;

        // Stable-window production: record the segment direction and prove the
        // HWND rect stays constant across every animation (real native writes
        // are counted via _profileAppliedCount — always 0 in the stable path).
        _animDir = dir;
        if (GetWindowRect(_hwnd, out RECT rc))
            Logger.Info($"[WINDOW] AnimationStarted dir={dir} hwnd=({rc.Left},{rc.Top},{rc.Right - rc.Left}x{rc.Bottom - rc.Top}) tMs={Environment.TickCount64}");

        // Pass 10 frame-pacing forensics: sample only real dashboard transitions
        // (same gate the VM's choreography uses) — compact width tweaks and the
        // startup 48→48 settle are skipped so the FRAME_STATS stream stays clean.
        // Any still-pending segment is flushed first.
        if (dashboardTransition && Math.Abs(targetHeight - _currentHeightDip) > 0.5)
            MotionDiagnostics.BeginSegment(dir);
        else
            MotionDiagnostics.EndSegment("skipped");

        // Pass 9 forensics: segment broadcast + reversal metrics. The content
        // choreography (MainWindowViewModel) consumes the same shared progress.
        Logger.Info($"[MOTION-P9] MotionStarted dir={dir} dashboardTransition={dashboardTransition} from={(int)Math.Round(_animFromWidth)}x{(int)Math.Round(_animFromHeight)} to={targetWidth}x{targetHeight} v0={_animV0:F2} activeAnim={(wasAnimating ? 1 : 0)} subs=1");
        if (wasAnimating && !string.IsNullOrEmpty(oldDir) && oldDir != dir)
        {
            Logger.Info($"[MOTION-P9] AnimationReversed fromDir={oldDir} toDir={dir} currentProgress={_motionInterruptProgress:F3} currentVel={_motionInterruptVelocity:F2} newInitVel={_animV0:F2} velocityDelta={_animV0 - _motionInterruptVelocity:F2}");
        }
        MotionSegmentStarted?.Invoke(new MotionSegment(expanding, _animFromWidth, _animFromHeight, _animTargetWidth, _animTargetHeight, dashboardTransition));

        // Profile counters reset per segment (a retarget starts a new segment)
        // so the settled report reflects this animation only.
        _profileFrameCount = 0;
        _profileAppliedCount = 0;
        _profileStartMs = _animStartMs;
        _profileFirstFrameMs = 0;

        Logger.Info($"[PROFILE] StartSizeAnimation → {targetWidth}×{targetHeight} ms={_profileStartMs}");

        if (!_isAnimating)
        {
            _cachedScale = GetScaleFactor();
            _cachedDisplayArea = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);

            // NOTE: the taskbar thickness is NOT re-measured here. Taskbar
            // measurement goes through SHAppBarMessage, which performs an
            // unbounded SendMessage to the shell's appbar window — that call
            // deadlocked the UI thread here (0xC000027B, ~17 s after startup)
            // whenever the shell was momentarily unable to answer, freezing the
            // first compact animation. _taskbarHeightDips / _taskbarEdge /
            // _taskbarAutoHide are already measured in InitializeWindow and are
            // correct for the first animation; mid-run re-measurement belongs to
            // the deferred DPI/display-change refresh work.
            _isAnimating = true;
            _stopwatch.Restart();
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += OnRendering;
            // Pass 11.5: keep the cadence probe AFTER the animation handler in the
            // invocation list so each probe sample carries THIS frame's animation
            // state (Anim/W/H/resize), not the stale frame N-1 values.
            MotionDiagnostics.OnAnimationSubscribed();
        }
    }

    /// <summary>
    /// Resolves a WindowProfile to its logical DIP target size at this moment.
    /// Compact geometry is stateless and owned by CompactLayoutController:
    /// width comes from its CurrentWidth, height matches the taskbar.
    /// It never depends on which widget is active, so compact→compact changes
    /// never produce a different target (SetProfile dedupes them into no-ops).
    /// </summary>
    public (int Width, int Height) ResolveProfileSize(WindowProfile profile)
    {
        switch (profile)
        {
            case WindowProfile.Collapsed:
                // Compact pill — adaptive width (controller) × taskbar height.
                double effective = _overrideCollapsedWidth.HasValue
                    ? Math.Min(_overrideCollapsedWidth.Value, _compactLayout.CurrentWidth)
                    : _compactLayout.CurrentWidth;
                return ((int)Math.Round(effective), _taskbarHeightDips);

            case WindowProfile.Expanded:
                // PASS 1 (V1 REDESIGN): expanded envelope = 620×640 dashboard
                // surface + 3 DIP left/bottom clearance (HaloGeometry — single
                // source of truth; the taskbar strip is added at init).
                return profile.ToDimensions();

            default:
                return profile.ToDimensions();
        }
    }

    /// <summary>
    /// Current compact pill dimensions in DIPs (adaptive width from the
    /// controller × live taskbar height). Exposed for the legacy ClipboardWidget
    /// preview collapse; the only caller.
    /// </summary>
    public (int Width, int Height) CompactSize => ResolveProfileSize(WindowProfile.Collapsed);

    /// <summary>The measured taskbar strip height in DIPs — the stable window's
    /// pill strip, consumed by MainWindow's visual stage.</summary>
    public int TaskbarHeightDips => _taskbarHeightDips;

    /// <summary>
    /// Animates to a predefined WindowProfile using real taskbar-relative dimensions.
    /// IslandController is the only permitted caller.
    /// Deduplicates on the resolved target size, so repeated calls with the same
    /// profile (e.g. a compact→compact content change) are no-ops — the window
    /// geometry never changes for compact widget switches.
    /// </summary>
    public void SetProfile(WindowProfile profile)
    {
        _currentProfile = profile;
        var (width, height) = ResolveProfileSize(profile);

        if (_lastProfileTarget is (int lastW, int lastH) && lastW == width && lastH == height)
            return;

        _lastProfileTarget = (width, height);
        Logger.Info($"[PROFILE] SetProfile({profile}) → ({width}×{height}) ms={Environment.TickCount64}");
        // Profile transitions are dashboard transitions: the content choreography
        // (pill ↔ dashboard crossfade) runs only for these, not for compact-width
        // tweaks or the legacy clipboard preview.
        StartSizeAnimation(width, height, dashboardTransition: true);
    }

    /// <summary>
    /// Consumes the controller's width announcement. Applies the new compact
    /// width only while the window is in the compact profile — an expanded
    /// dashboard keeps its size, and the new width is picked up on collapse.
    /// Animate once and keep the dedupe target in sync so later SetProfile
    /// calls don't re-animate to a stale width.
    /// </summary>
    private void OnCompactWidthChanged(object? sender, double newWidth)
    {
        if (_currentProfile != WindowProfile.Collapsed) return;

        int width = (int)Math.Round(newWidth);
        StartSizeAnimation(width, _taskbarHeightDips);
        _lastProfileTarget = (width, _taskbarHeightDips);
    }

    // ── Rendering loop ─────────────────────────────────────────────────────

    private void OnRendering(object? sender, object e)
    {
        double dt = _stopwatch.Elapsed.TotalSeconds;
        _stopwatch.Restart();

        if (dt > 0.03) dt = 0.03;
        if (dt <= 0) return;

        _profileFrameCount++;
        long now = Environment.TickCount64;

        if (_profileFirstFrameMs == 0)
        {
            _profileFirstFrameMs = now;
            Logger.Info($"[PROFILE] Rendering first frame: {now} gapFromStart={now - _profileStartMs}ms dt={dt * 1000:F1}ms");
        }

        // Deterministic fixed-duration eased tween, evaluated against
        // wall-clock elapsed time since StartSizeAnimation (or the last retarget).
        // The animation therefore always ends at the target (260 ms expand /
        // 220 ms collapse — Pass 34) — it cannot linger for seconds due to
        // spring convergence.
        double elapsed = now - _animStartMs;
        double duration = _animTargetHeight >= _animFromHeight ? ExpandAnimMs : CollapseAnimMs;
        double t = Math.Clamp(elapsed / duration, 0.0, 1.0);
        // PASS 35 (fresh segments): the simple Windows-style easeOutCubic
        // 1-(1-t)³ — quick response, smooth acceleration, fast reveal, gentle
        // settle, no overshoot (replaces Pass 33's aggressive cubic-bezier
        // (0.16, 1.0, 0.3, 1.0)). Retarget segments keep the generalized cubic
        // and start at the interrupted velocity instead of a fresh spike
        // (Pass 9 velocity-aware reversal).
        double eased = _animIsFresh
            ? BezierEase(t)
            : (_animV0 - 2) * t * t * t + (3 - 2 * _animV0) * t * t + _animV0 * t;

        _currentWidthDip = _animFromWidth + (_animTargetWidth - _animFromWidth) * eased;
        _currentHeightDip = _animFromHeight + (_animTargetHeight - _animFromHeight) * eased;

        int rawW = (int)Math.Round(_currentWidthDip * _cachedScale);
        int rawH = (int)Math.Round(_currentHeightDip * _cachedScale);
        int finalW = (int)Math.Round(_animTargetWidth * _cachedScale);
        int finalH = (int)Math.Round(_animTargetHeight * _cachedScale);

        // Pass 11.5: publish per-frame state for the cadence probe (animation
        // on, current logical window size).
        MotionDiagnostics.AnimatingFlag = true;
        MotionDiagnostics.WinWFlag = rawW;
        MotionDiagnostics.WinHFlag = rawH;

        // Settle when the tween is complete OR the rounded rect has visually
        // reached the target. Ease-out flattens the tail, so waiting for
        // sub-pixel convergence is what let the old spring stall for seconds.
        // Settling early also guarantees the settle frame itself runs, keeping
        // the compositor producing frames until we unsubscribe.
        if (t >= 1.0 || (rawW == finalW && rawH == finalH))
        {
            // Pass 13: classify the settled state for the REGION log (uses the
            // actual OS rect via GetWindowRect, not the requested geometry).
            // Label by FINAL height vs taskbar height — a compact-width
            // adaptation settles at taskbar height and must read "collapsed",
            // not "expanded" (from==target height would fool a >= comparison).
            bool settledExpanding = _animTargetHeight > _taskbarHeightDips + 1;

            _currentWidthDip = _animTargetWidth;
            _currentHeightDip = _animTargetHeight;
            var finalPos = GetAnchoredPosition(finalW, finalH);

            ApplyGeometry(finalPos.X, finalPos.Y, finalW, finalH, "Settle");
            _isAnimating = false;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnRendering;
            if (_refreshPending)
                RefreshDisplayGeometry("deferred (animation settled)");
            Logger.Info($"[PROFILE] Animation settled: frames={_profileFrameCount} applied={_profileAppliedCount} duration={now - _profileStartMs}ms");
            Logger.Info($"[MOTION-P8] GeometryAnimationCompleted durationMs={now - _profileStartMs} frames={_profileFrameCount} applied={_profileAppliedCount}");
            // Force the content choreography to its terminal state — the eased
            // value can settle below 1.0 on the early rounded-rect settle.
            MotionProgressChanged?.Invoke(1.0);
            int targetPxW = (int)Math.Round(_animTargetWidth * _cachedScale);
            int targetPxH = (int)Math.Round(_animTargetHeight * _cachedScale);
            Logger.Info($"[MOTION-P9] MotionCompleted finalPx={finalW}x{finalH} targetPx={targetPxW}x{targetPxH} durationMs={now - _profileStartMs}");
            // Pass 13: report the settled rectangle and its taskbar overlap
            // (compact vs expanded overlap are reported separately by state).
            if (MotionDiagnostics.EnableP13)
                LogP13Region(settledExpanding ? "expanded" : "collapsed");
            // Stable-window production evidence: the HWND rect is unchanged and
            // no native geometry write ran during the segment
            // (_profileAppliedCount counts only real MoveAndResize calls — 0 in
            // the stable path).
            string hwndStr = GetWindowRect(_hwnd, out RECT rc)
                ? $"({rc.Left},{rc.Top},{rc.Right - rc.Left}x{rc.Bottom - rc.Top})"
                : "unknown";
            Logger.Info($"[WINDOW] AnimationCompleted dir={_animDir} nativeWrites={_profileAppliedCount} " +
                        $"hwnd={hwndStr} durationMs={now - _profileStartMs} tMs={Environment.TickCount64}");
            // Pass 11.5: animation ended — expose the static state to the probe.
            MotionDiagnostics.AnimatingFlag = false;
            MotionDiagnostics.WinWFlag = finalW;
            MotionDiagnostics.WinHFlag = finalH;
            MotionDiagnostics.EndSegment("settled");
            return;
        }

        // Pass 9: broadcast the shared eased progress to the content choreography.
        MotionProgressChanged?.Invoke(eased);

        if (_profileFrameCount % 10 == 0)
            Logger.Info($"[PROFILE] Rendering frame {_profileFrameCount}: ms={now} dt={dt * 1000:F1}ms");

        // Stable-window production: the HWND never changes — record the fixed
        // rect into the P10 ring and no-op the geometry write (the
        // clip/translate/region choreography in MainWindow drives the visual,
        // phase-locked to this shared progress).
        MotionDiagnostics.RecordFrame(now, _animStartMs, t, eased,
            _lastApplied.X, _lastApplied.Y, _lastApplied.Width, _lastApplied.Height,
            _lastApplied.Width, _lastApplied.Height);
        ApplyGeometry(_lastApplied.X, _lastApplied.Y, _lastApplied.Width, _lastApplied.Height, "Frame");
    }

    // ── Anchoring ──────────────────────────────────────────────────────────

    /// <summary>
    /// Pins the window's bottom edge to the screen bottom or taskbar top depending on profile state.
    /// As height grows (expansion), the window rises upward and clears the taskbar.
    /// X is owned by CompactLayoutController (<see cref="HaloX"/>), so the pill
    /// always starts in the free zone, right of the reserved cluster.
    /// </summary>
    private PointInt32 GetAnchoredPosition(int rawWidthPhysical, int rawHeightPhysical)
    {
        var da = _cachedDisplayArea ?? DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        double scale = _cachedScale;

        int x = da.WorkArea.X + (int)Math.Round(_compactLayout.HaloX * scale);

        // A top-docked taskbar turns the anchor edge upside down: instead of
        // pinning the window bottom to the screen bottom (bottom/left/right
        // taskbars), hang it from the work area's TOP edge so the dashboard sits
        // coherently just below the top taskbar and the pill is never
        // bottom-anchored.
        if (_taskbarEdge == TaskbarEdge.Top)
            return new PointInt32(x, da.WorkArea.Y);

        double currentHeightDips = rawHeightPhysical / scale;
        double collapsedHeight = _taskbarHeightDips;
        // PASS 1: expanded envelope height (640 dashboard + 3 clearance) — the
        // tween target SetProfile animates to, so progress reaches 1.0 exactly
        // at the expanded size.
        double expandedHeight = HaloGeometry.ExpandedEnvelopeHeightDip;

        double progress = 0;
        if (expandedHeight > collapsedHeight)
        {
            progress = (currentHeightDips - collapsedHeight) / (expandedHeight - collapsedHeight);
            if (progress < 0) progress = 0;
            if (progress > 1) progress = 1;
        }

        double bottomOffsetDips = progress * _taskbarHeightDips;

        int screenBottom = da.OuterBounds.Y + da.OuterBounds.Height;
        int y = screenBottom - rawHeightPhysical - (int)Math.Round(bottomOffsetDips * scale);

        return new PointInt32(x, y);
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    /// <summary>
    /// The single funnel for every window geometry write. Position and size are
    /// always handed to the OS together in one MoveAndResize, so X and width can
    /// never diverge. X always comes from the controller's HaloX via
    /// <see cref="GetAnchoredPosition"/> — the [MOVE] log makes any path that
    /// bypasses it immediately visible (haloX would not equal finalX).
    /// </summary>
    private void ApplyGeometry(int x, int y, int widthPx, int heightPx, string origin)
    {
        // Pass 13 diagnostic: the ONLY changed quantity — displace the final Y by
        // the configured offset (physical px). No-op with the default offset.
        y += _p13OffsetPx;

        // Pass 10: time the geometry application path so the ring stats carry
        // the (no-op) sync cost of this write.
        bool sampling = MotionDiagnostics.IsSampling;
        if (sampling) _geomClock.Restart();

        // Stable-window production: the HWND is pre-sized once at init and must
        // NEVER change — every geometry write is a no-op (the visual stage is
        // driven by the clip/translate/region choreography in MainWindow).
        // While animating, InvalidateArrange keeps the composition loop alive
        // until the tween settles. _profileAppliedCount (the real native-write
        // counter) is therefore never incremented here — the settle log reports
        // nativeWrites=0 as the stable-path assertion.
        if (_isAnimating)
        {
            try
            {
                _window.Content.InvalidateArrange();
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // Window closed during teardown (the last Rendering tick raced
                // the close) — stop the render loop so it cannot throw again.
                StopAnimations();
            }
        }
        MotionDiagnostics.RecordGeometryCall(sampling ? _geomClock.Elapsed.TotalMilliseconds : 0, false, 0);
    }        // Pass 13 diagnostic: report whether the actual HWND rectangle overlaps
        // the taskbar strip at this moment (computed from real rects — never
        // inferred from the offset switch). Taskbar rect via the same
        // SHAppBarMessage source used by ComputeTaskbarHeightDips.
        private void LogP13Region(string state)
        {
            if (!MotionDiagnostics.EnableP13) return;
            if (!GetWindowRect(_hwnd, out RECT rc)) return;
            var data = new APPBARDATA { cbSize = Marshal.SizeOf(typeof(APPBARDATA)) };
            SHAppBarMessage(ABM_GETTASKBARPOS, ref data);
            bool overlaps = rc.Bottom > data.rc.Top && rc.Top < data.rc.Bottom;
            Logger.Info(
                $"[MOTION-P13] REGION state={state} " +
                $"hwndX={rc.Left} hwndY={rc.Top} hwndW={rc.Right - rc.Left} hwndH={rc.Bottom - rc.Top} " +
                $"taskbarTop={data.rc.Top} taskbarBottom={data.rc.Bottom} overlapsTaskbar={overlaps} " +
                $"offset={MotionDiagnostics.PositionYOffsetDips}");
        }

        private double GetScaleFactor()
        {
            // Use the MONITOR's actual DPI, not the window's possibly-lagging
            // rasterization scale. At a startup / scale-change the window's own
            // DPI can momentarily read 96 (scale 1.0) while the monitor is
            // already at 120 — that made every envelope computation land at
            // scale 1.0 and pushed the pill "bit down" on 125%<->100%
            // transitions (the HWND silently became the 100%-physical size).
            // The monitor DPI is stable, so _intendedEnvelope is always correct
            // and ReassertEnvelopeIfDrifted can bounce any WinUI auto-resize.
            IntPtr mon = MonitorFromWindow(_hwnd, MONITOR_DEFAULTTONEAREST);
            if (mon != IntPtr.Zero
                && GetDpiForMonitor(mon, MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY) == 0
                && dpiY > 0)
            {
                return dpiY / 96.0;
            }
            uint dpi = GetDpiForWindow(_hwnd);
            return dpi / 96.0;
        }

    /// <summary>
    /// Reads an optional env override for an animation duration (ms), clamped to
    /// a sane range. Pass 26 A/B: HALO_P26_EXPAND_MS / HALO_P26_COLLAPSE_MS.
    /// </summary>
    private static double ParseDurationMs(string envName, double fallback)
    {
        string? raw = Environment.GetEnvironmentVariable(envName);
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        if (double.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double ms)
            && ms >= 50 && ms <= 2000)
            return ms;
        return fallback;
    }

    // Shell UI host processes that own full-screen borderless overlays
    // (Start, Search, Widgets, taskbar flyouts). These must never be treated
    // as fullscreen, even though their windows cover the monitor.
    private static readonly string[] ShellHostProcesses =
    {
        "explorer",
        "StartMenuExperienceHost",
        "SearchHost",
        "Widgets",
        "ShellExperienceHost",
    };

    // Shell-host check cache: the z-order guard runs IsFullscreenModeActive every
    // 150 ms, and the common case (any app window in the foreground) reaches
    // IsShellHostWindow — a Process.GetProcessById().ProcessName query that used
    // to allocate a Process object every single tick. Re-query at most once per
    // second per PID; a recycled PID within the TTL only delays a classification
    // by ≤1 s, which is invisible to the debounced fullscreen logic.
    private uint _shellHostPid;
    private bool _shellHostResult;
    private long _shellHostCheckedAtMs = long.MinValue;
    private static readonly long ShellHostCheckTtlMs = 1000;

    private bool IsShellHostWindow(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return false;

        long now = _fsClock.ElapsedMilliseconds;
        if (pid == _shellHostPid && now - _shellHostCheckedAtMs < ShellHostCheckTtlMs)
        {
            return _shellHostResult;
        }

        _shellHostResult = false;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            foreach (string name in ShellHostProcesses)
            {
                if (string.Equals(process.ProcessName, name, StringComparison.OrdinalIgnoreCase))
                {
                    _shellHostResult = true;
                    break;
                }
            }
        }
        catch (ArgumentException)
        {
            // Process already exited — not a shell host.
        }
        _shellHostPid = pid;
        _shellHostCheckedAtMs = now;
        return _shellHostResult;
    }

    private bool IsFullscreenModeActive()
    {
        // 1. Check user notification state (direct system signal for gaming/presentations)
        int hr = SHQueryUserNotificationState(out int qState);
        if (hr == 0) // S_OK
        {
            if (qState == QUNS_RUNNING_D3D_FULL_SCREEN || qState == QUNS_PRESENTATION_MODE)
            {
                return true;
            }
        }

        // 2. Fallback check for borderless windowed fullscreen (e.g. browser video)
        IntPtr fgHwnd = GetForegroundWindow();
        if (fgHwnd != IntPtr.Zero)
        {
            // Never treat the taskbar, desktop, or Explorer's shell UI as
            // fullscreen. Explorer's XAML islands (XamlExplorerHostIslandWindow)
            // cover the monitor and have no caption, so without this check the
            // pill would hide whenever Start/Search/Widgets/taskbar overlays take
            // foreground — the visible hide/show blink during taskbar churn.
            StringBuilder sb = new StringBuilder(256);
            GetClassName(fgHwnd, sb, sb.Capacity);
            string className = sb.ToString();
            if (className == "Shell_TrayWnd" || className == "Progman" || className == "WorkerW"
                || className == "XamlExplorerHostIslandWindow" || IsShellHostWindow(fgHwnd))
            {
                return false;
            }

            IntPtr hMonitor = MonitorFromWindow(fgHwnd, MONITOR_DEFAULTTONEAREST);
            if (hMonitor != IntPtr.Zero)
            {
                var mi = new MONITORINFO();
                mi.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
                if (GetMonitorInfo(hMonitor, ref mi))
                {
                    if (GetWindowRect(fgHwnd, out RECT fgRect))
                    {
                        bool matchOrExceed = fgRect.Left <= mi.rcMonitor.Left &&
                                             fgRect.Top <= mi.rcMonitor.Top &&
                                             fgRect.Right >= mi.rcMonitor.Right &&
                                             fgRect.Bottom >= mi.rcMonitor.Bottom;
                        if (matchOrExceed)
                        {
                            int style = GetWindowLong(fgHwnd, -16); // GWL_STYLE = -16
                            // WS_CAPTION = 0x00C00000. If WS_CAPTION is missing, it is borderless.
                            bool hasNoCaption = (style & 0x00C00000) == 0;
                            if (hasNoCaption)
                            {
                                return true;
                            }
                        }
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// PASS 53: dedicated native drop-target overlay (GOAL 2 root-cause fix).
    ///
    /// The layered main Halo HWND has an all-alpha-0 redirection surface, so
    /// the native hit-test (and therefore OLE's drop-target lookup) skips it
    /// AND its DesktopChildSiteBridge child at the pill — drags resolve to
    /// Shell_TrayWnd and the registered IDropTarget never fires (Pass 49/50/52
    /// forensics; CLEAR_LAYERED proved the downstream chain works).
    ///
    /// This overlay is a separate raw top-level window: layered with uniform
    /// alpha=1 it is visually invisible (1/255) yet nonzero-alpha, so
    /// WindowFromPoint at the pill resolves to it and OLE consults its
    /// registered target. It is kept directly BELOW the main HWND so pointer
    /// input continues to reach the pill exactly as it does today (click-to-
    /// expand unaffected), and it is region-clipped to the live SetWindowRgn
    /// shape so only the pill (and the shelf region it grows into during a
    /// drag) is ever a drop target — never the envelope, dashboard, or taskbar.
    /// </summary>
    private sealed class PillDropOverlay
    {
        // The single live overlay, reachable from the native WndProc.
        private static PillDropOverlay? _live;

        // Rooted for the process lifetime so the unmanaged class registration
        // always has a valid callback pointer.
        private static readonly WndProcDelegate WndProcStub = WndProc;

        private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case WM_MOUSEACTIVATE:
                    return (IntPtr)MA_NOACTIVATE; // never steal activation
                case WM_ERASEBKGND:
                    return (IntPtr)1; // invisible window paints nothing
                case WM_LBUTTONDOWN:
                    // Safety net: the overlay sits BELOW the main HWND so input
                    // is expected to keep reaching the pill (island input). If a
                    // click ever lands here instead, preserve click-to-expand.
                    try { App.IslandController.NotifyIslandClick(); } catch { }
                    return IntPtr.Zero;
                default:
                    return DefWindowProcW(hWnd, msg, wParam, lParam);
            }
        }

        private readonly IntPtr _hwnd;
        private readonly IntPtr _mainHwnd;
        private int _lastX = int.MinValue, _lastY = int.MinValue, _lastW, _lastH;
        private bool _lastShown;

        public IntPtr Hwnd => _hwnd;

        private PillDropOverlay(IntPtr hwnd, IntPtr mainHwnd)
        {
            _hwnd = hwnd;
            _mainHwnd = mainHwnd;
        }

        public static PillDropOverlay? Create(IntPtr mainHwnd)
        {
            try
            {
                if (_live != null) return _live;

                IntPtr hInstance = GetModuleHandleW(null);
                var cls = new WNDCLASSW
                {
                    style = 0,
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(WndProcStub),
                    cbWndExtra = 0,
                    hInstance = hInstance,
                    hbrBackground = IntPtr.Zero,
                    lpszClassName = DropOverlayClass,
                };
                ushort classAtom = RegisterClassW(ref cls);
                if (classAtom == 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != 1410) // ERROR_CLASS_ALREADY_EXISTS — fine, reused
                        Logger.Info($"[DROP-OVERLAY] RegisterClassW error={err}");
                }

                IntPtr hwnd = CreateWindowExW(
                    WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST,
                    DropOverlayClass, "",
                    WS_POPUP,
                    0, 0, 10, 10,
                    IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
                if (hwnd == IntPtr.Zero)
                {
                    Logger.Error($"[DROP-OVERLAY] CreateWindowExW failed error={Marshal.GetLastWin32Error()}");
                    return null;
                }

                // Uniform alpha=1: invisible (1/255) but hit-testable (alpha>0).
                SetLayeredWindowAttributes(hwnd, 0, 1, LWA_ALPHA);

                _live = new PillDropOverlay(hwnd, mainHwnd);
                Logger.Info($"[DROP-OVERLAY] created hwnd=0x{hwnd.ToInt64():X} class={DropOverlayClass}");
                return _live;
            }
            catch (Exception ex)
            {
                Logger.Error("[DROP-OVERLAY] create failed", ex);
                return null;
            }
        }

        /// <summary>Mirror the live SetWindowRgn rect (client px). Shown only
        /// while the pill is the collapsed (or drag-grown) shape, hidden with
        /// the main HWND during fullscreen, and clipped to the pill radius so
        /// only the interactive shape is a drop target.</summary>
        public void Update(int regX, int regY, int regW, int regH, bool visible)
        {
            if (_hwnd == IntPtr.Zero) return;
            if (!visible)
            {
                if (_lastShown)
                {
                    _lastShown = false;
                    ShowWindow(_hwnd, SW_HIDE);
                }
                return;
            }

            POINT origin = new() { X = regX, Y = regY };
            if (!ClientToScreen(_mainHwnd, ref origin)) return;
            int x = origin.X, y = origin.Y, w = regW, h = regH;
            if (w < 1 || h < 1) return;

            if (_lastShown && x == _lastX && y == _lastY && w == _lastW && h == _lastH)
                return; // no geometry change — already positioned & visible

            _lastX = x; _lastY = y; _lastW = w; _lastH = h; _lastShown = true;

            // Position and pin z-order directly below the main HWND so the pill
            // still receives pointer input (layered main = alpha-0, hit-test
            // skips it; the overlay is the hit-testable layer under it).
            SetWindowPos(_hwnd, _mainHwnd, x, y, w, h, SWP_NOACTIVATE);

            double scale = GetDpiForWindow(_mainHwnd) / 96.0;
            int rad = (int)Math.Round(DropOverlayRegionRadiusDip * scale);
            IntPtr hrgn = CreateRoundRectRgn(0, 0, w, h, rad, rad);
            if (hrgn != IntPtr.Zero)
            {
                if (!SetWindowRgn(_hwnd, hrgn, true))
                    DeleteObject(hrgn);
            }

            if (!IsWindowVisible(_hwnd))
                ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
        }

        /// <summary>Z-order guard (150 ms tick): keep the overlay adjacent below
        /// the main HWND, and mirror the main window's fullscreen hide.</summary>
        public void ReassertZOrder(IntPtr mainHwnd, bool hidden)
        {
            if (_hwnd == IntPtr.Zero) return;
            if (hidden)
            {
                if (_lastShown)
                {
                    _lastShown = false;
                    ShowWindow(_hwnd, SW_HIDE);
                }
                return;
            }
            if (!_lastShown) return; // Update() owns showing
            SetWindowPos(_hwnd, mainHwnd, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }
}
