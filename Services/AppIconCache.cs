using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using DynamicIsland.Helpers;

namespace DynamicIsland.Services;

/// <summary>
/// Extracts and caches application icons for the App Usage page.
///
/// Flow: the usage tracker hands over (appId, exePath) pairs as it resolves
/// foreground processes. The first pair for an app schedules ONE background
/// extraction (System.Drawing.Icon → PNG on disk under
/// %LOCALAPPDATA%\DynamicIsland\iconcache). The BitmapImage itself is
/// created on the UI thread and announced via <see cref="Changed"/> so the
/// ViewModel can refresh rows that were showing the letter-tile fallback.
///
/// Everything is cached forever (apps change icons rarely); extraction
/// failures are remembered so an un-extractable app keeps its letter tile
/// without retry storms.
/// </summary>
public static class AppIconCache
{
    private static readonly string CacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DynamicIsland", "iconcache");

    private static readonly object Gate = new();
    private static readonly Dictionary<string, ImageSource> _icons = new();
    private static readonly HashSet<string> _tried = new();

    /// <summary>Raised on the UI thread after an icon becomes available.</summary>
    public static event EventHandler? Changed;

    private static DispatcherQueue? _queue;

    public static void Initialize(DispatcherQueue queue) => _queue = queue;

    /// <summary>
    /// Tick-thread safe: records the executable path for an app and schedules
    /// a one-time background extraction. Never does icon work inline.
    /// </summary>
    public static void Remember(string appId, string exePath)
    {
        if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(exePath)) return;
        lock (Gate)
        {
            if (_icons.ContainsKey(appId) || _tried.Contains(appId)) return;
            _tried.Add(appId);
        }
        _ = Task.Run(() => ExtractAsync(appId, exePath));
    }

    /// <summary>
    /// Returns the cached icon, loading it from the disk cache on first ask.
    /// Must be called from the UI thread (creates BitmapImage).
    /// </summary>
    public static ImageSource? TryGet(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return null;
        lock (Gate)
        {
            if (_icons.TryGetValue(appId, out var cached)) return cached;
        }
        var path = Path.Combine(CacheDir, appId + ".png");
        if (!File.Exists(path)) return null;
        try
        {
            var image = new BitmapImage(new Uri(path));
            lock (Gate) _icons[appId] = image;
            return image;
        }
        catch
        {
            return null;
        }
    }

    private static async Task ExtractAsync(string appId, string exePath)
    {
        try
        {
            var dir = CacheDir;
            Directory.CreateDirectory(dir);
            var pngPath = Path.Combine(dir, appId + ".png");
            if (!File.Exists(pngPath))
            {
                using var icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
                if (icon == null) return;
                using var bitmap = icon.ToBitmap();
                using var ms = new MemoryStream();
                bitmap.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                await File.WriteAllBytesAsync(pngPath, ms.ToArray());
            }

            // BitmapImage is a DependencyObject — create it on the UI thread.
            _queue?.TryEnqueue(() =>
            {
                try
                {
                    var image = new BitmapImage(new Uri(pngPath));
                    lock (Gate) _icons[appId] = image;
                    Changed?.Invoke(null, EventArgs.Empty);
                    Logger.Info($"[ICON] cached '{appId}'");
                }
                catch { /* letter tile stays */ }
            });
        }
        catch
        {
            // Extraction failed (protected/packed exe, UWP host, …) — the
            // letter tile remains; _tried already prevents retry storms.
        }
    }
}
