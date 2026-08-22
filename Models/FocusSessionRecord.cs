using System;

namespace DynamicIsland.Models;

/// <summary>
/// STEP 6 (V1.1): one RECORDED run of the focus timer — distinct from
/// <see cref="FocusSession"/>, which is a named duration PRESET. A record is
/// written exactly once per run, at its terminal event:
///   - Completed=true  → the countdown reached 00:00 naturally.
///   - Completed=false → interrupted (user pressed Reset mid-run).
/// Pausing is NOT terminal; resumes within one run keep the original record.
/// </summary>
public class FocusSessionRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Preset name the timer was running (existing metadata — no separate category taxonomy exists).</summary>
    public string SessionName { get; set; } = "Focus";

    public DateTime StartedAtUtc { get; set; }

    public DateTime EndedAtUtc { get; set; }

    /// <summary>Actual focused seconds (planned duration when completed; elapsed when interrupted).</summary>
    public int DurationSeconds { get; set; }

    public bool Completed { get; set; }

    // STEP 6.7/6.14 (V1.1): optional run label ("Writing ch. 3") shown as the
    // primary line in Recent Sessions, and the preset's category at record time
    // (stats category chart groups by Category ?? SessionName).
    public string? Label { get; set; }
    public string? Category { get; set; }
}
