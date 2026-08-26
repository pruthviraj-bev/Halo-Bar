using System;
using System.Collections.Generic;

namespace DynamicIsland.Services;

/// <summary>
/// One counted stretch of foreground usage for a single application.
///
/// Timezone contract: StartTime/EndTime are LOCAL WALL-CLOCK values (no
/// offsets, no UTC conversion anywhere in the pipeline). Every query
/// (Today / 7D / 30D) compares against DateTime.Today / DateTime.Now, which
/// are the same local wall clock — so persistence and queries can never
/// disagree about what "today" means.
/// </summary>
public sealed class UsageRecord
{
    /// <summary>Grouping key — lowercase process name without extension ("chrome").</summary>
    public string AppId { get; set; } = "";

    /// <summary>Process name as resolved from the executable path.</summary>
    public string ProcessName { get; set; } = "";

    /// <summary>Friendly display name. V1 = ProcessName; reserved for later.</summary>
    public string DisplayName { get; set; } = "";

    public DateTime StartTime { get; set; }

    /// <summary>Last counted moment. May be earlier than StartTime + Duration
    /// when idle stretches were excluded from the accumulation.</summary>
    public DateTime EndTime { get; set; }

    /// <summary>Accumulated foreground seconds. Additive — frozen gaps
    /// (idle, no-foreground, ignored app) are intentionally excluded, so
    /// Duration can be shorter than EndTime − StartTime.</summary>
    public double DurationSeconds { get; set; }

    /// <summary>Reserved for Pass 6 (browser website tracking). Always null in V1.</summary>
    public string? WebsiteDomain { get; set; }

    /// <summary>Extracted app icon (set by the icon cache, not persisted).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Microsoft.UI.Xaml.Media.ImageSource? Icon { get; set; }
}

/// <summary>Persisted envelope for usage.json.</summary>
public sealed class UsageSnapshot
{
    public int Version { get; set; } = 1;

    public List<UsageRecord> Records { get; set; } = new();

    /// <summary>
    /// The session that was still open when the snapshot was written.
    /// Flushed every 60 s so a hard kill loses at most one minute. On the
    /// next start it is committed AS-IS (its persisted EndTime stands) —
    /// time while Halo Bar was closed is never invented.
    /// </summary>
    public UsageRecord? OpenSession { get; set; }
}
