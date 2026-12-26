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
            if (args.Contains("--preview")) Preview();
        }
        finally { root.Delete(true); }
    }

    // Optional real local preview. The normal tests above use only synthetic data.
    static void Preview()
    {
        var app = new App();
        app.InitializeComponent();
        var window = new MainWindow { ShowInTaskbar=false, Left=-6000, Top=-6000, WindowStartupLocation=WindowStartupLocation.Manual };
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
