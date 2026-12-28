using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Subscriptions;

public sealed record SessionContext(string Provider, string Session, string Folder, string Model,
    double UsedPercent, long? UsedTokens, long? WindowTokens, string State, long Time,
    int? Pid = null, string? PTermId = null, bool Hidden = false)
{
    public string Key => $"{Provider}/{Session}";
    public bool IsWorking => State is "working" or "thinking" or "tool_use" or "reviewing";
    public string Title => string.IsNullOrEmpty(Folder) ? Model : $"{Folder} · {Model}";
    public string CompactionHint => UsedPercent >= 80 ? "Compact recommended" :
        UsedPercent >= 60 ? "Consider /compact" : "Healthy";

    public bool ValidAt(long now, long since) =>
        Provider is "Codex" or "Antigravity" && Time >= since && Time > 0 && Time <= now + 60 &&
        !string.IsNullOrWhiteSpace(Session) && !string.IsNullOrWhiteSpace(Model) &&
        UsedPercent is >= 0 and <= 100;
}

public sealed class CodexSessionState
{
    public bool MetaParsed { get; set; }
    public bool Interactive { get; set; }
    public string SessionHash { get; set; } = "";
    public string Folder { get; set; } = "";
    public string Model { get; set; } = "";
    public double? UsedPercent { get; set; }
    public long? UsedTokens { get; set; }
    public long? WindowTokens { get; set; }
    public long Time { get; set; }
    public bool Working { get; set; }

    public void ResetReading()
    {
        UsedPercent = null;
        UsedTokens = null;
        WindowTokens = null;
        Time = 0;
        Working = false;
    }

    public SessionContext? ToContext(long now)
    {
        if (!Interactive || !UsedPercent.HasValue || string.IsNullOrEmpty(SessionHash)) return null;
        string model = string.IsNullOrEmpty(Model) ? "Codex" : Model;
        string state = Working && now - Time <= 180 ? "working" : "idle";
        return new("Codex", SessionHash, Folder, model, UsedPercent.Value, UsedTokens, WindowTokens, state, Time);
    }
}

public sealed record Reading(string Provider, string Key, int Minutes, long Time, long? Reset,
    double? Used, double? Remaining = null, bool Disabled = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FromReport { get; init; }
    internal bool GeminiWeekly => Provider == "Antigravity" && Key == "gemini-weekly";
    public string Id => $"{Provider}/{Key}/{Minutes}";
    public double? Level => Used ?? (Remaining is double n ? -n : null);
    public string Window => Minutes switch
    {
        10080 => "Weekly", 1440 => "Daily", >0 when Minutes % 60 == 0 => $"{Minutes / 60} hours",
        >0 => $"{Minutes} min", _ => ""
    };
    public double? WindowHours => Minutes > 0 ? Minutes / 60d :
        Key.Contains("week", StringComparison.OrdinalIgnoreCase) ? 168d :
        Key.Contains("5h", StringComparison.OrdinalIgnoreCase) ? 5d :
        Key.Contains("day", StringComparison.OrdinalIgnoreCase) || Key.Contains("24h", StringComparison.OrdinalIgnoreCase) ? 24d : null;
    public string Name => (Provider,Key) switch
    {
        ("Codex","codex") => Window,
        ("Codex",_) => $"{Key} · {Window}",
        (_, "gemini-5h") => "Gemini · 5 hours",
        (_, "gemini-weekly") => "Gemini · Weekly",
        (_, "3p-5h") => "Third-party · 5 hours",
        (_, "3p-weekly") => "Third-party · Weekly",
        _ => Key
    };
}

public static class Parse
{
    static long? Timestamp(long? v) => v is > 0 and < 253402300800 ? v : null;
    static double? Value(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number &&
        v.TryGetDouble(out double d) && double.IsFinite(d) ? d : null;
    static string? Text(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;

    public static string HashId(string raw) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..16].ToLowerInvariant();

    public static string FolderLeaf(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim();
        if (s.IndexOfAny(['/', '\\']) < 0) return "";
        s = s.TrimEnd('/', '\\');
        int sep = s.LastIndexOfAny(['/', '\\']);
        if (sep < 0 || sep + 1 >= s.Length) return "";
        var leaf = s[(sep + 1)..].Trim();
        return ValidFolderName(leaf) ? leaf : "";
    }

    static bool ValidFolderName(string? leaf) =>
        leaf is { Length: > 0 and <= 48 } && leaf is not ("." or "..") &&
        leaf.All(c => char.IsLetterOrDigit(c) || c == ' ' || "-._()".Contains(c));

    public static string CleanModel(string? model, string? effort = null)
    {
        if (string.IsNullOrWhiteSpace(model)) return "";
        var s = model.Trim();
        if (!string.IsNullOrWhiteSpace(effort))
        {
            var e = effort.Trim();
            if (e.Length is > 0 and <= 16 && !s.Contains($"({e})", StringComparison.OrdinalIgnoreCase))
                s = $"{s} ({e})";
        }
        return s.Length is > 0 and <= 64 && s.All(c => char.IsLetterOrDigit(c) || c == ' ' || "-._()/·+:".Contains(c)) ? s : "";
    }

    public static void CodexMeta(ReadOnlyMemory<byte> line, string fallbackId, CodexSessionState state)
    {
        if (line.Length == 0 || line.Length > 262144 || line.Span.IndexOf("\"session_meta\""u8) < 0) return;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (Text(root, "type") != "session_meta" ||
                !root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) return;
            if (payload.TryGetProperty("thread_source", out var tsrc))
            {
                if (tsrc.ValueKind == JsonValueKind.Object) { state.Interactive = false; return; }
                if (tsrc.ValueKind == JsonValueKind.String &&
                    string.Equals(tsrc.GetString(), "subagent", StringComparison.OrdinalIgnoreCase))
                { state.Interactive = false; return; }
            }
            if (payload.TryGetProperty("source", out var src))
            {
                if (src.ValueKind == JsonValueKind.Object) { state.Interactive = false; return; }
                if (src.ValueKind == JsonValueKind.String)
                {
                    var s = src.GetString();
                    if (string.Equals(s, "exec", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(s, "subagent", StringComparison.OrdinalIgnoreCase))
                    { state.Interactive = false; return; }
                }
            }
            if (string.Equals(Text(payload, "originator"), "codex_exec", StringComparison.OrdinalIgnoreCase))
            { state.Interactive = false; return; }
            var id = Text(payload, "id") ?? Text(payload, "session_id") ?? fallbackId;
            if (string.IsNullOrEmpty(id)) return;
            state.Interactive = true;
            state.SessionHash = HashId(id);
            var folder = FolderLeaf(Text(payload, "cwd"));
            if (folder.Length > 0) state.Folder = folder;
            var model = CleanModel(Text(payload, "model"));
            if (model.Length > 0) state.Model = model;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException) { }
    }

    public static void CodexContext(ReadOnlyMemory<byte> line, CodexSessionState state)
    {
        if (!state.Interactive || line.Length == 0 || line.Length > 65536) return;
        var span = line.Span;
        bool hasTurn = span.IndexOf("\"turn_context\""u8) >= 0;
        bool hasToken = !hasTurn && span.IndexOf("\"token_count\""u8) >= 0;
        bool hasDone = !hasTurn && !hasToken && (span.IndexOf("\"task_complete\""u8) >= 0 ||
            span.IndexOf("\"turn_aborted\""u8) >= 0 || span.IndexOf("\"turn_complete\""u8) >= 0);
        if (!hasTurn && !hasToken && !hasDone) return;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var type = Text(root, "type");
            if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) return;
            if (type == "turn_context")
            {
                var model = CleanModel(Text(payload, "model"), Text(payload, "effort"));
                if (model.Length > 0) state.Model = model;
                var folder = FolderLeaf(Text(payload, "cwd"));
                if (folder.Length > 0) state.Folder = folder;
                state.Working = true;
                return;
            }
            if (type != "event_msg") return;
            var ptype = Text(payload, "type");
            if (ptype is "task_complete" or "turn_aborted" or "turn_complete")
            {
                state.Working = false;
                return;
            }
            if (ptype != "token_count") return;
            state.Working = true;
            if (!payload.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object) return;
            var win = Value(info, "model_context_window");
            if (win is not (> 0 and <= 1e12)) return;
            if (!info.TryGetProperty("last_token_usage", out var last) || last.ValueKind != JsonValueKind.Object) return;
            var tot = Value(last, "total_tokens");
            if (tot == null && Value(last, "input_tokens") is double inp) tot = inp + (Value(last, "output_tokens") ?? 0);
            if (tot is not (>= 0 and <= 1e12)) return;
            var time = root.GetProperty("timestamp").GetDateTimeOffset().ToUnixTimeSeconds();
            if (Timestamp(time) == null || time < state.Time) return;
            state.UsedTokens = (long)Math.Round(tot.Value);
            state.WindowTokens = (long)Math.Round(win.Value);
            state.UsedPercent = Math.Clamp(100.0 * tot.Value / win.Value, 0, 100);
            state.Time = time;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException) { }
    }

    public static void Codex(ReadOnlyMemory<byte> line, List<Reading> output)
    {
        if (line.Length > 65536 || line.Span.IndexOf("\"token_count\""u8) < 0) return;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.GetProperty("type").GetString() != "event_msg") return;
            var payload = root.GetProperty("payload");
            if (payload.GetProperty("type").GetString() != "token_count" ||
                !payload.TryGetProperty("rate_limits", out var limits) ||
                limits.ValueKind != JsonValueKind.Object) return;
            var time = root.GetProperty("timestamp").GetDateTimeOffset().ToUnixTimeSeconds();
            var key = limits.TryGetProperty("limit_id", out var id) ? id.GetString() ?? "codex" : "codex";
            if (key.Length is 0 or > 100 || key.Any(char.IsControl)) return;
            foreach (var field in new[] { "primary", "secondary" })
            {
                if (!limits.TryGetProperty(field, out var window) || window.ValueKind != JsonValueKind.Object) continue;
                var used = Value(window, "used_percent");
                var minutes = Value(window, "window_minutes");
                if (used is not (>= 0 and <= 100) || minutes is not (>= 1 and <= 525600)) continue;
                output.Add(new("Codex", key, (int)minutes, time, Timestamp((long?)Value(window, "resets_at")), used));
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException) { }
    }

    private record Bucket(double? Fraction, double? Remaining, long? Reset, bool Disabled);
    private record Snapshot(DateTimeOffset Observed, Dictionary<string,Bucket> Buckets);
    private record StoredSession(string? Folder, string? Model, double? UsedPercent, long? UsedTokens,
        long? WindowTokens, string? State, long? Observed, int? Pid = null, string? PTermId = null);
    private record SessionsSnapshot(Dictionary<string, StoredSession>? Sessions);

    public static List<Reading> Antigravity(byte[] data)
    {
        var result = new List<Reading>();
        var snapshot = JsonSerializer.Deserialize<Snapshot>(data);
        if (snapshot?.Buckets == null) return result;
        foreach (var (key, b) in snapshot.Buckets)
        {
            if (b == null || key.Length is 0 or > 100 || key.Any(char.IsControl)) continue;
            double? used = b.Fraction is >= 0 and <= 1 ? 100 * (1 - b.Fraction) : null;
            result.Add(new("Antigravity", key, 0, snapshot.Observed.ToUnixTimeSeconds(), Timestamp(b.Reset),
                used, b.Remaining >= 0 ? b.Remaining : null, b.Disabled));
        }
        return result;
    }

    public static List<SessionContext> AntigravitySessions(byte[] data)
    {
        var result = new List<SessionContext>();
        var snapshot = JsonSerializer.Deserialize<SessionsSnapshot>(data);
        if (snapshot?.Sessions == null) return result;
        foreach (var (key, s) in snapshot.Sessions)
        {
            if (s == null || key.Length is 0 or > 64 || !key.All(char.IsAsciiLetterOrDigit)) continue;
            var model = CleanModel(s.Model);
            var time = Timestamp(s.Observed);
            if (model.Length == 0 || time == null || s.UsedPercent is not (>= 0 and <= 100) || !double.IsFinite(s.UsedPercent.Value))
                continue;
            var folder = ValidFolderName(s.Folder) ? s.Folder!.Trim() : "";
            var rawState = s.State?.Trim().ToLowerInvariant();
            var state = rawState is "idle" or "working" or "thinking" or "tool_use" or "reviewing" ? rawState : "idle";
            long? used = s.UsedTokens is >= 0 ? s.UsedTokens : null;
            long? win = s.WindowTokens is > 0 ? s.WindowTokens : null;
            int? pid = s.Pid is > 0 ? s.Pid : null;
            var rawPTerm = s.PTermId?.Trim();
            string? pterm = rawPTerm is { Length: >= 6 and <= 16 } && rawPTerm.All(char.IsAsciiHexDigit)
                ? rawPTerm.ToLowerInvariant() : null;
            result.Add(new("Antigravity", key, folder, model, s.UsedPercent.Value, used, win, state, time.Value, pid, pterm));
        }
        return result;
    }
}

public sealed class Trend
{
    public const int ForecastWindow = 48 * 3600;
    public const int MinForecastSpan = 540; // ~10m first bootstrap interval (with jitter tolerance)
    public const double Tau = 1.2;          // Boost/stale state persistence time in hours
    public const string NeedDataStatus = "Need new data to calculate predictions";

    public Reading Current { get; }
    public Reading[] Points { get; }
    public double? Measured { get; }
    public double? Rate { get; }
    public double? Budget { get; }
    public double? Projected { get; }
    public double? ForecastPace { get; }
    public double? NextHour { get; }
    public long? Exhaustion { get; }
    public double Hours { get; }
    public string Status { get; }
    public bool Expired { get; }
    public bool Stale { get; }
    public Reading? Unconfirmed { get; }
    public bool NeedsData => Status == NeedDataStatus;

    static bool SameCycle(Reading a, Reading b) =>
        a.Reset != null && b.Reset != null ? Math.Abs(a.Reset.Value - b.Reset.Value) <= 60 :
        a.Reset == b.Reset && !(b.Level < a.Level - 5);

    const double Jump = 5; // percentage points in one weekly snapshot
    const int ConfirmationWindow = 2 * 3600;

    // Terminals can replay different cached balances with the same reset time.
    // A report or two distinct, nearby new levels can establish a changed balance.
    static Reading[] ConfirmWeeklyBalances(Reading[] readings)
    {
        var accepted = new List<Reading>(readings.Length);
        var seen = new HashSet<double>();
        Reading? pending = null;
        int pendingIndex = 0;
        foreach (var r in readings)
        {
            if (accepted.Count == 0 || r.Disabled || r.Used == null || r.Reset == null ||
                accepted[^1].Disabled || accepted[^1].Used == null || !SameCycle(accepted[^1], r))
            {
                seen.Clear();
                pending = null;
            }
            else if (r.FromReport)
                pending = null;
            else if (Math.Abs(r.Used.Value - accepted[^1].Used!.Value) >= Jump)
            {
                // An exact replay is not independent confirmation.
                if (seen.Contains(Math.Round(r.Used.Value, 4))) continue;
                if (pending == null || r.Time - pending.Time > ConfirmationWindow ||
                    Math.Abs(r.Used.Value - pending.Used!.Value) >= Jump)
                {
                    pending = r;
                    pendingIndex = accepted.Count;
                    continue;
                }
                if (Math.Round(r.Used.Value, 4) == Math.Round(pending.Used.Value, 4)) continue;
                // Drop intervening replies from the former balance, preserving the
                // first observation time for the new pace.
                accepted.RemoveRange(pendingIndex, accepted.Count - pendingIndex);
                accepted.Add(pending);
                seen.Add(Math.Round(pending.Used.Value, 4));
                pending = null;
            }
            if (r.Used is double level) seen.Add(Math.Round(level, 4));
            accepted.Add(r);
        }
        return accepted.ToArray();
    }

    // Keep the actual balances for display. For rates only, bridge a confirmed
    // credit so it neither erases earlier consumption nor counts as a new burst.
    static void BridgeWeeklyCredits(Reading[] pace)
    {
        double credit = 0;
        var prev = pace[0];
        for (int i = 1; i < pace.Length; i++)
        {
            var r = pace[i];
            if (r.Reset == null || !SameCycle(prev, r)) credit = 0;
            else if (prev.Used - r.Used >= Jump)
                credit += prev.Used!.Value - r.Used!.Value;
            if (credit > 0) pace[i] = r with { Used = r.Used + credit };
            prev = r;
        }
    }

    public Trend(Reading[] sorted, long now, int hours)
    {
        long minTime = now - Collector.MaxAge;
        var fresh = sorted.Where(r => r.Time >= minTime && r.Time <= now + 60).ToArray();
        if (fresh.Length == 0)
        {
            Current = sorted[^1];
            Points = [];
            Expired = Current.Reset <= now;
            Stale = true;
            Status = NeedDataStatus;
            return;
        }
        if (fresh.Length > 1)
        {
            var cleaned = new List<Reading>(fresh.Length);
            long? maxReset = null;
            foreach (var r in fresh)
            {
                if (r.Reset is long rst)
                {
                    if (maxReset != null && rst < maxReset.Value - 60 && rst <= r.Time) continue;
                    if (maxReset == null || rst > maxReset.Value) maxReset = rst;
                }
                cleaned.Add(r);
            }
            if (cleaned.Count > 0) fresh = cleaned.ToArray();
        }

        if (fresh[^1].GeminiWeekly)
        {
            var latest = fresh[^1];
            fresh = ConfirmWeeklyBalances(fresh);
            if (latest != fresh[^1]) Unconfirmed = latest;
        }
        Current = fresh[^1];
        var c = Current;
        Expired = c.Reset <= now;
        Stale = false;
        var usable = fresh.Where(r => !r.Disabled && r.Level != null && (c.Used == null) == (r.Used == null)).ToArray();
        Points = usable.Where(r => r.Time >= now - hours * 3600).ToArray();

        if (c.Disabled) { Status = "Disabled"; return; }
        if (Expired) { Status = "Awaiting new window"; return; }
        if (c.Level == null || usable.Length == 0) { Status = "No quota data"; return; }
        if (c.GeminiWeekly && c.Used.HasValue) BridgeWeeklyCredits(usable);

        double left = c.Used.HasValue ? 100 - c.Used.Value : c.Remaining!.Value;
        if (c.Reset > now) Budget = left * 3600 / (c.Reset.Value - now);
        if (left <= 0)
        {
            Projected = c.Used.HasValue ? 100 : 0;
            NextHour = Projected;
            ForecastPace = 0;
            Status = "Limit reached";
            return;
        }

        // Readings in the current reset cycle for short-term pace.
        Reading[] cycle;
        if (c.Reset != null)
        {
            cycle = usable.Where(r => r.Reset != null && SameCycle(r, c)).ToArray();
        }
        else
        {
            int cycleStart = usable.Length - 1;
            while (cycleStart > 0 && SameCycle(usable[cycleStart - 1], usable[cycleStart])) cycleStart--;
            cycle = usable[cycleStart..];
        }

        long? anchorTime = null;
        double anchorLevel = 0;
        var recent = cycle.FirstOrDefault(p => c.Time - p.Time is >= 60 and <= 4500);
        if (recent != null) { anchorTime = recent.Time; anchorLevel = recent.Level!.Value; }
        else
        {
            var earlier = cycle.LastOrDefault(p => c.Time - p.Time > 4500);
            if (earlier != null) { anchorTime = earlier.Time; anchorLevel = earlier.Level!.Value; }
            else if (c.Used.HasValue && c.Reset.HasValue && c.WindowHours is double wh)
            {
                long open = c.Reset.Value - (long)(wh * 3600);
                if (c.Time - open >= 60) { anchorTime = open; anchorLevel = 0; }
            }
        }

        double gapHours = Math.Max(0, (now - c.Time) / 3600d);
        double silent = Math.Max(0, gapHours - 1.25);
        if (anchorTime.HasValue)
        {
            Hours = (c.Time - anchorTime.Value) / 3600d;
            double rObs = Math.Max(0, (cycle[^1].Level!.Value - anchorLevel) / Hours);
            Measured = rObs * Math.Exp(-silent / Tau);
        }

        long freshSpan = usable[^1].Time - usable[0].Time;
        if (freshSpan < MinForecastSpan)
        {
            Status = NeedDataStatus;
            return;
        }

        // Partition usable readings into same-cycle segments across the 48-hour sliding window,
        // coalescing non-adjacent entries that share a confirmed Reset timestamp so interleaved
        // reset clocks never double-count the same cycle.
        var segLists = new List<List<Reading>>();
        foreach (var r in usable)
        {
            List<Reading>? target = null;
            if (r.Reset != null)
            {
                for (int i = segLists.Count - 1; i >= 0; i--)
                {
                    var last = segLists[i][^1];
                    if (last.Reset != null && SameCycle(last, r)) { target = segLists[i]; break; }
                }
            }
            else if (segLists.Count > 0 && segLists[^1][^1].Reset == null && SameCycle(segLists[^1][^1], r))
            {
                target = segLists[^1];
            }
            if (target != null) target.Add(r);
            else segLists.Add([r]);
        }
        var segments = segLists.Select(l => l.ToArray()).ToList();

        long cutoff48 = now - ForecastWindow;
        long effectiveNow = silent > 0 ? Math.Max(c.Time, now) : c.Time;
        double used48 = 0;
        long earliest48 = effectiveNow;
        long prevEnd = cutoff48;

        foreach (var seg in segments)
        {
            var s0 = seg[0];
            var sk = seg[^1];
            if (sk.Time <= cutoff48) { prevEnd = sk.Time; continue; }

            if (c.Used.HasValue && sk.Reset.HasValue && sk.WindowHours is double wHrs)
            {
                long rawOpen = sk.Reset.Value - (long)(wHrs * 3600);
                if (rawOpen >= cutoff48)
                {
                    long open = Math.Max(prevEnd, rawOpen);
                    if (open < sk.Time && open <= s0.Time)
                    {
                        used48 += Math.Max(0, sk.Used!.Value);
                        earliest48 = Math.Min(earliest48, open);
                    }
                    else
                    {
                        used48 += Math.Max(0, sk.Used!.Value - s0.Used!.Value);
                        earliest48 = Math.Min(earliest48, s0.Time);
                    }
                }
                else if (s0.Time <= cutoff48)
                {
                    var lp = seg.Last(r => r.Time <= cutoff48);
                    var rp = seg.First(r => r.Time > cutoff48);
                    double atCut = lp.Used!.Value + (rp.Used!.Value - lp.Used.Value) *
                        (cutoff48 - lp.Time) / Math.Max(1d, rp.Time - lp.Time);
                    used48 += Math.Max(0, sk.Used!.Value - atCut);
                    earliest48 = Math.Min(earliest48, cutoff48);
                }
                else
                {
                    double obsDelta = Math.Max(0, sk.Used!.Value - s0.Used!.Value);
                    double preSpan = Math.Max(1d, s0.Time - rawOpen);
                    double preRate = Math.Max(0, s0.Used.Value) / preSpan;
                    used48 += obsDelta + preRate * (s0.Time - cutoff48);
                    earliest48 = Math.Min(earliest48, cutoff48);
                }
            }
            else
            {
                if (s0.Time <= cutoff48)
                {
                    var lp = seg.Last(r => r.Time <= cutoff48);
                    var rp = seg.First(r => r.Time > cutoff48);
                    double atCut = lp.Level!.Value + (rp.Level!.Value - lp.Level.Value) *
                        (cutoff48 - lp.Time) / Math.Max(1d, rp.Time - lp.Time);
                    used48 += Math.Max(0, sk.Level!.Value - atCut);
                    earliest48 = Math.Min(earliest48, cutoff48);
                }
                else
                {
                    used48 += Math.Max(0, sk.Level!.Value - s0.Level!.Value);
                    earliest48 = Math.Min(earliest48, s0.Time);
                }
            }
            prevEnd = sk.Time;
        }

        double span48 = Math.Clamp((effectiveNow - earliest48) / 3600d, 0, 48d);
        if (span48 < 1d / 60)
        {
            used48 = segments.Sum(seg => Math.Max(0, seg[^1].Level!.Value - seg[0].Level!.Value));
            span48 = Math.Max(1d / 60, (effectiveNow - usable[0].Time) / 3600d);
        }

        double winHours = c.WindowHours ?? 168d;
        double priorHorizon = winHours >= 24 ? 24d : 1.2d;
        double dutyPrior = winHours >= 24 ? 0.20 : 0.45;
        double rawRate = span48 >= 1d / 60 ? used48 / span48 : (Measured ?? 0);
        double k = Math.Max(0, priorHorizon - span48);
        double rAvg = (span48 + k) > 0 ? (used48 + k * (dutyPrior * rawRate)) / (span48 + k) : 0;

        if (Measured == null)
        {
            Measured = rAvg * Math.Exp(-silent / Tau);
            Hours = span48;
        }

        double rNow = Measured.Value;
        Rate = rAvg;
        double Burn(double h) => Math.Max(0, rAvg * h + (rNow - rAvg) * Tau * (1 - Math.Exp(-h / Tau)));
        double burn1h = Burn(1d);
        NextHour = c.Used != null ? Math.Clamp(c.Used.Value + burn1h, c.Used.Value, 100)
            : Math.Clamp(left - burn1h, 0, left);
        if (c.Reset == null) { Status = "Reset unknown"; return; }

        double H = Math.Max(0, (c.Reset.Value - now) / 3600d);
        double expected = Burn(H);
        ForecastPace = H > 1e-6 ? expected / H : Math.Max(0, rNow);
        Projected = c.Used != null ? Math.Clamp(c.Used.Value + expected, c.Used.Value, 100)
            : Math.Clamp(left - expected, 0, left);

        if (expected > left && left > 0)
        {
            double lo = 0, hi = H;
            for (int i = 0; i < 32; i++)
            {
                double mid = (lo + hi) * 0.5;
                if (Burn(mid) >= left) hi = mid; else lo = mid;
            }
            Exhaustion = now + (long)Math.Round(hi * 3600);
        }
        Status = freshSpan < 3600 ? "Bootstrap trend" : "48h forecast";
    }
}
