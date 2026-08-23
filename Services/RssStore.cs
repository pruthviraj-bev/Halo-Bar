using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using DynamicIsland.Helpers;
using DynamicIsland.Models;

namespace DynamicIsland.Services;

/// <summary>
/// STEP 7 (V1.1): persists RSS feeds and articles under
/// %LOCALAPPDATA%\DynamicIsland (rss_feeds.json / rss_articles.json).
/// Conventions mirror FocusSessionStore/FocusHistoryStore: plain JSON, never
/// throws, state survives restarts. Article upserts key on ArticleURL so
/// refreshes never create duplicates and read/star flags survive.
/// </summary>
public static class RssStore
{
    private static readonly string BaseDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DynamicIsland"
    );

    private static readonly string FeedsFile = Path.Combine(BaseDir, "rss_feeds.json");
    private static readonly string ArticlesFile = Path.Combine(BaseDir, "rss_articles.json");

    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    private const int MaxArticles = 800;

    public static List<RssFeed> LoadFeeds()
    {
        try
        {
            if (!File.Exists(FeedsFile)) return new List<RssFeed>();
            return JsonSerializer.Deserialize<List<RssFeed>>(File.ReadAllText(FeedsFile), SerializerOptions)
                   ?? new List<RssFeed>();
        }
        catch (Exception ex)
        {
            Logger.Error("RssStore: failed to load feeds", ex);
            return new List<RssFeed>();
        }
    }

    public static void SaveFeeds(List<RssFeed> feeds)
    {
        try
        {
            Directory.CreateDirectory(BaseDir);
            File.WriteAllText(FeedsFile, JsonSerializer.Serialize(feeds, SerializerOptions));
        }
        catch (Exception ex)
        {
            Logger.Error("RssStore: failed to save feeds", ex);
        }
    }

    public static List<RssArticle> LoadArticles()
    {
        try
        {
            if (!File.Exists(ArticlesFile)) return new List<RssArticle>();
            return JsonSerializer.Deserialize<List<RssArticle>>(File.ReadAllText(ArticlesFile), SerializerOptions)
                   ?? new List<RssArticle>();
        }
        catch (Exception ex)
        {
            Logger.Error("RssStore: failed to load articles", ex);
            return new List<RssArticle>();
        }
    }

    public static void SaveArticles(List<RssArticle> articles)
    {
        try
        {
            Directory.CreateDirectory(BaseDir);
            // Bound the file: newest first, oldest trimmed.
            if (articles.Count > MaxArticles)
            {
                articles.Sort((a, b) => b.PublishedAtUtc.CompareTo(a.PublishedAtUtc));
                articles.RemoveRange(MaxArticles, articles.Count - MaxArticles);
            }
            File.WriteAllText(ArticlesFile, JsonSerializer.Serialize(articles, SerializerOptions));
        }
        catch (Exception ex)
        {
            Logger.Error("RssStore: failed to save articles", ex);
        }
    }
}
