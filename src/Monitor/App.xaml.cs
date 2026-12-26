using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Subscriptions;

public partial class App : Application
{
    Mutex? instance;
    EventWaitHandle? activate;
    RegisteredWaitHandle? listener;
    Forms.NotifyIcon? tray;
    System.Drawing.Icon? icon;
    MainWindow? window;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // An embedded preview supplies its own window and collector.
        if (MainWindow != null) return;
        bool hidden = e.Args.Contains("--tray");
        activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\GlobalSubscriptionsMonitor.Show");
        instance = new Mutex(true, @"Local\GlobalSubscriptionsMonitor.App", out bool owned);
        if (!owned)
        {
            if (!hidden) activate.Set();
            Shutdown();
            return;
        }
        window = new MainWindow();
        MainWindow = window;
        listener = ThreadPool.RegisterWaitForSingleObject(activate,
            (_, _) => Dispatcher.BeginInvoke(ShowDashboard), null, Timeout.Infinite, false);
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open dashboard", null, (_, _) => ShowDashboard());
        menu.Items.Add("Refresh local data", null, (_, _) => window.Refresh(true));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Shutdown());
        icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        tray = new Forms.NotifyIcon {
            Icon = icon, Text = "Global Subscriptions Monitor", ContextMenuStrip = menu, Visible = true
        };
        tray.MouseClick += (_, args) => { if (args.Button == Forms.MouseButtons.Left) ShowDashboard(); };
        window.TrayChanged += tip => tray.Text = tip.Length > 63 ? tip[..63] : tip;
        if (!hidden) ShowDashboard();
        window.Start();
    }

    void ShowDashboard()
    {
        if (window == null) return;
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        window.Refresh(false);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        listener?.Unregister(null);
        window?.Stop();
        if (tray != null)
        {
            tray.Visible = false;
            tray.ContextMenuStrip?.Dispose();
            tray.Dispose();
        }
        icon?.Dispose();
        activate?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }
}
