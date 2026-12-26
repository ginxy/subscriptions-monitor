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

// Runs on the monitor's background worker. A single instance owns the persisted
// cooldown, including while the dashboard is hidden or across app restarts.
public sealed class QuotaPolling
{
    public const int Interval = 600;
    const int ActivityWindow = 900;
    readonly string directory, config, clientHome;
    readonly Func<CancellationToken, Task<string>> fetch;
    readonly object gate = new();
    public sealed record State(bool Enabled = false, long Attempt = 0, long Success = 0,
        bool Paused = false, bool Failed = false);
    volatile State state = new();
    public State Current => state;
    public bool Checking { get; private set; }

    public QuotaPolling(string directory, string clientHome, Func<CancellationToken, Task<string>>? fetch = null)
    {
        this.directory = directory;
        this.clientHome = clientHome;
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
            Save(state with { Enabled = enabled, Paused = false, Failed = false });
        }
    }

    public static bool Due(State s, long now, bool visible, long activity, IEnumerable<Reading> latest)
    {
        if (!s.Enabled || s.Paused || now - s.Attempt < Interval) return false;
        if (s.Success == 0 || s.Failed || visible || activity >= now - ActivityWindow) return true;
        // Catch up on a missed reset after sleep. Don't keep requesting a
        // bucket that the provider stopped returning after its last reset.
        return latest.Any(r => r.Provider == "Antigravity" && !r.Disabled &&
            r.Reset > s.Success && r.Reset <= now);
    }

    long Activity()
    {
        // These are timestamps only. Do not use the CLI log folder or the
        // summaries database, which the quota command itself touches.
        static long Modified(string path) => File.Exists(path)
            ? new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds() : 0;
        return Math.Max(Modified(Path.Combine(directory, "capture.active")),
            Modified(Path.Combine(clientHome, "cache", "last_conversations.json")));
    }

    public async Task<List<Reading>> CheckAsync(long now, bool visible, IEnumerable<Reading> latest,
        CancellationToken cancellation)
    {
        lock (gate)
        {
            if (Checking || !state.Enabled || cancellation.IsCancellationRequested ||
                !Due(state, now, visible, Activity(), latest)) return new();
            // Persist the cooldown before starting a process. A crash must
            // never cause a loop of retries on restart.
            Save(state with { Attempt = now });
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
