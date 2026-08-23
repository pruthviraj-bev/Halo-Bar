using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using DynamicIsland.Helpers;
using DynamicIsland.Models;

namespace DynamicIsland.Services;

/// <summary>
/// STEP 7 (V1.1): fetches and parses RSS 2.0 / Atom feeds and upserts articles
/// into <see cref="RssStore"/>. Parsing uses the inbox XML stack (no external
/// dependency). Dedupe key = ArticleURL; existing articles keep their
/// read/star state; brand-new items arrive Unread. Reading time is estimated
/// from the word count of description+content (~200 wpm); the first image in
/// the HTML becomes the thumbnail/hero candidate.
/// </summary>
public static class RssService
{
    private static readonly HttpClient Http = CreateClient();

    /// <summary>Raised after any refresh pass mutates stored data.</summary>
    public static event EventHandler? StoreChanged;

    public static bool IsRefreshing { get; private set; }

    /// <summary>Raised true→false around refresh passes (drives the spinner).</summary>
    public static event EventHandler? RefreshingChanged;

    private static HttpClient CreateClient()
    {
        var client = new HttpClient();
        client.Timeout = TimeSpan.FromSeconds(15);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; HaloBarRSS/1.0)");
        return client;
    }

    public static async Task RefreshAllAsync(List<RssFeed> feeds, List<RssFeed>? allFeeds = null)
    {
        allFeeds ??= feeds;
        if (IsRefreshing || feeds.Count == 0) return;
        SetRefreshing(true);
        try
        {
            foreach (var feed in feeds)
                await RefreshFeedAsync(allFeeds, feed).ConfigureAwait(true);
        }
        finally
        {
            SetRefreshing(false);
        }
    }

    public static async Task RefreshFeedAsync(List<RssFeed> allFeeds, RssFeed feed)
    {
        try
        {
            string xml = await Http.GetStringAsync(feed.Url).ConfigureAwait(true);
            int fetched = ParseAndUpsert(allFeeds, feed, xml);
            feed.LastError = null;
            Logger.Info($"[FEED] '{feed.Name}': {fetched} new article(s).");
        }
        catch (Exception ex)
        {
            feed.LastError = ex.Message;
            Logger.Error($"[FEED] '{feed.Name}' refresh failed", ex);
        }
        RssStore.SaveFeeds(allFeeds);
    }

    private static void SetRefreshing(bool value)
    {
        IsRefreshing = value;
        RefreshingChanged?.Invoke(null, EventArgs.Empty);
    }

    private static int ParseAndUpsert(List<RssFeed> allFeeds, RssFeed feed, string xml)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (Exception ex)
        {
            // STEP 7 (user feedback): distinguish "site homepage" from broken XML.
            bool looksHtml = xml.TrimStart().StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase)
                          || xml.Contains("<html", StringComparison.OrdinalIgnoreCase);
            throw new InvalidDataException(
                looksHtml ? "That URL returned a web page, not an RSS/Atom feed."
                          : "Feed is not valid XML.", ex);
        }

        var root = doc.Root ?? throw new InvalidDataException("Empty feed document.");
        bool isAtom = root.Name.LocalName.Equals("feed", StringComparison.OrdinalIgnoreCase);

        // STEP 7 revision (user): channel logo — RSS <image><url> / Atom <logo>|<icon>.
        try
        {
            string? logo = null;
            if (isAtom)
                logo = TextOf(root, "logo");
            if (string.IsNullOrWhiteSpace(logo))
            {
                var imgEl = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "image");
                logo = imgEl?.Descendants().FirstOrDefault(e => e.Name.LocalName == "url")?.Value;
                if (string.IsNullOrWhiteSpace(logo)) logo = imgEl?.Value?.Trim();
            }
            if (!string.IsNullOrWhiteSpace(logo) && feed.LogoUrl != logo)
            {
                feed.LogoUrl = Decode(logo);
                RssStore.SaveFeeds(allFeeds);
            }
        }
        catch { /* cosmetic — never break parsing over a logo */ }

        var items = isAtom
            ? root.Descendants().Where(e => e.Name.LocalName == "entry").ToList()
            : root.Descendants().Where(e => e.Name.LocalName == "item").ToList();

        var articles = RssStore.LoadArticles();
        var byUrl = new Dictionary<string, RssArticle>(StringComparer.Ordinal);
        foreach (var a in articles) byUrl[a.ArticleUrl] = a;
        int added = 0;
        int updated = 0;

        foreach (var item in items)
        {
            string url = GetItemLink(item, isAtom);
            if (string.IsNullOrWhiteSpace(url)) continue;

            string title = TextOf(item, "title");
            string summary = StripHtml(TextOf(item, isAtom ? "summary" : "description"));
            string contentHtml = TextOf(item, isAtom ? "content" : "encoded");
            if (string.IsNullOrWhiteSpace(contentHtml)) contentHtml = summary;

            string dateRaw = TextOf(item, isAtom ? "published" : "pubDate");
            if (string.IsNullOrWhiteSpace(dateRaw)) dateRaw = TextOf(item, "updated");
            var published = ParseDate(dateRaw) ?? DateTime.UtcNow;

            string category = item.Elements().FirstOrDefault(e => e.Name.LocalName == "category")?.Attribute("term")?.Value
                           ?? item.Elements().FirstOrDefault(e => e.Name.LocalName == "category")?.Value ?? "";

            // STEP 7 fix (user): images ride along as enclosures / media tags in
            // most real feeds (TOI=enclosure, BBC=media:thumbnail).
            string imageUrl = ExtractImage(item, contentHtml);
            int readingMinutes = Math.Max(1, (int)Math.Round(WordCount(contentHtml + " " + summary) / 200.0));

            var existing = byUrl.TryGetValue(url, out var found) ? found : null;
            if (existing != null)
            {
                // Retroactively enrich stored articles (older entries were saved
                // before enclosure/media parsing existed).
                bool touched = false;
                if (existing.ImageUrl.Length == 0 && imageUrl.Length > 0) { existing.ImageUrl = imageUrl; touched = true; }
                if (existing.Category.Length == 0 && category.Length > 0) { existing.Category = category; touched = true; }
                if (touched) updated++;
                continue;
            }

            var article = new RssArticle
            {
                FeedId = feed.Id,
                Title = title.Length > 0 ? title : "(untitled)",
                Description = summary,
                Content = contentHtml,
                ImageUrl = imageUrl,
                ArticleUrl = url,
                PublishedAtUtc = published,
                IsRead = false,
                Category = category,
                ReadingTimeMinutes = readingMinutes,
            };

            articles.Add(article);
            byUrl[url] = article;
            added++;
        }

        if (added > 0 || updated > 0)
        {
            RssStore.SaveArticles(articles);
            StoreChanged?.Invoke(null, EventArgs.Empty);
        }
        return added;
    }

    /// <summary>
    /// STEP 7 fix (user): image resolution order —
    /// 1. &lt;enclosure type="image/*" url&gt;   (TOI and many CMS feeds)
    /// 2. &lt;media:thumbnail / media:content url&gt; (BBC and friends)
    /// 3. first &lt;img src&gt; inside the HTML (single or double quotes).
    /// </summary>
    private static string ExtractImage(XElement item, string html)
    {
        var enclosure = item.Elements().FirstOrDefault(e =>
        {
            if (e.Name.LocalName != "enclosure") return false;
            var type = e.Attribute("type")?.Value ?? "";
            var url = e.Attribute("url")?.Value ?? "";
            return type.StartsWith("image", StringComparison.OrdinalIgnoreCase)
                   || Regex.IsMatch(url, @"\.(jpe?g|png|gif|webp)(\?|$)", RegexOptions.IgnoreCase);
        });
        var encUrl = enclosure?.Attribute("url")?.Value;
        if (!string.IsNullOrWhiteSpace(encUrl)) return Decode(encUrl);

        var mediaTag = item.Descendants().FirstOrDefault(e =>
        {
            var n = e.Name.LocalName;
            if (n != "thumbnail" && n != "content") return false;
            var url = e.Attribute("url")?.Value ?? "";
            return url.Length > 0;
        });
        var mediaUrl = mediaTag?.Attribute("url")?.Value;
        if (!string.IsNullOrWhiteSpace(mediaUrl)) return Decode(mediaUrl);

        if (!string.IsNullOrWhiteSpace(html))
        {
            var m = Regex.Match(html, "<img[^>]+src=\"([^\"]+)\"", RegexOptions.IgnoreCase);
            if (m.Success) return Decode(m.Groups[1].Value);
            m = Regex.Match(html, "<img[^>]+src='([^']+)'", RegexOptions.IgnoreCase);
            if (m.Success) return Decode(m.Groups[1].Value);
        }
        return "";
    }

    private static string GetItemLink(XElement item, bool isAtom)
    {
        if (isAtom)
        {
            var link = item.Elements().FirstOrDefault(e =>
                e.Name.LocalName == "link"
                && (e.Attribute("rel") == null || e.Attribute("rel")!.Value == "alternate"));
            return link?.Attribute("href")?.Value ?? "";
        }
        return TextOf(item, "link");
    }

    /// <summary>First descendant/local element matching name → decoded text (handles CDATA too).</summary>
    private static string TextOf(XElement parent, string localName)
    {
        var el = parent.Elements().FirstOrDefault(e => e.Name.LocalName == localName);
        return el == null ? "" : Decode(el.Value);
    }

    private static DateTime? ParseDate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        // RFC1123 (RSS), ISO 8601 (Atom), plus a few common variants.
        string[] formats =
        {
            "ddd, dd MMM yyyy HH:mm:ss zzz", "ddd, dd MMM yyyy HH:mm:ss GMT",
            "ddd, dd MMM yyyy HH:mm zzz", "yyyy-MM-ddTHH:mm:sszzz",
            "yyyy-MM-ddTHH:mm:ss.fffzzz", "yyyy-MM-ddTHH:mm:ssZ",
        };
        if (DateTime.TryParseExact(raw.Trim(), formats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
            return dt;
        if (DateTime.TryParse(raw.Trim(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dt))
            return dt;
        return null;
    }

    // ── Minimal HTML handling ──────────────────────────────────────────────

    public static string StripHtml(string html)
        => Decode(Regex.Replace(html ?? "", "<[^>]+>", " ")).Replace('\u00A0', ' ');

    /// <summary>Splits cleaned HTML into display paragraphs (tags stripped, entities decoded).</summary>
    public static List<string> HtmlToParagraphs(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return new List<string>();
        var blocks = Regex.Split(html, "</p>|<br\\s*/?>|</h[1-6]>", RegexOptions.IgnoreCase);
        var result = new List<string>();
        foreach (var block in blocks)
        {
            var text = Regex.Replace(StripHtml(block), @"\s+", " ").Trim();
            if (text.Length > 1) result.Add(text);
        }
        return result;
    }

    public static string? FirstImageUrl(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var m = Regex.Match(html, "<img[^>]+src=\"([^\"]+)\"", RegexOptions.IgnoreCase);
        return m.Success ? Decode(m.Groups[1].Value) : null;
    }

    private static int WordCount(string html)
        => StripHtml(html).Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    private static string Decode(string s)
        => System.Net.WebUtility.HtmlDecode(s ?? "").Trim();
}
