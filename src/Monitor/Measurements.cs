using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Subscriptions;

public sealed record Reading(string Provider, string Key, int Minutes, long Time, long? Reset,
    double? Used, double? Remaining = null, bool Disabled = false)
{
    public string Id => $"{Provider}/{Key}/{Minutes}";
    public double? Level => Used ?? (Remaining is double n ? -n : null);
    public string Window => Minutes switch
    {
        10080 => "Weekly", 1440 => "Daily", >0 when Minutes % 60 == 0 => $"{Minutes / 60} hours",
        >0 => $"{Minutes} min", _ => ""
    };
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
}

public sealed class Trend
{
    public Reading Current { get; }
    public Reading[] Points { get; }
    // A short observation is useful for the display but too noisy to project.
    public double? Measured { get; }
    public double? Rate { get; }
    public double? Budget { get; }
    public double? Projected { get; }
    public long? Exhaustion { get; }
    public double Hours { get; }
    public string Status { get; }
    public bool Expired { get; }
    public bool Stale { get; }

    public Trend(Reading[] sorted, long now, int hours)
    {
        Current = sorted[^1];
        var c = Current;
        Expired = c.Reset <= now;
        Stale = now - c.Time > 3600;
        // Do not mix windows, switch units, or extrapolate across corrections.
        var cycle = sorted.Reverse().TakeWhile(r => !r.Disabled && r.Level != null &&
            (c.Used == null) == (r.Used == null) &&
            (r.Reset == c.Reset || Math.Abs((r.Reset - c.Reset) ?? 999) <= 10) &&
            r.Time >= c.Time - hours * 3600).Reverse().ToArray();
        Points = cycle;
        if (c.Disabled) { Status = "Disabled"; return; }
        if (Expired) { Status = "Awaiting new window"; return; }
        if (c.Level == null) { Status = "No quota data"; return; }
        if (Stale) { Status = "Last known value"; return; }
        double left = c.Used.HasValue ? 100 - c.Used.Value : c.Remaining!.Value;
        var untilReset = (c.Reset - c.Time) / 3600d;
        // Remaining allowance comes from the last report. Time keeps passing
        // between reports. Do not move the forecast's starting observation.
        if (c.Reset > now) Budget = left * 3600 / (c.Reset.Value - now);
        if (left == 0) { Status = "Limit reached"; return; }
        int start = 0;
        for (int i = 1; i < cycle.Length; i++)
            if (cycle[i].Level < cycle[i - 1].Level) start = i;
        if (cycle.Length == 0) { Status = "Waiting for data"; return; }
        Hours = (c.Time - cycle[start].Time) / 3600d;
        if (Hours < 1d / 60) { Status = start > 0 ? "After correction" : "Need another reading"; return; }
        var rate = (c.Level.Value - cycle[start].Level!.Value) / Hours;
        Measured = rate;
        if (rate <= 0) { Status = "No measurable change"; return; }
        if (Hours < .25) { Status = "Early reading"; return; }
        Rate = rate;
        Status = Hours < .75 || (c.Provider == "Codex" && c.Level - cycle[start].Level < 2)
            ? "Low confidence" : "Recent trend";
        if (untilReset == null) { Status = "Reset unknown"; return; }
        Projected = c.Used != null ? Math.Min(100, c.Used.Value + rate * untilReset.Value)
            : Math.Max(0, left - rate * untilReset.Value);
        if (left / rate < untilReset) Exhaustion = c.Time + (long)(left / rate * 3600);
    }
}
