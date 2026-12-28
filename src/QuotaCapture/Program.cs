using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
                activeSession = new(folder, modelName, pct.Value, usedTokens, win, state, nowUnix, ResolveHostPid(), ReadPTermId());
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

        if (activeSession != null && sessionHash != null)
        {
            var sessionsPath = Path.Combine(directory, "antigravity-sessions.json");
            var sessions = File.Exists(sessionsPath)
                ? JsonSerializer.Deserialize<SessionFile>(File.ReadAllBytes(sessionsPath))?.Sessions
                : null;
            sessions ??= new();
            if (sessions.TryGetValue(sessionHash, out var prev) && prev != null)
            {
                activeSession = activeSession with {
                    Pid = activeSession.Pid ?? prev.Pid,
                    PTermId = activeSession.PTermId ?? prev.PTermId
                };
                // Redraws and terminal changes alone aren't new readings.
                if ((prev with { Pid = activeSession.Pid, PTermId = activeSession.PTermId }) ==
                    (activeSession with { Observed = prev.Observed }))
                    activeSession = activeSession with { Observed = prev.Observed };
                if (activeSession == prev) return;
            }
            sessions[sessionHash] = activeSession;
            var temp = sessionsPath + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new SessionFile(sessions)));
            File.Move(temp, sessionsPath, true);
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

static string? ReadPTermId()
{
    var raw = Environment.GetEnvironmentVariable("PTERM_SESSION_ID")?.Trim();
    if (raw is not { Length: >= 6 and <= 16 } || !raw.All(char.IsAsciiHexDigit)) return null;
    return raw.ToLowerInvariant();
}

static int? ResolveHostPid()
{
    try
    {
        var map = Native.SnapshotProcesses();
        int cur = Environment.ProcessId;
        int? fallback = null;
        var seen = new HashSet<int> { cur };
        for (int depth = 0; depth < 6; depth++)
        {
            if (!map.TryGetValue(cur, out var node) || node.ParentPid <= 0 || !seen.Add(node.ParentPid)) break;
            int parent = node.ParentPid;
            if (!map.TryGetValue(parent, out var pnode)) break;
            if (string.Equals(pnode.Exe, "agy.exe", StringComparison.OrdinalIgnoreCase)) return parent;
            if (fallback == null && !string.Equals(pnode.Exe, "cmd.exe", StringComparison.OrdinalIgnoreCase))
                fallback = parent;
            cur = parent;
        }
        return fallback;
    }
    catch (Exception) { return null; }
}

record Balance(decimal? Fraction, decimal? Remaining, long? Reset, bool Disabled);
record SessionFile(Dictionary<string, CapturedSession> Sessions);
record CapturedSession(string Folder, string Model, decimal UsedPercent, long? UsedTokens, long? WindowTokens, string State, long Observed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Pid = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PTermId = null);

static class Native
{
    const uint TH32CS_SNAPPROCESS = 0x00000002;

    public static Dictionary<int, (int ParentPid, string Exe)> SnapshotProcesses()
    {
        var map = new Dictionary<int, (int, string)>(256);
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snap, ref entry))
            {
                do
                {
                    map[(int)entry.th32ProcessID] = ((int)entry.th32ParentProcessID, entry.szExeFile ?? "");
                }
                while (Process32NextW(snap, ref entry));
            }
        }
        finally { CloseHandle(snap); }
        return map;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);
}
