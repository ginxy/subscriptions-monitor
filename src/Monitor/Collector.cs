using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Subscriptions;

public sealed record Dashboard(Reading[][] Series, string Warning, SessionContext[] Contexts);

public sealed class Collector : IDisposable
{
    public const int MaxAge = 5 * 86400;
    readonly string dataDir, sessions;
    readonly ConcurrentQueue<string> pending = new();
    readonly ConcurrentQueue<Reading> reports = new();
    readonly Dictionary<string, long> offsets = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, CodexSessionState> codexSessions = new(StringComparer.OrdinalIgnoreCase);
    readonly List<Reading> samples = new();
    readonly string history, contextPath;
    readonly Dictionary<string, SessionContext> contexts = new(StringComparer.OrdinalIgnoreCase);
    bool contextsDirty;
    FileSystemWatcher? watcher;
    long nextScan, earliest;
    bool dirty;
    string warning = "";
    static readonly JsonSerializerOptions options = new() { IgnoreReadOnlyProperties = true };

    public Collector(string dataDir, string sessions)
    {
        this.dataDir = dataDir;
        this.sessions = sessions;
        Directory.CreateDirectory(dataDir);
        history = Path.Combine(dataDir, "history.json");
        try
        {
            if (File.Exists(history))
            {
                var stored = JsonSerializer.Deserialize<History>(File.ReadAllBytes(history));
                if (stored?.Values != null)
                {
                    earliest = stored.Since;
                    samples.AddRange(stored.Values.Where(v => v?.Key != null && v.Provider is "Codex" or "Antigravity"));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        { warning = "History unreadable. Rebuilding from local data."; }
        contextPath = Path.Combine(dataDir, "session-contexts.json");
        try
        {
            if (File.Exists(contextPath))
                foreach (var row in JsonSerializer.Deserialize<SessionContext[]>(File.ReadAllBytes(contextPath)) ?? [])
                    if (row != null && row.ValidAt(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), earliest))
                        contexts[row.Key] = row;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        { warning = "Saved sessions unreadable. Rebuilding from local data."; }
    }

    // The UI can change visibility while a background scan is in progress.
    public SessionContext[] Contexts()
    {
        lock (contexts)
            return contexts.Values.OrderByDescending(s => Math.Round(s.UsedPercent, 1))
                .ThenByDescending(s => s.Time).ToArray();
    }

    public void SetHidden(string key, bool hidden)
    {
        lock (contexts)
        {
            if (!contexts.TryGetValue(key, out var row)) return;
            contexts[key] = row with { Hidden = hidden };
            contextsDirty = true;
            try { SaveContexts(); }
            catch { contexts[key] = row; throw; }
        }
    }

    void SaveContexts()
    {
        if (!contextsDirty) return;
        File.WriteAllBytes(contextPath + ".tmp", JsonSerializer.SerializeToUtf8Bytes(contexts.Values, options));
        File.Move(contextPath + ".tmp", contextPath, true);
        contextsDirty = false;
    }

    void MergeContexts(IEnumerable<SessionContext> readings, long now)
    {
        lock (contexts)
        {
            foreach (var row in readings)
            {
                if (!row.ValidAt(now, earliest)) continue;
                contexts.TryGetValue(row.Key, out var previous);
                if (previous != null && previous.Time > row.Time) continue;
                var updated = row with { Hidden = previous?.Hidden ?? false };
                if (previous == updated) continue;
                contexts[row.Key] = updated;
                contextsDirty = true;
            }
            try { SaveContexts(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { warning = "Session context could not be saved."; }
        }
    }

    record History(long Since, Reading[] Values);

    public void Import(IEnumerable<Reading> readings)
    {
        foreach (var r in readings) reports.Enqueue(r);
    }

    void Watch()
    {
        if (watcher != null || !Directory.Exists(sessions)) return;
        watcher = new FileSystemWatcher(sessions, "*.jsonl") {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite
        };
        watcher.Created += (_, e) => pending.Enqueue(e.FullPath);
        watcher.Changed += (_, e) => pending.Enqueue(e.FullPath);
        watcher.Renamed += (_, e) => pending.Enqueue(e.FullPath);
        watcher.Error += (_, _) => pending.Enqueue("");
        watcher.EnableRaisingEvents = true;
    }

    public Dashboard Refresh(long now, bool force = false, bool clear = false)
    {
        if (clear)
        {
            samples.Clear();
            lock (contexts)
            {
                contexts.Clear();
                contextsDirty = true;
            }
            foreach (var state in codexSessions.Values) state.ResetReading();
            try { File.Delete(Path.Combine(dataDir, "antigravity-sessions.json")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            earliest = now + 1;
            dirty = true;
        }
        long cutoff = Math.Max(earliest, now - MaxAge);
        var incoming = new List<Reading>();
        while (reports.TryDequeue(out var report)) incoming.Add(report);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryDequeue(out var file))
        {
            if (file.Length == 0) force = true;
            else changed.Add(file);
        }
        try
        {
            Watch();
            if (!Directory.Exists(sessions)) warning = "Codex session folder unavailable.";
            else if (force || now >= nextScan)
            {
                nextScan = now + 120;
                var files = new DirectoryInfo(sessions).EnumerateFiles("*.jsonl",
                    new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.ReparsePoint })
                    .Where(f => f.LastWriteTimeUtc >= DateTimeOffset.FromUnixTimeSeconds(cutoff).UtcDateTime)
                    .OrderByDescending(f => f.LastWriteTimeUtc).Take(160);
                foreach (var f in files)
                    if (!offsets.TryGetValue(f.FullName, out var size) || size != f.Length)
                        changed.Add(f.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { warning = "Cannot scan all Codex sessions."; }
        foreach (string file in changed)
        {
            try { Follow(file, incoming); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { offsets.Remove(file); }
        }
        try
        {
            string path = Path.Combine(dataDir, "antigravity.json");
            if (File.Exists(path) && new FileInfo(path).Length < 65536)
            {
                var parsed = Parse.Antigravity(File.ReadAllBytes(path));
                if (parsed.Count > 0 && parsed.All(r => r.Time < cutoff))
                    try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                else incoming.AddRange(parsed);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { warning = "Cannot read the latest Antigravity snapshot."; }

        var agyContexts = new List<SessionContext>();
        try
        {
            string sessionsPath = Path.Combine(dataDir, "antigravity-sessions.json");
            if (File.Exists(sessionsPath))
                agyContexts = Parse.AntigravitySessions(File.ReadAllBytes(sessionsPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { warning = "Cannot read Antigravity sessions. Showing saved readings."; }

        if (samples.RemoveAll(s => s.Time < cutoff || s.Time > now + 60) > 0) dirty = true;
        var valid = incoming.Where(s => s.Time >= cutoff && s.Time <= now + 60).ToArray();
        if (valid.Length != 0 && valid.Any(s => !samples.Contains(s)))
        {
            // Keep a direct weekly report over a cached terminal redraw in the same minute.
            var merged = samples.Concat(valid).OrderBy(s => s.Time)
                .GroupBy(s => (s.Id, s.Time / 60))
                .Select(g =>
                {
                    var last = g.Last();
                    if (!last.GeminiWeekly || last.Disabled || last.Reset == null) return last;
                    return g.LastOrDefault(s => s.FromReport && s.Reset == last.Reset) ?? last;
                })
                .OrderBy(s => s.Time).ToArray();
            if (!samples.SequenceEqual(merged))
            {
                samples.Clear();
                samples.AddRange(merged);
                dirty = true;
            }
        }
        if (dirty)
        {
            try
            {
                File.WriteAllBytes(history + ".tmp", JsonSerializer.SerializeToUtf8Bytes(
                    new History(earliest, samples.ToArray()), options));
                File.Move(history + ".tmp", history, true);
                dirty = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { warning = "History could not be saved."; }
        }
        var latest = samples.Where(s => s.Provider == "Codex").GroupBy(s => s.Key)
            .ToDictionary(g => g.Key, g => g.Max(s => s.Time));
        var result = samples.GroupBy(s => s.Id).Select(g => g.ToArray()).Where(series =>
        {
            var last = series[^1];
            // An Antigravity report may omit a group. Keep its own observation
            // time instead of making that group disappear or look freshly read.
            return last.Provider == "Antigravity" || last.Time == latest[last.Key];
        }).OrderBy(g => g[0].Provider == "Codex" ? 0 : 1).ThenBy(g => g[0].Name).ToArray();
        MergeContexts(codexSessions.Values.Select(s => s.ToContext(now)).OfType<SessionContext>()
            .Concat(agyContexts), now);
        var status = new Dashboard(result, warning, Contexts());
        warning = "";
        return status;
    }

    void Follow(string path, List<Reading> incoming)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        long length = stream.Length;
        if (!offsets.TryGetValue(path, out long pos) || pos > length)
        {
            pos = 0;
            codexSessions.Remove(path);
        }
        if (!codexSessions.TryGetValue(path, out var state))
        {
            state = new CodexSessionState();
            codexSessions[path] = state;
        }
        if (!state.MetaParsed && length > 0)
        {
            stream.Position = 0;
            var metaBuf = new byte[(int)Math.Min(length, 256 * 1024)];
            int metaRead = stream.ReadAtLeast(metaBuf, metaBuf.Length, throwOnEndOfStream: false);
            int metaEnd = Array.IndexOf(metaBuf, (byte)'\n', 0, metaRead);
            if (metaEnd >= 0)
            {
                Parse.CodexMeta(metaBuf.AsMemory(0, metaEnd), Path.GetFileNameWithoutExtension(path), state);
                state.MetaParsed = true;
            }
        }
        long start = Math.Max(pos, length - 512 * 1024);
        if (start == length) return;
        stream.Position = start;
        var data = new byte[length - start];
        var count = stream.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
        int index = 0;
        while (index < count)
        {
            int end = Array.IndexOf(data, (byte)'\n', index, count - index);
            if (end == -1) break;
            if (index > 0 || start == pos)
            {
                var slice = data.AsMemory(index, end - index);
                Parse.Codex(slice, incoming);
                if (state.Interactive) Parse.CodexContext(slice, state);
            }
            index = end + 1;
        }
        offsets[path] = start + index;
    }

    public void Dispose() => watcher?.Dispose();
}
