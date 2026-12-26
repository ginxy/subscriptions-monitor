using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

namespace Subscriptions;

public partial class MainWindow : Window
{
    const string RegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "GlobalSubscriptionsMonitor";
    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SubscriptionsMonitor");
    static readonly string Sessions = Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME") ??
        Path.Combine(Home, ".codex"), "sessions");
    readonly Integration integration = new(Path.Combine(Home, ".gemini", "antigravity-cli", "settings.json"),
        Path.Combine(AppContext.BaseDirectory, "capture", "QuotaCapture.exe"));
    readonly DispatcherTimer timer = new();
    readonly CancellationTokenSource lifetime = new();
    readonly QuotaPolling? polling;
    Collector? collector;
    bool busy, stopping, clearPending;
    Dashboard? dashboard;
    string? selected;
    Trend? chart;
    int Hours => Range.SelectedIndex switch { 0 => 1, 1 => 24, _ => 48 };
    public event Action<string>? TrayChanged;

    public MainWindow() : this(null) { }

    public MainWindow(Collector? source)
    {
        collector = source;
        // Test/preview collectors must never inherit the user's live opt-in.
        if (source == null) polling = new QuotaPolling(Data);
        InitializeComponent();
        ShowSourceMode();
        Closing += (_, e) => { if (!stopping && !Dispatcher.HasShutdownStarted) { e.Cancel = true; Hide(); } };
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) Hide(); };
        IsVisibleChanged += (_, _) => timer.Interval = TimeSpan.FromSeconds(IsVisible ? 8 : 25);
        try { AtSignIn.IsChecked = Registry.CurrentUser.OpenSubKey(RegistryPath)?.GetValue(RunName) != null; }
        catch { AtSignIn.IsEnabled = false; }
    }

    public void Start()
    {
        timer.Interval = TimeSpan.FromSeconds(IsVisible ? 8 : 25);
        timer.Tick += (_, _) => Refresh(false);
        timer.Start();
        Refresh(false);
    }

    public void Stop()
    {
        stopping = true;
        timer.Stop();
        lifetime.Cancel();
        collector?.Dispose();
    }

    void LocalRefresh(object sender, RoutedEventArgs args) => Refresh(true);

    public async void Refresh(bool force)
    {
        if (busy || stopping) return;
        busy = true;
        RefreshButton.IsEnabled = false;
        bool clear = clearPending;
        clearPending = false;
        try
        {
            dashboard = await Task.Run(async () =>
            {
                collector ??= new Collector(Data, Sessions);
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var local = collector.Refresh(now, force, clear);
                if (clear) polling?.ResetBootstrap();
                // Explicit local refresh never starts agy; startup, hourly ticks and post-clear bootstrap do.
                if ((force && !clear) || polling == null) return local;
                var report = await polling.CheckAsync(now, local.Series, lifetime.Token);
                if (report.Count == 0) return local;
                collector.Import(report);
                return collector.Refresh(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            });
            if (stopping) return;
            ShowSourceMode();
            Scanned.Text = $"Local scan  {DateTime.Now:HH:mm:ss}";
            SetWarning(dashboard.Warning);
            Render();
        }
        catch (Exception)
        {
            SetWarning("Could not update the dashboard. Check access to local data sources.");
            TrayChanged?.Invoke("Subscriptions · Local scan failed");
        }
        finally
        {
            busy = false;
            RefreshButton.IsEnabled = true;
            if (clearPending) Refresh(true);
        }
    }

    void ShowSourceMode()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        SourceMode.Text = polling?.Current switch
        {
            { Paused: true } => "Quota checks paused   ·   See Data sources",
            { Enabled: true, Failed: true } => "Antigravity check failed   ·   Retrying later",
            { Enabled: true, Success: > 0 } s when QuotaPolling.InBootstrap(s, now) =>
                $"Antigravity quota checked {Local(s.Success, "HH:mm")}   ·   10m bootstrap (0 tokens)",
            { Enabled: true, Success: > 0 } s => $"Antigravity quota checked {Local(s.Success, "HH:mm")}   ·   Hourly (0 tokens)",
            { Enabled: true } => "Antigravity quota checks on   ·   No prompts",
            _ => "Local readings only   ·   No model requests"
        };
    }

    void SetWarning(string message)
    {
        Warning.Text = message;
        Warning.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    static string Local(long unix, string format = "dd MMM · HH:mm") =>
        DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString(format);
    static string Duration(long seconds) => seconds switch
    {
        >= 86400 => $"{seconds / 86400}d {seconds / 3600 % 24}h",
        >= 3600 => $"{seconds / 3600}h {seconds / 60 % 60}m",
        >= 60 => $"{seconds / 60}m",
        _ => "<1m"
    };
    static string Num(double value) => value is > 0 and < .01 ? "<0.01" : value.ToString("0.##");
    static string Tokens(long count) => count switch
    {
        >= 1_000_000 => $"{count / 1_000_000d:0.##}M",
        >= 100_000 => $"{Math.Round(count / 1000d):0}k",
        >= 1_000 => $"{count / 1000d:0.#}k",
        _ => count.ToString()
    };
    static string Rate(double? value, bool percent) => value == null ? "—" :
        $"{(value is > 0 and < .001 ? "<0.001" : value.Value.ToString("0.###"))} {(percent ? "pp" : "units")}/h";
    static string AsOf(Trend[] rows, long now)
    {
        if (rows.Length == 0) return "Need new data to calculate predictions   ·   Waiting for readings";
        long time = rows.Max(t => t.Current.Time);
        if (rows.Any(t => t.Current.Time != time))
            return $"Latest {Local(time)}   ·   Hover a row for its observation time";
        return $"{(now - time > 7200 ? "Last known" : "Observed")}   {Local(time)}   ·   {Duration(now - time)} ago";
    }

    object Row(Trend t, long now)
    {
        var c = t.Current;
        bool pct = c.Used.HasValue, valid = !t.Expired && !c.Disabled;
        var ink = !valid || t.Stale ? "#8699AC" : c.Used >= 90 ? "#C45127" :
            c.Provider == "Codex" ? "#3165CE" : "#008574";
        string observed = $"Observed {Local(c.Time, "dd MMM yyyy HH:mm:ss")}";
        return new
        {
            c.Id, c.Name, Selected = c.Id == selected,
            Tooltip = $"{observed}\nSelect to view history.  pp/h = percentage points per hour.",
            Usage = !valid ? "—" : pct ? $"{Num(c.Used!.Value)}%" :
                c.Remaining is double amount ? $"{Num(amount)} left" : "Unknown",
            Left = valid && pct ? $"{Num(100 - c.Used!.Value)}% left" : "",
            Fill = new GridLength(Math.Clamp(c.Used ?? 0, 0, 100), GridUnitType.Star),
            Empty = new GridLength(Math.Clamp(100 - (c.Used ?? 0), 0, 100), GridUnitType.Star),
            Bar = valid && pct ? Visibility.Visible : Visibility.Collapsed,
            Ink = ink,
            Pace = Rate(t.Measured, pct),
            Span = t.Hours > 0 ? $"over {Duration((long)(t.Hours * 3600))}" : "",
            Forecast = t.Projected is double projection ? Num(projection) + (pct ? "% used" : " left") : "—",
            ForecastInk = t.Exhaustion != null ? "#B64418" : "#182D49",
            State = t.Exhaustion is long limit ? $"Est. full {Local(limit, "dd MMM HH:mm")}" : t.Status,
            Countdown = t.Expired ? "Reset passed" : c.Reset is long time ? Duration(time - now) : "—",
            Date = c.Reset is long reset ? (t.Expired ? Duration(now - reset) + " ago" : Local(reset)) : "Not reported"
        };
    }

    object ContextRow(SessionContext s, long now)
    {
        bool working = s.IsWorking && now - s.Time <= 300;
        var ink = s.UsedPercent >= 80 ? "#C45127" : s.UsedPercent >= 60 ? "#C57B14" :
            s.Provider == "Codex" ? "#3165CE" : "#008574";
        var hintInk = s.UsedPercent >= 80 ? "#B64418" : s.UsedPercent >= 60 ? "#9A5B0A" : "#182D49";
        string tokens = s.UsedTokens is long u && s.WindowTokens is long w and > 0 ? $"{Tokens(u)} / {Tokens(w)}" :
            s.UsedTokens is long only ? $"{Tokens(only)} tokens" : "";
        long age = Math.Max(0, now - s.Time);
        return new
        {
            s.Title,
            ProviderLabel = s.Provider,
            Percent = $"{Num(s.UsedPercent)}%",
            Tokens = tokens,
            Fill = new GridLength(Math.Clamp(s.UsedPercent, 0, 100), GridUnitType.Star),
            Empty = new GridLength(Math.Clamp(100 - s.UsedPercent, 0, 100), GridUnitType.Star),
            Ink = ink,
            Hint = s.CompactionHint,
            HintInk = hintInk,
            Free = $"{Num(Math.Max(0, 100 - s.UsedPercent))}% free",
            Activity = working ? "Working" : "Idle",
            Updated = age < 15 ? "just now" : $"{Duration(age)} ago",
            Tooltip = $"{s.Provider} · {s.Title}\nObserved {Local(s.Time, "dd MMM yyyy HH:mm:ss")}\n" +
                "Thresholds: <60% Healthy · 60–79% Consider /compact · ≥80% Compact recommended"
        };
    }

    void Render()
    {
        if (dashboard == null) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var rows = dashboard.Series.Select(g => new Trend(g, now, Hours)).ToArray();
        var codex = rows.Where(t => t.Current.Provider == "Codex").ToArray();
        var agy = rows.Where(t => t.Current.Provider == "Antigravity").ToArray();
        var contexts = dashboard.Contexts ?? [];
        string Tip(Trend[] group)
        {
            var used = group.Where(t => !t.Expired && !t.Stale && !t.Current.Disabled)
                .Max(t => t.Current.Used);
            return used == null ? "—" : $"{used:0.#}%";
        }
        TrayChanged?.Invoke(contexts.Length > 0
            ? $"Codex {Tip(codex)} | Agy {Tip(agy)} | Ctx {contexts.Max(c => c.UsedPercent):0.#}%"
            : $"Peak used · Codex {Tip(codex)}  |  Antigravity {Tip(agy)}");
        if (!IsVisible) return;
        chart = rows.FirstOrDefault(t => t.Current.Id == selected)
            ?? rows.Where(t => !t.Stale && !t.Expired).OrderByDescending(t => t.Points.Length).FirstOrDefault()
            ?? rows.FirstOrDefault();
        selected = chart?.Current.Id;
        CodexTime.Text = AsOf(codex, now);
        AgyTime.Text = AsOf(agy, now);
        bool bootstrapping = polling != null && QuotaPolling.InBootstrap(polling.Current, now);
        bool waiting = agy.Length == 0 || agy.Any(t => t.Expired || t.Stale || t.NeedsData);
        AgyHint.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        AgyHint.Text = polling?.Current.Enabled == true
            ? (bootstrapping || agy.Any(t => t.NeedsData)
                ? "Need new data to calculate predictions. Checking every 10 minutes for 1 hour, then once every hour."
                : "Waiting for the next quota check. The app checks at startup and once every hour.")
            : "Waiting for an interactive Antigravity session. For automatic updates, enable quota checks in Data sources.";
        CodexRows.ItemsSource = codex.Select(t => Row(t, now)).ToArray();
        AgyRows.ItemsSource = agy.Select(t => Row(t, now)).ToArray();
        if (contexts.Length > 0)
        {
            ContextSummary.Text = $"{contexts.Length} active {(contexts.Length == 1 ? "session" : "sessions")}   ·   Peak {Num(contexts.Max(c => c.UsedPercent))}%";
            ContextHeader.Visibility = ContextRows.Visibility = Visibility.Visible;
            EmptyContext.Visibility = Visibility.Collapsed;
            ContextRows.ItemsSource = contexts.Select(c => ContextRow(c, now)).ToArray();
        }
        else
        {
            ContextSummary.Text = "Interactive sessions   ·   3h window";
            ContextHeader.Visibility = ContextRows.Visibility = Visibility.Collapsed;
            ContextRows.ItemsSource = null;
            EmptyContext.Visibility = Visibility.Visible;
            string captureState;
            try { captureState = integration.Status(); } catch { captureState = ""; }
            EmptyContext.Text = captureState == "Off"
                ? "No active interactive sessions in the last 3 hours. Enable Antigravity status-line capture in Data sources to track CLI context."
                : "No active interactive Codex or Antigravity sessions in the last 3 hours. Spawned subagents and headless runs are excluded.";
        }
        ChartTitle.Text = chart == null ? "Usage history" : $"{chart.Current.Provider}   /   {chart.Current.Name}";
        ShowPace();
        DrawChart();
    }

    void ShowPace()
    {
        PaceMeter.Visibility = Visibility.Hidden;
        Actual.Text = Sustainable.Text = Comparison.Text = Detail.Text = "";
        if (chart == null) return;
        var c = chart.Current;
        bool percent = c.Used != null;
        var count = chart.Points.Length;
        Detail.Text = $"{count} {(count == 1 ? "reading" : "readings")}   ·   {Local(c.Time, "HH:mm")} latest";
        if (chart.Expired || chart.Stale || c.Disabled || c.Level == null)
        {
            Actual.Text = chart.Status;
            Sustainable.Text = chart.Expired ? "Pace restarts with the next window." : "Waiting for a current balance.";
            return;
        }
        if (chart.NeedsData)
        {
            Actual.Text = chart.Status;
            Sustainable.Text = chart.Budget.HasValue ? $"Sustainable now   {Rate(chart.Budget, percent)}"
                : "Waiting for additional readings.";
            Comparison.Text = chart.Measured.HasValue ? $"Early   {Rate(chart.Measured, percent)}" : "";
            return;
        }
        Actual.Text = chart.Measured.HasValue ? $"Measured   {Rate(chart.Measured, percent)}" : "Waiting for measured pace";
        Sustainable.Text = chart.Budget.HasValue ? $"Sustainable now   {Rate(chart.Budget, percent)}"
            : "Sustainable pace needs a reset time.";
        Comparison.Text = chart.Status;
        if (chart.Measured is not double actual || chart.Budget is not > 0) return;
        double ratio = actual / chart.Budget.Value;
        double fill = Math.Clamp(ratio / 2, 0, 1);
        PaceFill.Width = new GridLength(fill, GridUnitType.Star);
        PaceRest.Width = new GridLength(1 - fill, GridUnitType.Star);
        PaceColor.Background = ratio > 1 ? Brushes.Chocolate : Brushes.Teal;
        PaceMeter.Visibility = Visibility.Visible;
        Comparison.Text = ratio == 0 ? "No recent burn" : $"{ratio:0.##}× sustainable pace";
        Detail.Text = (chart.Rate.HasValue ? $"48h avg {Rate(chart.Rate, percent)}   ·   " : "") +
            $"{count} {(count == 1 ? "reading" : "readings")}" +
            (percent ? "   ·   pp = percentage points" : "");
    }

    void ChooseRow(object sender, RoutedEventArgs e)
    {
        selected = ((RadioButton)sender).Tag as string;
        Render();
    }

    void RangeChanged(object sender, SelectionChangedEventArgs e) => Render();
    void ResizePlot(object sender, SizeChangedEventArgs e) => DrawChart();

    void DrawChart()
    {
        Plot.Children.Clear();
        EmptyChart.Visibility = Visibility.Visible;
        EmptyChart.Text = chart == null ? "Waiting for local readings" :
            chart.Expired ? $"Reset at {Local(chart.Current.Reset!.Value)}. No reading yet for the new window." :
            chart.NeedsData ? Trend.NeedDataStatus :
            chart.Points.Length == 0 ? "No readings in the selected range. Switch to Last 24 or 48 hours." :
            $"First reading at {Local(chart.Points[0].Time, "HH:mm")}. Waiting for another reading in this range.";
        if (chart == null || chart.Points.Length < 2 || chart.Expired || Plot.ActualWidth < 200) return;
        EmptyChart.Visibility = Visibility.Collapsed;
        var points = chart.Points;
        bool percent = chart.Current.Used != null;
        double Y(Reading r) => r.Used ?? r.Remaining ?? 0;
        double max = Math.Ceiling(points.Max(Y)), min = Math.Floor(points.Min(Y));
        if (min == max) { if (min > 0) min--; else max++; }
        double width = Plot.ActualWidth - 75;
        var line = new Polyline { Stroke = chart.Current.Provider == "Codex" ? Brushes.RoyalBlue : Brushes.Teal, StrokeThickness = 2 };
        void Label(string text, double x, double y)
        {
            var label = new TextBlock { Text = text, FontSize = 11, Foreground = Brushes.SlateGray };
            Canvas.SetLeft(label, x);
            Canvas.SetTop(label, y);
            Plot.Children.Add(label);
        }
        for (int i = 0; i <= 2; i++)
        {
            double y = 12 + i * 28;
            Plot.Children.Add(new Line { X1 = 56, X2 = width + 56, Y1 = y, Y2 = y, Stroke = Brushes.AliceBlue, StrokeThickness = 2 });
            Label(Num(max - i * (max - min) / 2) + (percent ? "%" : ""), 0, y - 8);
        }
        long start = points[0].Time, span = Math.Max(1, points[^1].Time - start);
        foreach (var p in points)
        {
            double x = 56 + width * (p.Time - start) / span;
            if (line.Points.Count > 0)
                line.Points.Add(new Point(x, line.Points[^1].Y));
            line.Points.Add(new Point(x, 12 + (max - Y(p)) * 56 / (max - min)));
        }
        Plot.Children.Add(line);
        string labelFormat = span > 86400 ? "dd MMM HH:mm" : "HH:mm";
        double labelOffset = span > 86400 ? 22 : 39;
        for (int i = 0; i <= 4; i++) Label(Local(start + i * span / 4, labelFormat), labelOffset + i * width / 4, 77);
    }

    void SignIn(object sender, RoutedEventArgs args)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath);
            if (AtSignIn.IsChecked == true) key.SetValue(RunName, $"\"{Environment.ProcessPath}\" --tray");
            else key.DeleteValue(RunName, false);
        }
        catch
        {
            AtSignIn.IsChecked = !AtSignIn.IsChecked;
            MessageBox.Show(this, "Could not change the Windows sign-in setting.", Title);
        }
    }

    void Sources(object sender, RoutedEventArgs args)
    {
        var panel = new StackPanel { Margin = new Thickness(24) };
        var dialog = new Window { Owner = this, Title = "Local data sources", Width = 530, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        void Note(string text) => panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0,0,0,12), FontSize = 13 });
        Note($"Codex   ·   Local session quota events\n{Sessions}");
        string state;
        try { state = integration.Status(); } catch { state = "Settings unavailable"; }
        var marker = Path.Combine(Data, "capture.active");
        var lastActive = File.Exists(marker) ? $"Last active {File.GetLastWriteTime(marker):dd MMM HH:mm}" : "Waiting for first session";
        if (polling != null)
        {
            var s = polling.Current;
            Note("Antigravity background checks   ·   " + (s.Paused ? "Paused" : s.Enabled ? "On" : "Off") +
                "\nRuns agy usage --json once at startup and every hour (or every 10 minutes for 1 hour when rebuilding missing or >5-day-old data). No prompts." +
                (s.Success > 0 ? $"\nLast verified check {Local(s.Success)}   ·   0 turns, 0 tokens." : "") +
                (s.Paused ? "\nCould not verify zero usage. Automatic checks have stopped." :
                    s.Failed ? "\nCheck failed. Verify your CLI installation and sign-in." : ""));
            var background = new Button { Content = s.Enabled ? "Disable background quota checks" : "Enable background quota checks",
                Margin = new Thickness(0,0,0,15) };
            background.Click += (_, _) =>
            {
                try
                {
                    polling.Enable(!s.Enabled);
                    ShowSourceMode();
                    dialog.Close();
                    Refresh(false);
                }
                catch (Exception ex) { MessageBox.Show(dialog, ex.Message, Title); }
            };
            panel.Children.Add(background);
        }
        Note($"Antigravity status line   ·   {state}   ·   {lastActive}\nThe CLI forwards available quota and active session context during normal interactive use. Changes apply to new sessions.");
        var toggle = new Button { Content = state == "Enabled" ? "Disable status-line capture" : "Enable status-line capture",
            IsEnabled = state is "Off" or "Enabled", Margin = new Thickness(0,0,0,18) };
        toggle.Click += (_, _) =>
        {
            try { integration.Set(state != "Enabled"); dialog.Close(); }
            catch (Exception ex) { MessageBox.Show(dialog, ex.Message, Title); }
        };
        panel.Children.Add(toggle);
        var import = new Button { Content = "Import Antigravity quota JSON…", Margin = new Thickness(0,0,0,14) };
        import.Click += (_, _) =>
        {
            var picker = new OpenFileDialog { Title = "Select an existing agy usage --json report", Filter = "Quota report (*.json)|*.json" };
            if (picker.ShowDialog(dialog) != true) return;
            try
            {
                var file = new FileInfo(picker.FileName);
                var stamp = new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeSeconds();
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (file.Length > 1024 * 1024 || stamp > now + 60 || stamp < now - Collector.MaxAge)
                    throw new InvalidDataException();
                var readings = UsageReport.Read(File.ReadAllText(file.FullName), stamp);
                if (readings.Count == 0 || collector == null) throw new InvalidDataException();
                collector.Import(readings);
                Refresh(false);
                dialog.Close();
            }
            catch (Exception)
            {
                MessageBox.Show(dialog, "Select an agy usage --json report under 1 MB from the past 5 days.", Title);
            }
        };
        panel.Children.Add(import);
        Note("One account per provider. Clear history when switching accounts. Forecasts use a 48-hour sliding window; readings older than 5 days are discarded.");
        Note($"Local quota history   ·   5 days\n{Data}");
        var clear = new Button { Content = "Clear usage history" };
        clear.Click += (_, _) =>
        {
            if (MessageBox.Show(dialog, "Clear both providers' local history and wait for new readings?", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            clearPending = true;
            Refresh(true);
            dialog.Close();
        };
        panel.Children.Add(clear);
        var done = new Button { Content = "Done", IsCancel = true, Margin = new Thickness(0,16,0,0) };
        panel.Children.Add(done);
        dialog.ShowDialog();
    }
}
