using System;

namespace DynamicIsland.Models;

/// <summary>STEP 7 (V1.1): a subscribed RSS/Atom feed.</summary>
public class RssFeed
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";

    /// <summary>Optional per-feed accent tint for the sidebar dot (hex).</summary>
    public string? ColorHex { get; set; }

    /// <summary>STEP 7 revision (user): channel logo/favicon pulled from the feed itself.</summary>
    public string? LogoUrl { get; set; }

    /// <summary>STEP 7 revision (user): optional folder grouping ("TECH", "Business"…). Null = unfiled.</summary>
    public string? Folder { get; set; }

    /// <summary>Set when the last refresh of this feed failed (drives the ⚠ state).</summary>
    public string? LastError { get; set; }
}

/// <summary>STEP 7 (V1.1): one stored article. Unread/star state persists across restarts.</summary>
public class RssArticle
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string FeedId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Content { get; set; } = "";
    public string ImageUrl { get; set; } = "";
    public string ArticleUrl { get; set; } = "";
    public DateTime PublishedAtUtc { get; set; } = DateTime.UtcNow;
    public bool IsRead { get; set; }
    public bool IsStarred { get; set; }

    /// <summary>STEP 7 revision (user): saved for later.</summary>
    public bool ReadLater { get; set; }

    /// <summary>STEP 7 revision (user): when marked read (drives "Recently read").</summary>
    public DateTime? ReadAtUtc { get; set; }

    public string Category { get; set; } = "";
    public int ReadingTimeMinutes { get; set; }
}
