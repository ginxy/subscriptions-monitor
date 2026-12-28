using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Subscriptions;

class Checks
{
    static void Check(bool ok, string test)
    {
        if (!ok) throw new Exception("Failed: " + test);
        Console.WriteLine("PASS  " + test);
    }

    [STAThread]
    static void Main(string[] args)
    {
        var root = Directory.CreateTempSubdirectory("subscriptions-tests-");
        try
        {
            var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            // 48-hour sliding window + Two-State Boost/Stale exponential forecast
            var w0 = new Reading("Codex", "codex", 10080, time - 48 * 3600, time + 100 * 3600, 12);
            var w1 = w0 with { Time = time - 3600, Used = 26 };
            var w2 = w0 with { Time = time, Used = 28 };
            var t48 = new Trend([w0, w1, w2], time, 48);
            double rAvgExp = 16d / 48d;
            double expectedProj = 28 + rAvgExp * 100 + (2d - rAvgExp) * Trend.Tau * (1 - Math.Exp(-100 / Trend.Tau));
            double expectedNext1h = 28 + rAvgExp + (2d - rAvgExp) * Trend.Tau * (1 - Math.Exp(-1d / Trend.Tau));
            Check(Math.Abs(t48.Rate!.Value - rAvgExp) < 1e-6 && Math.Abs(t48.Measured!.Value - 2d) < 1e-6 &&
                Math.Abs(t48.Projected!.Value - expectedProj) < 1e-3 && t48.Projected < 70 &&
                Math.Abs(t48.Budget!.Value - 72d / 100d) < 1e-6, "48h boost/stale forecast dampens burst");
            Check(t48.Measured > t48.Budget && t48.ForecastPace < t48.Budget &&
                Math.Abs(t48.ForecastPace!.Value - (expectedProj - 28) / 100d) < 1e-4 &&
                Math.Abs(t48.NextHour!.Value - expectedNext1h) < 1e-4 &&
                t48.NextHour < t48.Projected, "non-linear ForecastPace stays under budget and NextHour matches 1h decay");

            // Flat/idle reading still predicts from 48h window without blanking out
            var flat = new Trend([w0, w1, w1 with { Time = time }], time, 48);
            double flatExpected = 26 + (14d / 48d) * 100 - (14d / 48d) * Trend.Tau * (1 - Math.Exp(-100 / Trend.Tau));
            Check(flat.Measured == 0 && flat.Projected != null && Math.Abs(flat.Projected.Value - flatExpected) < 1e-2 &&
                flat.ForecastPace > 0 && flat.NextHour > 26,
                "idle phase keeps 48h prediction and positive forecast pace");

            // Predictions remain available >1h after last reading (no 1h stale erasure) and H -> 0 converges to U_now
            var idleLater = new Trend([w0, w1, w2], time + 4 * 3600, 48);
            Check(!idleLater.Stale && idleLater.Projected != null && idleLater.Measured < 0.5 &&
                idleLater.Budget > t48.Budget, "predictions persist past 1h idle and burst decays");
            var nearReset = new Trend([w0, w1, w2], time + 100 * 3600 - 60, 48);
            Check(nearReset.Projected != null && Math.Abs(nearReset.Projected.Value - 28) < 0.05 &&
                nearReset.ForecastPace is double nfp && double.IsFinite(nfp) && nfp >= 0,
                "H -> 0 converges smoothly to U_now");
            Check(new Trend([w0, w1, w2], time + 100 * 3600, 48) is { Expired: true, Budget: null, Measured: null, Projected: null, ForecastPace: null, NextHour: null },
                "expired window hides metrics");

            // Early exhaustion on heavy 5h sprint solved on exponential curve
            var f0 = new Reading("Antigravity", "gemini-5h", 0, time - 3600, time + 2 * 3600, 30);
            var f1 = f0 with { Time = time, Used = 65 };
            var full = new Trend([f0, f1], time, 48);
            Check(full.Projected == 100 && full.Exhaustion is long ex && ex > time && ex < time + 2 * 3600 &&
                full.ForecastPace > full.Budget,
                "early exhaustion solved on boost/stale curve and forecast pace exceeds budget");

            // Reset inside 48h and minor downward backend dips do NOT erase past usage
            var prevCycle = new Reading("Antigravity", "gemini-5h", 0, time - 5 * 3600, time - 3 * 3600, 10);
            var prevCycleEnd = prevCycle with { Time = time - 3 * 3600 - 60, Used = 35 };
            var nextCycle = new Reading("Antigravity", "gemini-5h", 0, time, time + 4 * 3600, 4);
            var acrossReset = new Trend([prevCycle, prevCycleEnd, nextCycle], time, 48);
            Check(acrossReset.Projected != null && acrossReset.Points.Length == 3 && !acrossReset.NeedsData,
                "48h window retains past usage across cycle reset");
            var dip1 = new Reading("Antigravity", "gemini-weekly", 0, time - 3600, time + 80 * 3600, 27.0);
            var dip2 = dip1 with { Time = time - 1200, Used = 27.4 };
            var dip3 = dip1 with { Time = time - 600, Used = 27.2 };
            var dip4 = dip1 with { Time = time, Used = 27.5 };
            var withDip = new Trend([dip1, dip2, dip3, dip4], time, 48);
            Check(withDip.Projected != null && !withDip.NeedsData && withDip.Measured > 0,
                "minor backend dips do not erase forecast");
            WeeklyChecks(root.CreateSubdirectory("weekly").FullName, time);

            // Stale already-expired cached statusLine ping after a newer cycle is ignored (no false expiry or double count)
            var live5hA = new Reading("Antigravity", "gemini-5h", 0, time - 3600, time + 3600, 4.0);
            var live5hB = live5hA with { Time = time - 120, Used = 6.3 };
            var staleCached = new Reading("Antigravity", "gemini-5h", 0, time - 60, time - 5 * 3600, 18.85);
            var live5hC = live5hA with { Time = time, Used = 6.8 };
            var cleanRef = new Trend([live5hA, live5hB, live5hC], time, 48);
            var withStaleMid = new Trend([live5hA, live5hB, staleCached, live5hC], time, 48);
            var withStaleTail = new Trend([live5hA, live5hB, staleCached], time, 48);
            Check(withStaleMid.Points.Length == 3 && Math.Abs(withStaleMid.Rate!.Value - cleanRef.Rate!.Value) < 1e-6 &&
                !withStaleTail.Expired && withStaleTail.Current.Used == 6.3,
                "stale already-expired cached reset ping is filtered out");

            // Interleaved unexpired reset clocks coalesce per cycle without double-counting 48h usage
            var rA1 = new Reading("Codex", "codex", 10080, time - 7200, time + 120 * 3600, 2);
            var rB1 = new Reading("Codex", "codex", 10080, time - 3600, time + 140 * 3600, 0);
            var rA2 = rA1 with { Time = time - 1800, Used = 3 };
            var rB2 = rB1 with { Time = time, Used = 1 };
            var interleaved = new Trend([rA1, rB1, rA2, rB2], time, 48);
            var separated = new Trend([rA1, rA2, rB1, rB2], time, 48);
            Check(interleaved.Rate != null && separated.Rate != null &&
                Math.Abs(interleaved.Rate.Value - separated.Rate.Value) < 0.05 && interleaved.Measured is > 0.5 and < 2.0,
                "interleaved reset clocks coalesce by cycle without double-counting");

            // >5-day-old readings discarded completely -> Need new data to calculate predictions
            var old5d = new Reading("Antigravity", "gemini-weekly", 0, time - Collector.MaxAge - 3600, time + 48 * 3600, 20);
            var discarded = new Trend([old5d], time, 48);
            Check(discarded.Stale && discarded.Projected == null && discarded.ForecastPace == null &&
                discarded.NextHour == null && discarded.NeedsData &&
                discarded.Status == Trend.NeedDataStatus, ">5-day readings discarded with need-data status");
            var oneFresh = new Reading("Antigravity", "gemini-weekly", 0, time, time + 80 * 3600, 25);
            var afterDiscard = new Trend([old5d, oneFresh], time, 48);
            Check(afterDiscard.Projected == null && afterDiscard.ForecastPace == null &&
                afterDiscard.NextHour == null && afterDiscard.NeedsData, "1 fresh reading after >5d discard needs new data");
            var tenMin = new Trend([old5d, oneFresh with { Time = time - 600, Used = 24.8 }, oneFresh], time, 48);
            Check(tenMin.Projected != null && !tenMin.NeedsData, "10 minutes of new data unlocks prediction");

            // Count-based quota still works
            var countA = new Reading("Antigravity", "custom", 10080, time - 3600, time + 6 * 3600, null, 10);
            var countB = countA with { Time = time, Remaining = 9 };
            var count = new Trend([countA, countB], time, 48);
            Check(count.Measured == 1 && count.Projected is > 0 and < 9 &&
                count.ForecastPace > 0 && count.NextHour is double c1 && c1 > count.Projected && c1 < 9, "count quota forecast");
            var agy = Parse.Antigravity(Encoding.UTF8.GetBytes("""
                {"Observed":"2026-02-02T12:00:00Z","Buckets":{"Gemini":{"Fraction":0.75},"ThirdParty":{"Remaining":0},"other":{}}}
                """));
            Check(agy.Count == 3 && agy[0].Used == 25 && agy[1].Remaining == 0 && agy[2].Level == null, "Antigravity balances");
            var report = UsageReport.Read("""
              {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[
                {"name":"Gemini Models","buckets":[{"bucket_id":"gemini-5h","remaining_fraction":0.75,"reset_in_seconds":1200},
                {"name":"Weekly Limit Remaining","remaining_fraction":1}]},
                {"name":"Claude and GPT models","buckets":[{"name":"Five Hour Limit Remaining","remaining_amount":0}]}
              ]}}}
              """, time);
            Check(report.Count == 3 && report[0].Key == "gemini-5h" && report[0].Used == 25 && report[0].Reset == time+1200
                  && report[1].Key == "gemini-weekly" && report[2].Key == "3p-5h", "local usage report import");
            Check(UsageReport.Read("""{"status":"SUCCESS","usage":{"total_tokens":123}}""",time).Count == 0,
                "ignore unrelated model usage");
            PollingChecks(root.CreateSubdirectory("polling").FullName, time, report[0]);
            using (var reports = new Collector(root.CreateSubdirectory("reports").FullName,root.FullName))
            {
                reports.Import(report);
                Check(reports.Refresh(time+1201).Series.Length == 3,"initial report");
                var second = report[0] with { Time = time + 1250, Used = 2, Reset = time + 19200 };
                reports.Import([second]);
                var updated = reports.Refresh(time+1250);
                var five = new Trend(updated.Series.Single(x => x[0].Key=="gemini-5h"), time+1250, 48);
                Check(updated.Series.Length == 3 && five.Current.Used == 2 && !five.Expired && five.Points.Length == 2
                    && five.Budget > 0 && five.Projected != null, "new five-hour window replaces expired data and retains 48h history");
                // Collector completely discards >5-day-old readings and stale antigravity.json
                var staleSnap = Path.Combine(root.FullName, "reports", "antigravity.json");
                File.WriteAllText(staleSnap, JsonSerializer.Serialize(new {
                    Observed = DateTimeOffset.FromUnixTimeSeconds(time - Collector.MaxAge - 3600),
                    Buckets = new { g = new { Fraction = 0.5, Reset = time + 10000 } }
                }));
                var purged = reports.Refresh(time + Collector.MaxAge + 2000);
                Check(purged.Series.Length == 0 && !File.Exists(staleSnap), "collector discards readings older than 5 days");
            }
            var settings = Path.Combine(root.FullName, "settings.json");
            File.WriteAllText(settings, "{ \"other\": 123 }\n");
            var integration = new Integration(settings, Environment.ProcessPath!);
            integration.Set(true);
            Check(integration.Status()=="Enabled","integration enabled");
            integration.Set(false);
            Check(File.ReadAllText(settings) == "{ \"other\": 123 }\n", "integration removed");
            File.WriteAllText(settings, "{\"statusLine\":{}}");
            try { integration.Set(true); } catch (InvalidOperationException) { }
            Check(integration.Status()=="Custom command","existing settings preserved");
            string dir = root.CreateSubdirectory("sessions").FullName;
            string file = Path.Combine(dir, "test.jsonl");
            string Event(long at, int percent) => JsonSerializer.Serialize(new {
                timestamp = DateTimeOffset.FromUnixTimeSeconds(at), type = "event_msg",
                payload = new { type = "token_count", rate_limits = new {
                    limit_id = "codex", primary = new { window_minutes = 300, used_percent = percent, resets_at = time + 4000 },
                    secondary = new { window_minutes = 10080, used_percent = 3, resets_at = time + 50000 } } }
            });
            var first = Event(time - 3600, 12);
            File.WriteAllText(file, "PRIVATE PROMPT\nnot json\n"+first+"\n"+first+"\n"+Event(time, 16));
            using (var collector = new Collector(root.FullName,dir))
            {
                var d = collector.Refresh(time,true);
                Check(d.Series.Length == 2 && d.Series.All(g=>g.Length==1), "deduplicate and ignore partial lines");
                File.AppendAllText(file, "\n"+Event(time-1200, 15)+"\n");
                d = collector.Refresh(time,true);
                Check(d.Series.All(g=>g.Length==3 && g.Last().Time==time), "completed and out-of-order events");
                Check(!File.ReadAllText(Path.Combine(root.FullName,"history.json")).Contains("PRIVATE"),"sanitized persistence");
            }
            using (var collector = new Collector(root.FullName,dir))
            {
                Check(collector.Refresh(time,true).Series.All(g=>g.Length==3), "restart");
                Check(collector.Refresh(time,true,true).Series.Length==0,"clear history");
                File.WriteAllText(file,Event(time+3,23)+"\n");
                Check(collector.Refresh(time+5,true).Series.All(g=>g.Length==1),"rotation");
            }
            ContextChecks(root.CreateSubdirectory("contexts").FullName, time);
            if (args.Contains("--preview") || args.Contains("--visibility"))
                Preview(root.CreateSubdirectory("preview").FullName, args.Contains("--visibility"));
        }
        finally { root.Delete(true); }
    }

    static void PollingChecks(string directory, long now, Reading five)
    {
        const string ok = """
            {"status":"SUCCESS","num_turns":0,"usage":{"input_tokens":0,"output_tokens":0,"thinking_tokens":0,"cache_read_tokens":0,"total_tokens":0},
             "command":{"name":"usage","data":{"groups":[{"name":"Gemini Models","buckets":[
              {"id":"gemini-5h","window":"5h","remaining_fraction":0.75,"reset_time":"2027-01-01T00:00:00Z"}]}]}}}
            """;
        Check(UsageReport.ConfirmsNoUsage(ok), "quota-only response");
        foreach (var key in new[] { "input_tokens", "output_tokens", "thinking_tokens", "cache_read_tokens", "total_tokens", "num_turns" })
            Check(!UsageReport.ConfirmsNoUsage(ok.Replace($"\"{key}\":0", $"\"{key}\":1")), "reject nonzero " + key);
        Check(!UsageReport.ConfirmsNoUsage(ok.Replace("total_tokens","missing")) &&
            !UsageReport.ConfirmsNoUsage("bad json") &&
            !UsageReport.ConfirmsNoUsage(ok.Replace("\"usage\",\"data\"", "\"prompt\",\"data\"")), "missing or unrelated response");
        int calls = 0;
        string reply = ok;
        QuotaPolling Make(bool resume = false) => new(directory, _ =>
        {
            calls++;
            return System.Threading.Tasks.Task.FromResult(reply);
        }, resumeSchedule: resume);
        var p = Make();
        int Tick(long at, Reading[][] series) => p.CheckAsync(at, series, default).GetAwaiter().GetResult().Count;
        Reading[][] empty = [];
        Check(Tick(now, empty) == 0 && calls == 0, "background checks opt in only");
        p.Enable(true);

        // Cold-start / >5-day discarded history: immediate poll + every 10m for 1 hour, then hourly
        var history = new System.Collections.Generic.List<Reading>();
        int RunStep(long at)
        {
            var rows = p.CheckAsync(at, history.Count > 0 ? [history.ToArray()] : [], default).GetAwaiter().GetResult();
            if (rows.Count > 0) history.Add(five with { Time = at });
            return rows.Count;
        }
        Check(RunStep(now) == 1 && calls == 1, "immediate poll on startup/bootstrap");
        Check(RunStep(now + 599) == 0 && calls == 1, "bootstrap respects 10m interval");
        for (int m = 1; m <= 6; m++)
            Check(RunStep(now + m * 600) == 1 && calls == 1 + m, $"bootstrap 10m check #{m}");
        Check(RunStep(now + 4200) == 0 && calls == 7, "after 1h exception, switches to hourly (no 70m check)");
        Check(RunStep(now + 7199) == 0 && calls == 7, "hourly interval holds until 60m after last check");
        Check(RunStep(now + 7200) == 1 && calls == 8, "normal hourly poll fires after 1 hour");

        p = Make(resume: true);
        Check(RunStep(now + 7250) == 0 && calls == 8, "update restart does not trigger an extra quota check");

        // Fresh application startup with existing <5d history polls once immediately, then hourly
        p = Make();
        Check(RunStep(now + 7300) == 1 && calls == 9, "new app start polls once immediately with existing history");
        Check(RunStep(now + 7900) == 0 && calls == 9, "no 10m bootstrap when <5d history already exists");
        Check(RunStep(now + 10899) == 0 && calls == 9, "waits full hour after startup poll");
        Check(RunStep(now + 10900) == 1 && calls == 10, "polls again after 1 hour");

        // Zero-token safety pause persists across restarts
        reply = ok.Replace("\"num_turns\":0", "\"num_turns\":1");
        Check(RunStep(now + 14500) == 0 && p.Current.Paused && !p.Current.Enabled, "safety pause");
        p = Make();
        Check(RunStep(now + 18100) == 0 && p.Current.Paused && calls == 11, "pause survives restart");
        p.Enable(true);
        p.Enable(false);
        Check(RunStep(now + 21700) == 0 && calls == 11, "disable persisted checks");
    }

    static void WeeklyChecks(string directory, long now)
    {
        long reset = now + 20 * 3600;
        Reading Sample(int minutes, double used) =>
            new("Antigravity", "gemini-weekly", 0, now - minutes * 60, reset, used);
        var start = Sample(48 * 60, 32);
        var high = Sample(160, 61.76676);
        var last = Sample(80, 65);
        var low = Sample(55, .13459);
        var old = Sample(12, 61.05646);
        var next = Sample(10, 1.70057);
        var replay = Sample(7, 61.76676);
        var latest = Sample(0, 2.2401);
        var isolated = new Trend([start, high, last, low], now, 48);
        Check(isolated.Current == last && isolated.Unconfirmed == low && isolated.Points.Length == 3,
            "isolated weekly drop waits for confirmation without changing the clock");
        var corrected = new Trend([start, high, last, low, old, next, replay, latest], now, 48);
        double expected = 65 - 32 + 2.2401 - .13459;
        Check(corrected.Current == latest && corrected.Points.SequenceEqual(new[] { start, high, last, low, next, latest })
            && Math.Abs(corrected.Rate!.Value - expected / 48) < 1e-6 && corrected.Measured is > 2 and < 3
            && corrected.Projected is > 10 and < 25 && corrected.Exhaustion == null,
            "same-clock weekly adjustment preserves 48h burn and excludes interleaved stale readings");
        var single = new Trend([start, high, last, low, old, next, replay], now, 48);
        Check(single.Current == next && single.Unconfirmed == replay && single.Projected is < 25,
            "cached high cannot cause false weekly exhaustion");
        var direct = UsageReport.Read("""
            {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[{"buckets":[
            {"bucket_id":"gemini-weekly","remaining_fraction":0.9986541,"reset_in_seconds":75300}]}]}}}
            """, low.Time).Single();
        var confirmed = new Trend([start, high, last, direct, old, replay], now, 48);
        Check(confirmed.Current == direct && confirmed.Current.Reset == reset && confirmed.Projected is < 25,
            "direct report accepts a lower balance immediately and stale replies cannot undo it");
        var duplicate = new Trend([start, high, last, direct, old, old with { Time = now }], now, 48);
        Check(duplicate.Current == direct, "repeated identical redraws cannot confirm a jump");
        var spike = new Trend([start, high, last, direct, Sample(10, 8), Sample(0, 9)], now, 48);
        Check(spike.Current.Used == 9 && spike.Unconfirmed == null, "distinct readings confirm a real weekly surge");
        var renewed = Sample(0, 0) with { Reset = now + 168 * 3600 };
        Check(new Trend([start, high, last, renewed], now, 48).Current == renewed,
            "a changed weekly reset clock starts immediately");

        long minute = now / 60 * 60 - 120;
        var report = direct with { Time = minute };
        using (var collector = new Collector(directory, directory))
        {
            collector.Import([last, report, replay with { Time = minute + 15 }]);
            collector.Refresh(now);
        }
        using var restarted = new Collector(directory, directory);
        var series = restarted.Refresh(now).Series.Single();
        Check(series.Length == 2 && series[^1] == report && new Trend(series, now, 48).Current == report,
            "weekly report wins its minute and survives restart");
    }

    static void ContextChecks(string directory, long now)
    {
        // Compaction threshold hints
        var low = new SessionContext("Antigravity", "aaaa1111bbbb2222", "repo-a", "Gemini Carbon (High)", 45, 230000, 524288, "idle", now);
        var mid = low with { UsedPercent = 64.2 };
        var high = low with { UsedPercent = 82.0 };
        Check(low.CompactionHint == "Healthy" && mid.CompactionHint == "Consider /compact" &&
            high.CompactionHint == "Compact recommended", "context compaction threshold hints");

        // Codex interactive vs subagent vs headless exec + compaction drop + task_complete idle transition
        string dataDir = Directory.CreateDirectory(Path.Combine(directory, "data")).FullName;
        string sessDir = Directory.CreateDirectory(Path.Combine(directory, "sessions")).FullName;
        string interactiveFile = Path.Combine(sessDir, "interactive.jsonl");
        string subagentFile = Path.Combine(sessDir, "subagent.jsonl");
        string execFile = Path.Combine(sessDir, "exec.jsonl");
        string Meta(string id, object source, string originator, object? threadSource, string cwd) => JsonSerializer.Serialize(new {
            timestamp = DateTimeOffset.FromUnixTimeSeconds(now - 600), type = "session_meta",
            payload = new { id, source, originator, thread_source = threadSource, cwd, base_instructions = "PRIVATE_INSTRUCTIONS" }
        });
        string Turn(long at, string model, string effort, string cwd) => JsonSerializer.Serialize(new {
            timestamp = DateTimeOffset.FromUnixTimeSeconds(at), type = "turn_context",
            payload = new { model, effort, cwd }
        });
        string Tok(long at, long lastTotal, long cumTotal, long window, int pct) => JsonSerializer.Serialize(new {
            timestamp = DateTimeOffset.FromUnixTimeSeconds(at), type = "event_msg",
            payload = new {
                type = "token_count",
                info = new {
                    total_token_usage = new { input_tokens = cumTotal, output_tokens = 0, total_tokens = cumTotal },
                    last_token_usage = new { input_tokens = lastTotal - 100, output_tokens = 100, total_tokens = lastTotal },
                    model_context_window = window
                },
                rate_limits = new { limit_id = "codex", primary = new { window_minutes = 10080, used_percent = pct, resets_at = now + 50000 } }
            }
        });
        string Done(long at) => JsonSerializer.Serialize(new {
            timestamp = DateTimeOffset.FromUnixTimeSeconds(at), type = "event_msg",
            payload = new { type = "task_complete" }
        });

        File.WriteAllText(interactiveFile, string.Join("\n",
            Meta("conv-main-1", "vscode", "codex-tui", "user", @"C:\Users\secretuser\work\my-app"),
            Turn(now - 120, "gpt-6.3-astra", "high", @"C:\Users\secretuser\work\my-app"),
            Tok(now - 60, 210000, 9500000, 258400, 20)) + "\n");
        File.WriteAllText(subagentFile, string.Join("\n",
            Meta("conv-sub-1", new { subagent = new { parent_thread_id = "conv-main-1" } }, "codex-tui", "subagent", @"C:\Users\secretuser\work\my-app"),
            Turn(now - 50, "gpt-6.3-astra", "medium", @"C:\Users\secretuser\work\my-app"),
            Tok(now - 40, 240000, 240000, 258400, 21)) + "\n");
        File.WriteAllText(execFile, string.Join("\n",
            Meta("conv-exec-1", "exec", "codex_exec", "user", @"C:\Users\secretuser\work\batch"),
            Turn(now - 30, "gpt-6.3-astra", "medium", @"C:\Users\secretuser\work\batch"),
            Tok(now - 20, 250000, 250000, 258400, 22)) + "\n");

        using (var collector = new Collector(dataDir, sessDir))
        {
            var d = collector.Refresh(now, true);
            Check(d.Series.Length == 1 && d.Series[0][^1].Used == 22, "subagent and exec rate limits still feed quota");
            Check(d.Contexts.Length == 1 && d.Contexts[0].Provider == "Codex" && d.Contexts[0].Folder == "my-app" &&
                d.Contexts[0].Model == "gpt-6.3-astra (high)" && d.Contexts[0].UsedTokens == 210000 &&
                d.Contexts[0].WindowTokens == 258400 && d.Contexts[0].CompactionHint == "Compact recommended" &&
                d.Contexts[0].State == "working" && !d.Contexts[0].Title.Contains("secretuser"),
                "interactive Codex context tracked while excluding subagents and exec");

            // Compaction drop + task_complete transitions to idle
            File.AppendAllText(interactiveFile, Tok(now - 10, 42000, 9600000, 258400, 23) + "\n" + Done(now - 9) + "\n");
            d = collector.Refresh(now, true);
            Check(d.Contexts.Length == 1 && d.Contexts[0].UsedTokens == 42000 && d.Contexts[0].UsedPercent < 20 &&
                d.Contexts[0].CompactionHint == "Healthy" && d.Contexts[0].State == "idle",
                "Codex compaction drops context and task_complete marks idle");

            // Antigravity sessions: idle and same-folder sessions remain independent
            var agyFile = Path.Combine(dataDir, "antigravity-sessions.json");
            File.WriteAllText(agyFile, JsonSerializer.Serialize(new {
                Sessions = new System.Collections.Generic.Dictionary<string, object> {
                    ["1111222233334444"] = new { Folder = "subscriptions-monitor", Model = "Gemini Carbon (High)", UsedPercent = 72.5, UsedTokens = 380000L, WindowTokens = 524288L, State = "idle", Observed = now - 600 },
                    ["5555666677778888"] = new { Folder = "subscriptions-monitor", Model = "Gemini Helium (High)", UsedPercent = 18.0, UsedTokens = 94000L, WindowTokens = 524288L, State = "idle", Observed = now - 30 },
                    ["9999aaaabbbbcccc"] = new { Folder = "other-repo", Model = "Gemini Neon (High)", UsedPercent = 62.0, UsedTokens = 325000L, WindowTokens = 524288L, State = "working", Observed = now - 20 },
                    ["ddddeeeeffff0000"] = new { Folder = "expired-repo", Model = "Gemini Neon (High)", UsedPercent = 91.0, UsedTokens = 477000L, WindowTokens = 524288L, State = "idle", Observed = now - 7 * 86400 }
                }
            }));
            d = collector.Refresh(now, true);
            Check(d.Contexts.Length == 5 && d.Contexts.Any(c => c.Folder == "expired-repo") &&
                d.Contexts.Count(c => c.Folder == "subscriptions-monitor") == 2 &&
                d.Contexts[0].UsedPercent == d.Contexts.Max(c => c.UsedPercent),
                "idle and same-folder sessions stay visible, fullest first");

            var key = d.Contexts.Single(c => c.Provider == "Codex").Key;
            collector.SetHidden(key, true);
            File.AppendAllText(interactiveFile, Tok(now - 1, 50000, 9700000, 258400, 24) + "\n");
            d = collector.Refresh(now, true);
            Check(d.Contexts.Single(c => c.Hidden) is { UsedTokens: 50000 } && d.Contexts.Length == 5,
                "hidden sessions receive new readings without reappearing");

            File.WriteAllText(agyFile, JsonSerializer.Serialize(new {
                Sessions = new System.Collections.Generic.Dictionary<string, object> {
                    ["1111222233334444"] = new { Folder = "subscriptions-monitor", Model = "Gemini Carbon (High)", UsedPercent = 72.5, UsedTokens = 380000L, WindowTokens = 524288L, State = "working", Observed = now - 120 },
                    ["5555666677778888"] = new { Folder = "subscriptions-monitor", Model = "Gemini Helium (High)", UsedPercent = 18.0, UsedTokens = 94000L, WindowTokens = 524288L, State = "idle", Observed = now - 30 }
                }
            }));
            d = collector.Refresh(now, true);
            Check(d.Contexts.Count(c => c.Provider == "Antigravity" && c.Folder == "subscriptions-monitor") == 2,
                "concurrently working session in same folder stays visible");

            File.Delete(interactiveFile);
            File.Delete(agyFile);
            using var restarted = new Collector(dataDir, sessDir);
            d = restarted.Refresh(now + 8 * 86400, true);
            Check(d.Contexts.Length == 5 && d.Contexts.Single(c => c.Hidden).Time == now - 1 &&
                d.Series.Length == 0, "restart preserves visibility and last reading beyond quota retention without sources");
            restarted.SetHidden(key, false);
            using var restored = new Collector(dataDir, sessDir);
            Check(restored.Refresh(now, true).Contexts.All(c => !c.Hidden), "manual restore survives restart");
            File.WriteAllText(agyFile, "{}");
            // Clear history wipes active contexts and deletes antigravity-sessions.json
            d = restored.Refresh(now, true, true);
            using var cleared = new Collector(dataDir, sessDir);
            Check(cleared.Refresh(now, true).Contexts.Length == 0 && d.Contexts.Length == 0 && !File.Exists(agyFile), "clear history resets active session contexts");
        }

        // Terminal focus metadata parsing and pure resolution helpers
        var parsedWithMeta = Parse.AntigravitySessions(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new {
            Sessions = new System.Collections.Generic.Dictionary<string, object> {
                ["aaaa1111bbbb2222"] = new { Folder = "my-app", Model = "Orchestrator (Neon)", UsedPercent = 40.0, State = "working", Observed = now, Pid = 12345, PTermId = "A1B2C3D4" },
                ["cccc3333dddd4444"] = new { Folder = "other-app", Model = "Orchestrator (Neon)", UsedPercent = 30.0, State = "idle", Observed = now, Pid = -5, PTermId = "not-hex!" }
            }
        })));
        var sGood = parsedWithMeta.Single(s => s.Session == "aaaa1111bbbb2222");
        var sBad = parsedWithMeta.Single(s => s.Session == "cccc3333dddd4444");
        Check(sGood.Pid == 12345 && sGood.PTermId == "a1b2c3d4" && sBad.Pid == null && sBad.PTermId == null,
            "Antigravity session parser accepts valid Pid/PTermId and sanitizes invalid values");

        const string ptermSample = """
            ID         NAME                 SHELL        STATE          PID      UPTIME       CWD
            -----------------------------------------------------------------------------------------------
            a1b2c3d4   subs-monitor         Git Bash     Attached(1)    12345    1d 01h 58m   C:\Users\Jane Doe\subscriptions-monitor
            1234abcd   demo-framework       Git Bash     Background     23456    1d 00h 33m   C:\Users\Jane Doe\demo-framework
            deadbeef   old-job              PowerShell   Exited(0)      9999     00h 05m 10s  C:\Users\Jane Doe\old-job
            """;
        var ptermRows = TerminalFocus.ParsePTermList(ptermSample);
        Check(ptermRows.Count == 3 &&
            ptermRows[0] is { Id: "a1b2c3d4", Name: "subs-monitor", Running: true, Attached: true, Pid: 12345, Cwd: @"C:\Users\Jane Doe\subscriptions-monitor" } &&
            ptermRows[1] is { Id: "1234abcd", Name: "demo-framework", Running: true, Attached: false, Pid: 23456 } &&
            ptermRows[2] is { Id: "deadbeef", Running: false, Attached: false },
            "ParsePTermList parses fixed-width columns with spaces in shell, uptime and cwd");

        Check(TerminalFocus.TitleContainsFolder("my-app - PowerShell", "my-app") &&
            TerminalFocus.TitleContainsFolder("[PTerm] my-app (a1b2c3d4)", "my-app") &&
            TerminalFocus.TitleContainsFolder(@"C:\work\my-app", "my-app") &&
            !TerminalFocus.TitleContainsFolder("my-app-2 - PowerShell", "my-app") &&
            !TerminalFocus.TitleContainsFolder("super_my-app", "my-app"),
            "TitleContainsFolder matches exact folder token boundaries");

        var byPid = new System.Collections.Generic.Dictionary<int, TerminalFocus.ProcEntry> {
            [18404] = new(18404, 1000, "WindowsTerminal.exe"),
            [16332] = new(16332, 18404, "powershell.exe"),
            [26008] = new(26008, 16332, "agy.EXE"),
            [13712] = new(13712, 18372, "powershell.exe"),
            [2360] = new(2360, 13712, "codex.exe"),
            [23932] = new(23932, 2360, "codex.exe"),
            [3144] = new(3144, 2360, "codex.exe")
        };
        var children = byPid.Values.GroupBy(p => p.ParentPid).ToDictionary(g => g.Key, g => g.ToList());
        var anc = TerminalFocus.GetInteractiveAncestors(26008, byPid);
        var rootCodex = TerminalFocus.FindRootAgentPids("codex.exe", byPid);
        Check(anc.SequenceEqual([26008, 16332]) &&
            rootCodex.SequenceEqual([2360]) &&
            TerminalFocus.HasDescendantExe(13712, "codex.exe", children) &&
            !TerminalFocus.HasDescendantExe(16332, "codex.exe", children),
            "TerminalFocus stops ancestor walk before WindowsTerminal, filters codex daemons, and checks descendants");
    }

    static Button? FindAction(DependencyObject node)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is Button { Content: "×" or "Restore" } button) return button;
            if (FindAction(child) is Button action) return action;
        }
        return null;
    }

    static void Preview(string scratch, bool visibilityTest)
    {
        var app = new App();
        app.InitializeComponent();
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SubscriptionsMonitor");
        if (visibilityTest)
        {
            var sample = new SessionContext("Codex", "abc123", "project", "model", 83, 83000, 100000, "idle",
                DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeSeconds());
            File.WriteAllText(Path.Combine(scratch, "session-contexts.json"), JsonSerializer.Serialize(new[] { sample }));
        }
        else
        {
            foreach (var name in new[] { "history.json", "antigravity.json", "antigravity-sessions.json", "session-contexts.json" })
                if (File.Exists(Path.Combine(local,name))) File.Copy(Path.Combine(local,name),Path.Combine(scratch,name));
        }
        var window = new MainWindow(new Collector(scratch, scratch)) { ShowInTaskbar=false, Left=-6000, Top=-6000, WindowStartupLocation=WindowStartupLocation.Manual };
        string tip = "";
        window.TrayChanged += text => tip = text;
        window.ShowActivated = false;
        window.Show();
        window.Dispatcher.BeginInvoke(window.Start);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_,_) =>
        {
            timer.Stop();
            var codex = (ItemsControl)window.FindName("CodexRows");
            var agy = (ItemsControl)window.FindName("AgyRows");
            var ctx = (ItemsControl)window.FindName("ContextRows");
            var paceMeter = (FrameworkElement)window.FindName("PaceMeter");
            var forecastMeter = (FrameworkElement)window.FindName("ForecastMeter");
            Console.WriteLine($"Codex rows: {codex.Items.Count}, Antigravity rows: {agy.Items.Count}, Context rows: {ctx.Items.Count}");
            if (paceMeter.Visibility == Visibility.Visible)
                Check(forecastMeter.Visibility == Visibility.Visible, "forecast pace meter visible for active forecastable row");
            if (visibilityTest)
            {
                var toggle = (Button)window.FindName("HiddenSessions");
                void Click(Button b)
                {
                    b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    window.UpdateLayout();
                }
                Check(ctx.Items.Count == 1 && tip.Contains("Ctx 83%"), "idle session appears in dashboard and tray");
                Click(FindAction(ctx)!);
                Check(ctx.Items.Count == 0 && toggle.IsVisible && !tip.Contains("Ctx"), "hide last row and exclude from tray");
                Click(toggle);
                Check(ctx.Items.Count == 1 && FindAction(ctx)!.Content.Equals("Restore"), "show hidden sessions");
                Click(FindAction(ctx)!);
                Check(ctx.Items.Count == 1 && !toggle.IsVisible && tip.Contains("Ctx 83%"), "restore last hidden row");
            }
            else
            {
                var bmp = new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);
                bmp.Render((Visual)window.Content);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                using (var file = File.Create("bin/preview.png")) encoder.Save(file);
            }
            window.Close();
            Check(!window.IsVisible, "close hides dashboard");
            window.Stop();
            app.Shutdown();
        };
        timer.Start();
        app.Run();
    }
}
