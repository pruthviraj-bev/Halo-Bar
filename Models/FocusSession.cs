namespace DynamicIsland.Models;

public class FocusSession
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = "Focus";
    public int DurationSeconds { get; set; } = 1500;

    // STEP 6.1 (V1.1 focus improvements): optional pomodoro break — when set
    // (>0), completing a run auto-starts a break of this length, then chains
    // back into a fresh work run. Null/0 = plain timer (no chaining).
    public int? BreakSeconds { get; set; }

    // STEP 6.14: optional category — feeds the Stats "Time by Category" chart
    // with a real taxonomy instead of reusing the preset name. Null falls back
    // to Name for older presets.
    public string? Category { get; set; }
}
