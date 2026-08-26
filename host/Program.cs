using System.Text;
using System.Text.Json;

// Halo Bar Native Messaging Host — Website Tracking
// Reads length-prefixed JSON messages from stdin (Chrome Native Messaging
// protocol) and writes each message as a line to website-stream.json.
// Halo Bar polls this file every 2 seconds to track active domains.

var streamFile = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "DynamicIsland", "website-stream.json");

var stdin = Console.OpenStandardInput();
var stdout = Console.OpenStandardOutput();
var lengthBuf = new byte[4];

// Respond to a ping with a pong so the popup knows we're alive.
void SendResponse(string json)
{
    var bytes = Encoding.UTF8.GetBytes(json);
    var lenBytes = BitConverter.GetBytes((uint)bytes.Length);
    stdout.Write(lenBytes, 0, 4);
    stdout.Write(bytes, 0, bytes.Length);
    stdout.Flush();
}

while (true)
{
    // Read the 4-byte little-endian message length.
    int read = 0;
    while (read < 4)
    {
        int n = stdin.Read(lengthBuf, read, 4 - read);
        if (n == 0) return; // stdin closed — browser shut down.
        read += n;
    }

    uint msgLength = BitConverter.ToUInt32(lengthBuf, 0);
    if (msgLength == 0 || msgLength > 1024 * 1024) continue; // skip bad messages.

    // Read the JSON payload.
    var msgBuf = new byte[msgLength];
    read = 0;
    while (read < msgLength)
    {
        int n = stdin.Read(msgBuf, read, (int)msgLength - read);
        if (n == 0) return;
        read += n;
    }

    string json = Encoding.UTF8.GetString(msgBuf);

    // Validate it's valid JSON with a domain field.
    try
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("domain", out var domainProp)) continue;

        // Respond to ping from popup.
        var domain = domainProp.GetString() ?? "";
        if (domain == "__ping__")
        {
            SendResponse("{\"status\":\"ok\"}");
            continue;
        }

        // Skip empty/invalid domains.
        if (string.IsNullOrWhiteSpace(domain) || domain.Length < 2) continue;
    }
    catch
    {
        continue;
    }

    // Write to stream file (overwrite with latest entry — Halo Bar only
    // needs the most recent active tab, not a full log).
    try
    {
        var dir = Path.GetDirectoryName(streamFile);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // Atomic write: write to temp file then move.
        var tmpFile = streamFile + ".tmp";
        File.WriteAllText(tmpFile, json + "\n");
        File.Move(tmpFile, streamFile, overwrite: true);
    }
    catch
    {
        // Best effort — Halo Bar handles missing/stale files gracefully.
    }
}
