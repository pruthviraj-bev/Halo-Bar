namespace DynamicIsland.Services;

/// <summary>
/// Taskbar dock edge — the orientation every geometry decision depends on.
/// Mirrors the Win32 <c>APPBARDATA.uEdge</c> values read from
/// <c>SHAppBarMessage(ABM_GETTASKBARPOS)</c> (ABE_LEFT=0, ABE_TOP=1,
/// ABE_RIGHT=2, ABE_BOTTOM=3). Windows 11 only offers bottom/top, but
/// left/right are supported for compatibility with older layouts.
/// </summary>
public enum TaskbarEdge
{
    /// <summary>Taskbar docked to the bottom of the screen (the common case).</summary>
    Bottom,

    /// <summary>Taskbar docked to the top of the screen.</summary>
    Top,

    /// <summary>Taskbar docked to the left of the screen (vertical taskbar).</summary>
    Left,

    /// <summary>Taskbar docked to the right of the screen (vertical taskbar).</summary>
    Right,
}

/// <summary>
/// Raw taskbar measurements consumed by <see cref="IAnchorStrategy"/>. All
/// values are in DIPs, converted from physical pixels by
/// CompactLayoutController using the shared Scale. Pure data — no behavior.
/// </summary>
/// <param name="AppStripLeft">Left edge of the app-button strip (MSTaskSwWClass / ReBarWindow32, equal in the current layout) in DIPs — the single, stable boundary a left-anchored (X=0) pill must stay left of. For vertical (left/right) taskbars this is the work-area's right edge in DIPs instead.</param>
/// <param name="Edge">Taskbar dock edge that produced this measurement.</param>
public readonly record struct TaskbarSnapshot(double AppStripLeft, TaskbarEdge Edge = TaskbarEdge.Bottom);
