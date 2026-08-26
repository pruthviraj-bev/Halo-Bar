using System;
using System.Collections.Generic;

namespace DynamicIsland.Services;

/// <summary>
/// Aggregated website usage for ONE local day + domain + browser.
/// This is usage analytics — never a browsing-history event stream:
/// no URLs, no paths, no query strings, no page titles.
/// Local wall time semantics, same contract as UsageRecord.
/// </summary>
public sealed class WebsiteRecord
{
    /// <summary>Normalized host, e.g. "youtube.com" (lowercase, no "www.").</summary>
    public string Domain { get; set; } = "";

    /// <summary>Browser app id the time was attributed to ("chrome", "msedge", …).</summary>
    public string Browser { get; set; } = "";

    /// <summary>Local date the time belongs to (date part only).</summary>
    public DateTime Date { get; set; }

    public double DurationSeconds { get; set; }

    public DateTime LastActive { get; set; }
}

/// <summary>Persisted envelope for website-usage.json.</summary>
public sealed class WebsiteUsageSnapshot
{
    public int Version { get; set; } = 1;

    public List<WebsiteRecord> Records { get; set; } = new();

    /// <summary>In-flight session (browser foreground + domain known),
    /// flushed periodically so a hard kill loses at most one interval.</summary>
    public WebsiteRecord? OpenSession { get; set; }
}
