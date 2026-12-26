using System.Text.Json;
using System.Globalization;

// Invoked only by Antigravity's status line. No CLI, account or network access.
// Keep stdout and stderr empty, including on malformed or future payloads.
try
{
    var buffer = new byte[256 * 1024];
    using var input = Console.OpenStandardInput();
    var length = input.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
    if (length == buffer.Length) return;
    using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
    var root = document.RootElement;
    var now = DateTimeOffset.UtcNow;
    if (root.TryGetProperty("product", out var product) && product.GetString() != "antigravity") return;
    var rows = new SortedDictionary<string, Balance>();
    if (root.TryGetProperty("quota", out var quota) && quota.ValueKind == JsonValueKind.Object)
    {
        foreach (var entry in quota.EnumerateObject())
        {
            if (rows.Count >= 64 || entry.Name.Length is 0 or > 100 ||
                !entry.Name.All(c => char.IsAsciiLetterOrDigit(c) || "-._:/ ".Contains(c))) continue;
            var value = entry.Value;
            if (value.ValueKind != JsonValueKind.Object) continue;
            var fraction = Number(value, "remaining_fraction");
            var remaining = Number(value, "remaining_amount");
            var seconds = Number(value, "reset_in_seconds");
            DateTimeOffset? reset = null;
            if (value.TryGetProperty("reset_time", out var time) && time.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(time.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                reset = parsed;
            else if (seconds is > 0 and < 31622400) reset = now.AddSeconds((double)seconds.Value);
            var disabled = value.TryGetProperty("disabled", out var flag) && flag.ValueKind == JsonValueKind.True;
            rows[entry.Name] = new(fraction is >= 0 and <= 1 ? fraction : null,
                remaining is >= 0 ? remaining : null, reset?.ToUnixTimeSeconds(), disabled);
        }
    }
    var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SubscriptionsMonitor");
    if (args is ["--fixture"]) directory = Path.Combine(AppContext.BaseDirectory, "test-data");
    Directory.CreateDirectory(directory);
    using var mutex = new Mutex(false, @"Local\SubscriptionsMonitor.QuotaCapture");
    try { if (!mutex.WaitOne(100)) return; } catch (AbandonedMutexException) { }
    try
    {
        var marker = Path.Combine(directory, "capture.active");
        if (!File.Exists(marker) || File.GetLastWriteTimeUtc(marker) < now.UtcDateTime.AddMinutes(-1))
            File.WriteAllText(marker, rows.Count.ToString(CultureInfo.InvariantCulture));
        if (rows.Count == 0) return;
        var dest = Path.Combine(directory, "antigravity.json");
        var serialized = JsonSerializer.Serialize(rows);
        if (File.Exists(dest) && new FileInfo(dest).Length < 65536)
        {
            try
            {
                using var previous = JsonDocument.Parse(File.ReadAllBytes(dest));
                if (previous.RootElement.TryGetProperty("Buckets", out var buckets)
                    && buckets.GetRawText() == serialized) return;
            }
            catch (JsonException) { }
        }
        var temp = dest + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new { Observed = now, Buckets = rows }));
        File.Move(temp, dest, true);
    }
    finally { mutex.ReleaseMutex(); }
}
catch (Exception) { /* A missing reading must not interfere with the terminal. */ }

static decimal? Number(JsonElement item, string key) =>
    item.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number &&
    n.TryGetDecimal(out var v) ? v : null;

record Balance(decimal? Fraction, decimal? Remaining, long? Reset, bool Disabled);
