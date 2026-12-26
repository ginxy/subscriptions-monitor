using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    Collector? collector;
    bool busy, stopping, clearPending;
    Dashboard? dashboard;
    string? selected;
    Trend? chart;
    int Hours => Range.SelectedIndex == 0 ? 1 : 24;
    public event Action<string>? TrayChanged;

    public MainWindow()
    {
        InitializeComponent();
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
        Refresh(true);
    }

    public void Stop()
    {
        stopping = true;
        timer.Stop();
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
            dashboard = await Task.Run(() =>
            {
                collector ??= new Collector(Data, Sessions);
                return collector.Refresh(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), force, clear);
            });
            if (stopping) return;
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
    static string Rate(double? value, bool percent) => value == null ? "—" :
        $"{Num(value.Value)} {(percent ? "pp" : "units")}/h";
    static string AsOf(Trend[] rows, long now)
    {
        if (rows.Length == 0) return "Waiting for local quota readings";
        long time = rows.Max(t => t.Current.Time);
        return $"{(now - time > 3600 ? "Last known" : "Observed")}   {Local(time)}   ·   {Duration(now - time)} ago";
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
            Pace = Rate(t.Rate, pct),
            Span = t.Hours > 0 ? $"over {Duration((long)(t.Hours * 3600))}" : "",
            Forecast = t.Projected is double projection ? Num(projection) + (pct ? "% used" : " left") : "—",
            ForecastInk = t.Exhaustion != null ? "#B64418" : "#182D49",
            State = t.Exhaustion is long limit ? $"Est. full {Local(limit, "dd MMM HH:mm")}" : t.Status,
            Countdown = t.Expired ? "Reset passed" : c.Reset is long time ? Duration(time - now) : "—",
            Date = c.Reset is long reset ? Local(reset) : "Not reported"
        };
    }

    void Render()
    {
        if (dashboard == null) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var rows = dashboard.Series.Select(g => new Trend(g, now, Hours)).ToArray();
        var codex = rows.Where(t => t.Current.Provider == "Codex").ToArray();
        var agy = rows.Where(t => t.Current.Provider == "Antigravity").ToArray();
        string Tip(Trend[] group)
        {
            var used = group.Where(t => !t.Expired && !t.Stale && !t.Current.Disabled)
                .Max(t => t.Current.Used);
            return used == null ? "—" : $"{used:0.#}%";
        }
        TrayChanged?.Invoke($"Peak used · Codex {Tip(codex)}  |  Antigravity {Tip(agy)}");
        if (!IsVisible) return;
        chart = rows.FirstOrDefault(t => t.Current.Id == selected)
            ?? rows.Where(t => !t.Stale && !t.Expired).OrderByDescending(t => t.Points.Length).FirstOrDefault()
            ?? rows.FirstOrDefault();
        selected = chart?.Current.Id;
        CodexTime.Text = AsOf(codex, now);
        AgyTime.Text = AsOf(agy, now);
        CodexRows.ItemsSource = codex.Select(t => Row(t, now)).ToArray();
        AgyRows.ItemsSource = agy.Select(t => Row(t, now)).ToArray();
        ChartTitle.Text = chart == null ? "Usage history" : $"{chart.Current.Provider}   /   {chart.Current.Name}";
        Sustainable.Text = chart?.Budget is double pace
            ? $"Sustainable pace   {Rate(pace, chart.Current.Used != null)}" : "Sustainable pace   —";
        Detail.Text = chart == null ? "" : $"{chart.Status}   ·   {chart.Points.Length} readings   ·   pp = percentage points";
        DrawChart();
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
            chart.Expired ? "Reset passed. Waiting for the next reading." : "History appears after the next distinct reading.";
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
        for (int i = 0; i <= 4; i++) Label(Local(start + i * span / 4, "HH:mm"), 39 + i * width / 4, 77);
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
        Note($"Antigravity   ·   {state}   ·   {lastActive}\nThe CLI forwards available quota during normal interactive use. Changes apply to new sessions. Existing readings remain visible after disabling.");
        var toggle = new Button { Content = state == "Enabled" ? "Disable Antigravity capture" : "Enable Antigravity capture",
            IsEnabled = state is "Off" or "Enabled", Margin = new Thickness(0,0,0,18) };
        toggle.Click += (_, _) =>
        {
            try { integration.Set(state != "Enabled"); dialog.Close(); }
            catch (Exception ex) { MessageBox.Show(dialog, ex.Message, Title); }
        };
        panel.Children.Add(toggle);
        Note("One account per provider. Clear history when switching accounts. Forecasts use the selected time range and pause after an hour without a new reading.");
        Note($"Local quota history   ·   30 days\n{Data}");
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
