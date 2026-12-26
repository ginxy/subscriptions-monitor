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
    public const int ForecastWindow = 48 * 3600;
    public const int MinForecastSpan = 540; // ~10m first bootstrap interval (with jitter tolerance)
    public const double Tau = 0.8;          // Boost/stale state persistence time in hours
    public const string NeedDataStatus = "Need new data to calculate predictions";

    public Reading Current { get; }
    public Reading[] Points { get; }
    public double? Measured { get; }
    public double? Rate { get; }
    public double? Budget { get; }
    public double? Projected { get; }
    public long? Exhaustion { get; }
    public double Hours { get; }
    public string Status { get; }
    public bool Expired { get; }
    public bool Stale { get; }
    public bool NeedsData => Status == NeedDataStatus;

    static bool SameCycle(Reading a, Reading b) =>
        a.Reset != null && b.Reset != null ? Math.Abs(a.Reset.Value - b.Reset.Value) <= 60 :
        a.Reset == b.Reset && !(b.Level < a.Level - 5);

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

        Current = fresh[^1];
        var c = Current;
        Expired = c.Reset <= now;
        Stale = false;
        var usable = fresh.Where(r => !r.Disabled && r.Level != null && (c.Used == null) == (r.Used == null)).ToArray();
        Points = usable.Where(r => r.Time >= now - hours * 3600).ToArray();

        if (c.Disabled) { Status = "Disabled"; return; }
        if (Expired) { Status = "Awaiting new window"; return; }
        if (c.Level == null || usable.Length == 0) { Status = "No quota data"; return; }

        double left = c.Used.HasValue ? 100 - c.Used.Value : c.Remaining!.Value;
        if (c.Reset > now) Budget = left * 3600 / (c.Reset.Value - now);
        if (left <= 0)
        {
            Projected = c.Used.HasValue ? 100 : 0;
            Status = "Limit reached";
            return;
        }

        // Contiguous suffix in the current reset cycle for short-term pace.
        int cycleStart = usable.Length - 1;
        while (cycleStart > 0 && SameCycle(usable[cycleStart - 1], usable[cycleStart])) cycleStart--;
        var cycle = usable[cycleStart..];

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
            double rObs = Math.Max(0, (c.Level.Value - anchorLevel) / Hours);
            Measured = rObs * Math.Exp(-silent / Tau);
        }

        long freshSpan = usable[^1].Time - usable[0].Time;
        if (freshSpan < MinForecastSpan)
        {
            Status = NeedDataStatus;
            return;
        }

        // Partition usable readings into contiguous same-cycle segments across the 48-hour sliding window.
        var segments = new List<Reading[]>();
        int segStart = 0;
        for (int i = 1; i < usable.Length; i++)
        {
            if (!SameCycle(usable[i - 1], usable[i]))
            {
                segments.Add(usable[segStart..i]);
                segStart = i;
            }
        }
        segments.Add(usable[segStart..]);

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
        if (c.Reset == null) { Status = "Reset unknown"; return; }

        double H = Math.Max(0, (c.Reset.Value - now) / 3600d);
        double Burn(double h) => Math.Max(0, rAvg * h + (rNow - rAvg) * Tau * (1 - Math.Exp(-h / Tau)));
        double expected = Burn(H);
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
