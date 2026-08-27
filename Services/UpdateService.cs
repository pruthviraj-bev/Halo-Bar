using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using DynamicIsland.Helpers;

namespace DynamicIsland.Services;

/// <summary>
/// Checks GitHub releases for new Halo Bar versions, downloads updates,
/// and installs them via a background PowerShell script that replaces files
/// after the app exits.
///
/// Flow:
///   1. GET /repos/pruthviraj-bev/Halo-Bar/releases/latest
///   2. Compare tag_name (e.g. "v1.1.0") with assembly version.
///   3. Download zip asset to %TEMP%\HaloBar-Update\staging\
///   4. Write update.ps1 that waits for exit → copies → relaunches → cleans up.
///   5. App calls <see cref="ApplyUpdate"/> which launches the script + exits.
/// </summary>
public sealed class UpdateService
{
    private const string Owner = "pruthviraj-bev";
    private const string Repo = "Halo-Bar";
    private static readonly string StagingDir = Path.Combine(Path.GetTempPath(), "HaloBar-Update");
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    /// <summary>Result of a version check.</summary>
    public sealed class CheckResult
    {
        public bool UpdateAvailable { get; init; }
        public string LatestVersion { get; init; } = "";
        public string CurrentVersion { get; init; } = "";
        public string DownloadUrl { get; init; } = "";
        public string ReleaseNotes { get; init; } = "";
    }

    /// <summary>Returns the current app version from the entry assembly.</summary>
    public static Version GetCurrentVersion()
    {
        return Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0);
    }

    /// <summary>
    /// Checks GitHub for the latest release. Returns a <see cref="CheckResult"/>
    /// indicating whether an update is available.
    /// </summary>
    public static async Task<CheckResult> CheckForUpdateAsync()
    {
        var current = GetCurrentVersion();
        var currentStr = $"v{current.Major}.{current.Minor}.{current.Build}";

        try
        {
            var url = $"https://api.github.com/repos/{Owner}/{Repo}/releases/latest";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("User-Agent", "HaloBar-Updater");

            using var response = await Http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                Logger.Info($"[UPDATE] GitHub API returned {(int)response.StatusCode}");
                return new CheckResult { CurrentVersion = currentStr };
            }

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tagName = root.TryGetProperty("tag_name", out var tag) ? tag.GetString() ?? "" : "";
            var body = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";

            if (string.IsNullOrEmpty(tagName))
                return new CheckResult { CurrentVersion = currentStr };

            // Parse "v1.2.3" → Version(1, 2, 3)
            var latestVersion = ParseVersion(tagName);
            if (latestVersion == null)
                return new CheckResult { CurrentVersion = currentStr, LatestVersion = tagName };

            var latestStr = $"v{latestVersion.Major}.{latestVersion.Minor}.{latestVersion.Build}";
            bool isNewer = latestVersion > current;

            // Find zip asset URL.
            string downloadUrl = "";
            if (isNewer && root.TryGetProperty("assets", out var assets))
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        downloadUrl = asset.TryGetProperty("browser_download_url", out var u)
                            ? u.GetString() ?? "" : "";
                        break;
                    }
                }
            }

            Logger.Info($"[UPDATE] current={currentStr} latest={latestStr} newer={isNewer}");

            return new CheckResult
            {
                UpdateAvailable = isNewer && !string.IsNullOrEmpty(downloadUrl),
                LatestVersion = latestStr,
                CurrentVersion = currentStr,
                DownloadUrl = downloadUrl,
                ReleaseNotes = body,
            };
        }
        catch (Exception ex)
        {
            Logger.Info($"[UPDATE] check failed: {ex.Message}");
            return new CheckResult { CurrentVersion = currentStr };
        }
    }

    /// <summary>
    /// Downloads the update zip, extracts it to a staging folder, writes
    /// the PowerShell update script, and returns the script path.
    /// Call <see cref="LaunchUpdateAndExit"/> to run it.
    /// </summary>
    public static async Task<string?> PrepareUpdateAsync(string downloadUrl)
    {
        try
        {
            // Clean previous staging.
            if (Directory.Exists(StagingDir))
                Directory.Delete(StagingDir, true);
            Directory.CreateDirectory(StagingDir);

            var zipPath = Path.Combine(StagingDir, "update.zip");
            var extractDir = Path.Combine(StagingDir, "staging");

            // Download zip.
            Logger.Info($"[UPDATE] downloading {downloadUrl}");
            using (var response = await Http.GetAsync(downloadUrl))
            {
                response.EnsureSuccessStatusCode();
                await using var fs = File.Create(zipPath);
                await response.Content.CopyToAsync(fs);
            }

            // Extract.
            ZipFile.ExtractToDirectory(zipPath, extractDir);
            File.Delete(zipPath);
            Logger.Info($"[UPDATE] extracted to {extractDir}");

            // Write the PowerShell update script.
            var appDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            var exeName = Path.GetFileName(Environment.ProcessPath ?? "DynamicIsland.exe");
            var scriptPath = Path.Combine(StagingDir, "update.ps1");

            var script = $@"
# Halo Bar Auto-Update Script
# Waits for the app to exit, replaces files, relaunches, then cleans up.

$stagingDir = '{extractDir}'
$appDir = '{appDir}'
$exePath = Join-Path $appDir '{exeName}'
$logFile = Join-Path '{StagingDir}' 'update.log'

function Log($msg) {{
    $ts = Get-Date -Format 'HH:mm:ss'
    Add-Content $logFile ""[$ts] $msg""
}}

Log 'Update script started'

# Wait for the app to fully exit (max 30 seconds).
$timeout = 30
$elapsed = 0
while ($elapsed -lt $timeout) {{
    $proc = Get-Process -Name ([System.IO.Path]::GetFileNameWithoutExtension('{exeName}')) -ErrorAction SilentlyContinue
    if (-not $proc) {{ break }}
    Start-Sleep -Milliseconds 500
    $elapsed += 0.5
    Log ""Waiting for app to exit... ($elapsed s)""
}}

if ($elapsed -ge $timeout) {{
    Log 'WARNING: Timed out waiting for app exit, proceeding anyway'
}}

# Copy new files over existing ones.
Log 'Copying files...'
Copy-Item -Path (Join-Path $stagingDir '*') -Destination $appDir -Recurse -Force -ErrorAction SilentlyContinue

Log 'Launching app...'
Start-Process -FilePath $exePath

# Clean up staging folder after a short delay.
Start-Sleep -Seconds 3
Log 'Cleaning up...'
Remove-Item -Path '{StagingDir}' -Recurse -Force -ErrorAction SilentlyContinue
Log 'Done'
";

            await File.WriteAllTextAsync(scriptPath, script);
            Logger.Info($"[UPDATE] script written to {scriptPath}");
            return scriptPath;
        }
        catch (Exception ex)
        {
            Logger.Info($"[UPDATE] prepare failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Launches the PowerShell update script in the background and exits
    /// the app. The script waits for exit, replaces files, and relaunches.
    /// </summary>
    public static void LaunchUpdateAndExit(string scriptPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            Process.Start(psi);
            Logger.Info("[UPDATE] update script launched, exiting app");

            // Give the script a moment to latch onto our process before we exit.
            System.Threading.Thread.Sleep(500);
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            Logger.Info($"[UPDATE] launch failed: {ex.Message}");
        }
    }

    private static Version? ParseVersion(string tagName)
    {
        // "v1.2.3" → "1.2.3", "v1.2" → "1.2.0"
        var v = tagName.TrimStart('v', 'V');
        if (Version.TryParse(v, out var ver))
        {
            // Ensure 3-part version.
            return new Version(ver.Major, ver.Minor, Math.Max(0, ver.Build));
        }
        return null;
    }
}
