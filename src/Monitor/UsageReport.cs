using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Linq;

namespace Subscriptions;

// Parse a quota report separately from status-line input. Never use context
// or token totals as a proxy for subscription quota.
public static class UsageReport
{
    static string? Text(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static double? Number(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var n) && double.IsFinite(n) ? n : null;

    // Require explicit zero counters before another automatic check may run.
    public static bool ConfirmsNoUsage(string json)
    {
        try
        {
            using var report = JsonDocument.Parse(json.TrimStart('\uFEFF'));
            var root = report.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "status") != "SUCCESS" ||
                !root.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.Object ||
                Text(command, "name") != "usage" || Number(root, "num_turns") != 0 ||
                !root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object ||
                Number(usage, "input_tokens") != 0 || Number(usage, "output_tokens") != 0 ||
                Number(usage, "total_tokens") != 0) return false;
            foreach (var field in usage.EnumerateObject())
                if (field.Name.Contains("token", StringComparison.OrdinalIgnoreCase) &&
                    (field.Value.ValueKind != JsonValueKind.Number || !field.Value.TryGetInt64(out long n) || n != 0))
                    return false;
            return true;
        }
        catch (JsonException) { return false; }
    }

    static string? BucketKey(JsonElement group, JsonElement bucket)
    {
        string? id = Text(bucket,"bucket_id") ?? Text(bucket,"id");
        if (id is { Length: > 0 and <= 100 } && id.All(c => char.IsAsciiLetterOrDigit(c) || "-._:/ ".Contains(c)))
            return id;
        string name = Text(group,"name")?.ToLowerInvariant() ?? "";
        string label = (Text(bucket,"window") ?? Text(bucket,"name"))?.ToLowerInvariant() ?? "";
        string? provider = name.Contains("gemini") ? "gemini" :
            name.Contains("claude") || name.Contains("gpt") || name.Contains("third-party") ? "3p" : null;
        string? limit = label.Contains("week") ? "weekly" :
            label.Contains("five hour") || label.Contains("5 hour") || label == "5h" ? "5h" : null;
        return provider != null && limit != null ? $"{provider}-{limit}" : null;
    }

    public static List<Reading> Read(string json, long observed)
    {
        using var report = JsonDocument.Parse(json.TrimStart('\uFEFF'));
        var root = report.RootElement;
        var result = new List<Reading>();
        if (Text(root,"status") != "SUCCESS" || !root.TryGetProperty("command", out var command)
            || Text(command,"name") != "usage" || !command.TryGetProperty("data", out var data)
            || !data.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var group in groups.EnumerateArray())
        {
            if (!group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array) continue;
            foreach (var bucket in buckets.EnumerateArray())
            {
                if (BucketKey(group,bucket) is not string key) continue;
                var fraction = Number(bucket,"remaining_fraction");
                var amount = Number(bucket,"remaining_amount");
                bool disabled = bucket.TryGetProperty("disabled", out var flag) && flag.ValueKind == JsonValueKind.True;
                long? reset = bucket.TryGetProperty("reset_time",out var time) && time.ValueKind == JsonValueKind.String
                    && time.TryGetDateTimeOffset(out var date) && date.Year >= 1970 ? date.ToUnixTimeSeconds() : null;
                var seconds = Number(bucket,"reset_in_seconds");
                if (reset == null && seconds is > 0 and < 31622400) reset = observed + (long)seconds.Value;
                double? used = fraction is >= 0 and <= 1 ? 100 * (1 - fraction.Value) : null;
                if (used == null && amount is not >= 0 && !disabled) continue;
                result.Add(new("Antigravity", key, 0, observed, reset, used, amount >= 0 ? amount : null, disabled)
                    { FromReport = true });
            }
        }
        return result;
    }
}
