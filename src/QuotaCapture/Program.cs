using System.Security.Cryptography;
using System.Text;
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
    var nowUnix = now.ToUnixTimeSeconds();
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

    string? sessionHash = null;
    string? resetHash = null;
    CapturedSession? activeSession = null;
    var convId = Text(root, "conversation_id") ?? Text(root, "session_id");
    if (convId is { Length: > 0 and <= 200 } && !convId.Any(char.IsControl))
    {
        sessionHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(convId)))[..16].ToLowerInvariant();
        string? modelName = null;
        if (root.TryGetProperty("model", out var modelEl) && modelEl.ValueKind == JsonValueKind.Object)
        {
            var display = Text(modelEl, "display_name");
            var id = Text(modelEl, "id");
            var effort = Text(modelEl, "effort");
            var rawModel = !string.IsNullOrWhiteSpace(display) ? display :
                !string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(effort) &&
                !id.Contains(effort, StringComparison.OrdinalIgnoreCase) ? $"{id} ({effort})" : id;
            modelName = CleanModel(rawModel);
        }
        if (root.TryGetProperty("context_window", out var ctx) && ctx.ValueKind == JsonValueKind.Object)
        {
            var pct = Number(ctx, "used_percentage");
            if (pct == null && Number(ctx, "remaining_percentage") is >= 0 and <= 100 and decimal rem)
                pct = 100m - rem;
            var win = LongVal(ctx, "context_window_size");
            if (win is <= 0) win = null;
            long? usedTokens = null;
            bool hasUsage = false;
            if (ctx.TryGetProperty("current_usage", out var cur) && cur.ValueKind == JsonValueKind.Object)
            {
                hasUsage = true;
                long sum = 0;
                bool any = false;
                foreach (var key in new[] { "input_tokens", "output_tokens", "cache_creation_input_tokens", "cache_read_input_tokens" })
                {
                    if (LongVal(cur, key) is >= 0 and long val) { sum += val; any = true; }
                }
                if (any) usedTokens = sum;
            }
            if (pct == null && usedTokens is >= 0 && win is > 0)
                pct = Math.Round(100m * usedTokens.Value / win.Value, 2);
            if (modelName != null && pct is >= 0 and <= 100 && (hasUsage || pct > 0))
            {
                string folder = "";
                if (root.TryGetProperty("workspace", out var ws) && ws.ValueKind == JsonValueKind.Object)
                    folder = FolderLeaf(Text(ws, "project_dir")) ?? FolderLeaf(Text(ws, "current_dir")) ?? "";
                if (folder.Length == 0) folder = FolderLeaf(Text(root, "cwd")) ?? "";
                var rawState = Text(root, "agent_state")?.ToLowerInvariant();
                var state = rawState is "idle" or "working" or "thinking" or "tool_use" or "reviewing" ? rawState : "idle";
                activeSession = new(folder, modelName, pct.Value, usedTokens, win, state, nowUnix);
            }
            else if (!hasUsage && (pct ?? 0) == 0)
            {
                resetHash = sessionHash;
            }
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
        if (rows.Count > 0)
        {
            var dest = Path.Combine(directory, "antigravity.json");
            bool unchanged = false;
            if (File.Exists(dest) && new FileInfo(dest).Length < 65536)
            {
                try
                {
                    using var previous = JsonDocument.Parse(File.ReadAllBytes(dest));
                    if (previous.RootElement.TryGetProperty("Buckets", out var buckets) && buckets.ValueKind == JsonValueKind.Object)
                    {
                        var prevRaw = buckets.GetRawText();
                        var prevMap = JsonSerializer.Deserialize<Dictionary<string, Balance>>(prevRaw);
                        if (prevMap != null)
                        {
                            foreach (var key in rows.Keys.ToArray())
                            {
                                var incoming = rows[key];
                                if (incoming.Reset is long r && r <= nowUnix &&
                                    prevMap.TryGetValue(key, out var prev) && prev?.Reset is long pr && pr > r + 60)
                                    rows[key] = prev;
                            }
                        }
                        if (prevRaw == JsonSerializer.Serialize(rows)) unchanged = true;
                    }
                }
                catch (JsonException) { }
            }
            if (!unchanged)
            {
                var temp = dest + ".tmp";
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new { Observed = now, Buckets = rows }));
                File.Move(temp, dest, true);
            }
        }

        const long maxIdle = 3 * 3600;
        var sessionsPath = Path.Combine(directory, "antigravity-sessions.json");
        bool sessionsExisted = File.Exists(sessionsPath);
        if (activeSession != null || resetHash != null || sessionsExisted)
        {
            string previousRaw = "";
            var sessions = new SortedDictionary<string, CapturedSession>(StringComparer.Ordinal);
            if (sessionsExisted && new FileInfo(sessionsPath).Length < 65536)
            {
                try
                {
                    var bytes = File.ReadAllBytes(sessionsPath);
                    using var prevDoc = JsonDocument.Parse(bytes);
                    if (prevDoc.RootElement.TryGetProperty("Sessions", out var prevEl) && prevEl.ValueKind == JsonValueKind.Object)
                    {
                        previousRaw = prevEl.GetRawText();
                        var loaded = JsonSerializer.Deserialize<Dictionary<string, CapturedSession>>(previousRaw);
                        if (loaded != null)
                        {
                            foreach (var (k, v) in loaded)
                            {
                                if (v != null && k.Length is > 0 and <= 64 &&
                                    v.Observed >= nowUnix - maxIdle && v.Observed <= nowUnix + 60)
                                    sessions[k] = v;
                            }
                        }
                    }
                }
                catch (JsonException) { }
            }
            if (resetHash != null) sessions.Remove(resetHash);
            if (activeSession != null && sessionHash != null)
            {
                if (sessions.TryGetValue(sessionHash, out var prev) &&
                    (prev with { Observed = 0 }) == (activeSession with { Observed = 0 }))
                    sessions[sessionHash] = prev;
                else
                    sessions[sessionHash] = activeSession;
            }
            if (sessions.Count > 16)
            {
                var trimmed = sessions.OrderByDescending(kv => kv.Value.Observed).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                    .Take(16).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                sessions = new SortedDictionary<string, CapturedSession>(trimmed, StringComparer.Ordinal);
            }
            if (sessions.Count == 0)
            {
                if (sessionsExisted)
                    try { File.Delete(sessionsPath); } catch (Exception) { }
            }
            else
            {
                var serializedSessions = JsonSerializer.Serialize(sessions);
                if (serializedSessions != previousRaw)
                {
                    var temp = sessionsPath + ".tmp";
                    File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new { Sessions = sessions }));
                    File.Move(temp, sessionsPath, true);
                }
            }
        }
    }
    finally { mutex.ReleaseMutex(); }
}
catch (Exception) { /* A missing reading must not interfere with the terminal. */ }

static string? Text(JsonElement item, string key) =>
    item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;

static decimal? Number(JsonElement item, string key) =>
    item.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number &&
    n.TryGetDecimal(out var v) ? v : null;

static long? LongVal(JsonElement item, string key) =>
    item.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number &&
    (n.TryGetInt64(out var v) ? v : n.TryGetDecimal(out var d) && d is >= 0 and <= long.MaxValue ? (long)d : -1) is >= 0 and var ok ? ok : null;

static string? CleanModel(string? raw)
{
    if (string.IsNullOrWhiteSpace(raw)) return null;
    var s = raw.Trim();
    if (s.Length is 0 or > 64) return null;
    return s.All(c => char.IsLetterOrDigit(c) || c == ' ' || "-._()/·+:".Contains(c)) ? s : null;
}

static string? FolderLeaf(string? raw)
{
    if (string.IsNullOrWhiteSpace(raw)) return null;
    var s = raw.Trim();
    if (s.IndexOfAny(['/', '\\']) < 0) return null;
    s = s.TrimEnd('/', '\\');
    int sep = s.LastIndexOfAny(['/', '\\']);
    if (sep < 0 || sep + 1 >= s.Length) return null;
    var leaf = s[(sep + 1)..].Trim();
    if (leaf.Length is 0 or > 48 || leaf is "." or "..") return null;
    return leaf.All(c => char.IsLetterOrDigit(c) || c == ' ' || "-._()".Contains(c)) ? leaf : null;
}

record Balance(decimal? Fraction, decimal? Remaining, long? Reset, bool Disabled);
record CapturedSession(string Folder, string Model, decimal UsedPercent, long? UsedTokens, long? WindowTokens, string State, long Observed);
