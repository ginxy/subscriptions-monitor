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
            var a = new Reading("Codex", "codex", 10080, time - 3600, time + 21600, 42);
            var b = a with { Time = time, Used = 48 };
            Trend Run(Reading last, long delta = 0) => new([a,last], time + delta, 1);
            var t = Run(b);
            Check(t.Rate == 6 && t.Projected == 84 && Math.Abs(t.Budget!.Value - 52d/6) < .001, "forecast and sustainable rate");
            var later = Run(b, 1800);
            Check(later.Budget > t.Budget && Math.Abs(later.Budget!.Value - 52d/5.5) < .001 &&
                later.Projected == t.Projected, "budget advances with clock without inventing usage");
            Check(Run(b,21600).Budget == null && Run(b,21600).Measured == null, "expired budget hidden");
            var early = Run(b with { Time = time - 3000 });
            Check(early.Measured == 36 && early.Projected == null, "early measured pace before projection");
            Check(Run(b with {Used = 42}).Measured == 0, "flat usage explicitly measured as zero");
            var full = Run(b with {Used = 71});
            Check(full.Exhaustion == time + 3600 && full.Projected == 100, "early exhaustion");
            Check(Run(b with {Reset = b.Reset + 3}).Rate == 6, "reset drift");
            Check(Run(b with {Reset = b.Reset + 900}).Rate == null, "new cycle");
            Check(Run(b with {Used = 40}).Rate == null, "correction");
            Check(Run(b,4000).Projected == null && Run(b,21600).Expired, "stale and expired");
            Check(Run(b with {Time = time - 3000}).Rate == null, "short interval");
            Check(Run(b with {Used = 42}).Projected == null, "coarse values");
            var count = new Trend([a with { Used = null, Remaining = 10 }, b with {Used = null, Remaining = 9}],time,1);
            Check(count.Rate == 1 && count.Projected == 3, "count quota");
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
                var five = new Trend(updated.Series.Single(x => x[0].Key=="gemini-5h"), time+1250, 1);
                Check(updated.Series.Length == 3 && five.Current.Used == 2 && !five.Expired && five.Points.Length == 1
                    && five.Budget > 0 && five.Measured == null, "new five-hour window replaces expired data and retains other buckets");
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
            if (args.Contains("--preview")) Preview(root.CreateSubdirectory("preview").FullName);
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
        QuotaPolling Make() => new(directory, directory, _ =>
        {
            calls++;
            return System.Threading.Tasks.Task.FromResult(reply);
        });
        var p = Make();
        int Tick(long at, bool visible = true) => p.CheckAsync(at,visible, [five], default).GetAwaiter().GetResult().Count;
        Check(Tick(now)==0 && calls==0, "background checks opt in only");
        p.Enable(true);
        Check(Tick(now,false)==1 && calls==1, "initial tray check");
        p = Make();
        Check(Tick(now+599)==0 && calls==1, "restart preserves cooldown");
        Check(Tick(now+600,false)==0 && calls==1, "quiet while idle");
        Check(QuotaPolling.Due(p.Current, now+600,false,now+500,[five]), "recent headless activity");
        Check(Tick(now+1200,false)==1 && calls==2, "reset while in tray");
        reply = ok.Replace("\"num_turns\":0", "\"num_turns\":1");
        Check(Tick(now+1800)==0 && p.Current.Paused && !p.Current.Enabled, "safety pause");
        p = Make();
        Check(Tick(now+2400)==0 && p.Current.Paused && calls==3, "pause survives restart");
        p.Enable(true);
        p.Enable(false);
        Check(Tick(now+3000)==0 && calls==3,"disable persisted checks");
    }

    // Optional real local preview. The normal tests above use only synthetic data.
    static void Preview(string scratch)
    {
        var app = new App();
        app.InitializeComponent();
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SubscriptionsMonitor");
        foreach (var name in new[] { "history.json", "antigravity.json" })
            if (File.Exists(Path.Combine(local,name))) File.Copy(Path.Combine(local,name),Path.Combine(scratch,name));
        var window = new MainWindow(new Collector(scratch, scratch)) { ShowInTaskbar=false, Left=-6000, Top=-6000, WindowStartupLocation=WindowStartupLocation.Manual };
        window.Show();
        window.Dispatcher.BeginInvoke(window.Start);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_,_) =>
        {
            timer.Stop();
            var codex = (ItemsControl)window.FindName("CodexRows");
            var agy = (ItemsControl)window.FindName("AgyRows");
            Console.WriteLine($"Codex rows: {codex.Items.Count}, Antigravity rows: {agy.Items.Count}");
            var bmp = new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);
            bmp.Render((Visual)window.Content);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using (var file = File.Create("bin/preview.png")) encoder.Save(file);
            window.Close();
            Check(!window.IsVisible, "close hides dashboard");
            window.Stop();
            app.Shutdown();
        };
        timer.Start();
        app.Run();
    }
}
