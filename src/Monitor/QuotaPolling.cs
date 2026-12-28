using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Subscriptions;

// Runs on the monitor's background worker. Polls once immediately at app start
// and then every hour (or every 10 minutes for 1 hour when rebuilding missing
// or >5-day-old history).
public sealed class QuotaPolling
{
    public const int Interval = 3600;
    public const int BootstrapInterval = 600;
    public const int BootstrapDuration = 3600;
    public const int RetryInterval = 300;
    const int CrashCooldown = 60;
    readonly string directory, config;
    readonly Func<CancellationToken, Task<string>> fetch;
    readonly object gate = new();
    public sealed record State(bool Enabled = false, long Attempt = 0, long Success = 0,
        bool Paused = false, bool Failed = false, long BootstrapUntil = 0);
    volatile State state = new();
    bool startupChecked;
    public State Current => state;
    public bool Checking { get; private set; }

    public QuotaPolling(string directory, Func<CancellationToken, Task<string>>? fetch = null,
        bool resumeSchedule = false)
    {
        // An in-place dashboard update can resume the existing schedule without an extra check.
        startupChecked = resumeSchedule;
        this.directory = directory;
        this.fetch = fetch ?? ReadQuota;
        config = Path.Combine(directory, "quota-checks.json");
        try
        {
            if (File.Exists(config)) state = JsonSerializer.Deserialize<State>(File.ReadAllBytes(config)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        { state = new(Paused:true); }
    }

    void Save(State next)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(config + ".tmp", JsonSerializer.SerializeToUtf8Bytes(next));
        File.Move(config + ".tmp", config, true);
        state = next;
    }

    public void Enable(bool enabled)
    {
        lock (gate)
        {
            if (Checking) throw new InvalidOperationException("Check in progress. Try again in a moment.");
            if (enabled) startupChecked = false;
            Save(state with { Enabled = enabled, Paused = false, Failed = false, BootstrapUntil = enabled ? state.BootstrapUntil : 0 });
        }
    }

    public void ResetBootstrap()
    {
        lock (gate)
        {
            startupChecked = false;
            if (!Checking) Save(state with { BootstrapUntil = 0, Failed = false });
        }
    }

    public static bool NeedsBootstrap(IEnumerable<Reading[]> series, long now)
    {
        long cutoff = now - Collector.MaxAge;
        var allAgy = series.Where(s => s.Length > 0 && s[0].Provider == "Antigravity")
            .Select(s => s.Where(r => r.Time >= cutoff && r.Time <= now + 60).ToArray())
            .Where(s => s.Length > 0).ToArray();
        if (allAgy.Length == 0) return true;
        var active = allAgy.Select(s => s.Where(r => !r.Disabled && r.Level != null).ToArray())
            .Where(s => s.Length > 0).ToArray();
        if (active.Length == 0) return false;
        return !active.Any(s => s[^1].Time - s[0].Time >= Trend.MinForecastSpan);
    }

    public static bool InBootstrap(State s, long now) =>
        s.Enabled && !s.Paused && s.BootstrapUntil > 0 && (now < s.BootstrapUntil || s.Attempt < s.BootstrapUntil);

    public static bool Due(State s, long now, bool startup, bool needsBootstrap)
    {
        if (!s.Enabled || s.Paused) return false;
        if (s.Attempt > s.Success && !s.Failed && now - s.Attempt < CrashCooldown) return false;
        if (startup || s.Attempt == 0) return true;
        bool canStartBootstrap = needsBootstrap && (s.BootstrapUntil == 0 || now - s.BootstrapUntil >= Interval);
        int wait = s.Failed ? RetryInterval
            : (s.Attempt < s.BootstrapUntil || canStartBootstrap) ? BootstrapInterval
            : Interval;
        return now - s.Attempt >= wait;
    }

    public async Task<List<Reading>> CheckAsync(long now, IEnumerable<Reading[]> series,
        CancellationToken cancellation)
    {
        lock (gate)
        {
            bool needsBootstrap = NeedsBootstrap(series, now);
            if (Checking || !state.Enabled || cancellation.IsCancellationRequested ||
                !Due(state, now, !startupChecked, needsBootstrap)) return new();
            startupChecked = true;
            long bootstrapUntil = state.BootstrapUntil;
            if (needsBootstrap && (bootstrapUntil == 0 || now - bootstrapUntil >= Interval))
                bootstrapUntil = now + BootstrapDuration;
            // Persist the attempt before starting a process so a crash mid-flight
            // never causes a tight retry loop on restart.
            Save(state with { Attempt = now, BootstrapUntil = bootstrapUntil });
            Checking = true;
        }
        try
        {
            var json = await fetch(cancellation).ConfigureAwait(false);
            if (!UsageReport.ConfirmsNoUsage(json))
            {
                // Stay paused in memory even if the settings directory
                // becomes unwritable between the request and the reply.
                state = state with { Enabled = false, Paused = true };
                Save(state);
                return new();
            }
            long observed = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var rows = UsageReport.Read(json, observed);
            if (rows.Count == 0) throw new InvalidDataException();
            Save(state with { Success = observed, Failed = false });
            return rows;
        }
        catch (Exception) when (!cancellation.IsCancellationRequested)
        {
            if (state.Paused) return new();
            Save(state with { Failed = true });
            return new();
        }
        finally { lock (gate) Checking = false; }
    }

    async Task<string> ReadQuota(CancellationToken cancellation)
    {
        var cli = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "agy", "bin", "agy.exe");
        if (!File.Exists(cli)) throw new FileNotFoundException();
        var cwd = Directory.CreateDirectory(Path.Combine(directory, "quota-check"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        token.ThrowIfCancellationRequested();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(cli)
            {
                ArgumentList = { "usage", "--json" },
                WorkingDirectory = cwd.FullName,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            }
        };
        process.Start();
        process.StandardInput.Close();
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await Task.WhenAll(output, errors, process.WaitForExitAsync(token)).ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException();
            return await output.ConfigureAwait(false);
        }
        finally
        {
            // This is the process we started. Never stop existing CLI jobs.
            try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { }
        }
    }
}
