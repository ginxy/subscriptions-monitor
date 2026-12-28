using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Subscriptions;

public static class TerminalFocus
{
    const uint TH32CS_SNAPPROCESS = 0x00000002;
    const uint GW_OWNER = 4;
    const int SW_SHOW = 5;
    const int SW_RESTORE = 9;
    const int ASFW_ANY = -1;

    public readonly record struct ProcEntry(int Pid, int ParentPid, string ExeName);
    public sealed record PTermRow(string Id, string Name, bool Running, bool Attached, int Pid, string Cwd);

    public static void AllowAnyForeground()
    {
        try { AllowSetForegroundWindow(ASFW_ANY); }
        catch (Exception) { }
    }

    public static bool BringToFront(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || !IsWindow(hWnd)) return false;

        ShowWindow(hWnd, IsIconic(hWnd) ? SW_RESTORE : SW_SHOW);

        IntPtr fgWnd = GetForegroundWindow();
        uint currentTid = GetCurrentThreadId();
        uint fgTid = fgWnd != IntPtr.Zero ? GetWindowThreadProcessId(fgWnd, out _) : 0;
        uint targetTid = GetWindowThreadProcessId(hWnd, out _);

        bool attachedFg = false;
        bool attachedTarget = false;
        try
        {
            if (fgTid != 0 && fgTid != currentTid)
                attachedFg = AttachThreadInput(currentTid, fgTid, true);
            if (targetTid != 0 && targetTid != currentTid)
                attachedTarget = AttachThreadInput(currentTid, targetTid, true);

            SetForegroundWindow(hWnd);
            BringWindowToTop(hWnd);
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(currentTid, targetTid, false);
            if (attachedFg) AttachThreadInput(currentTid, fgTid, false);
        }
        return true;
    }

    public static async Task<bool> FocusAsync(SessionContext session)
    {
        if (session == null) return false;

        // 1. Fast synchronous lookup on UI thread while this process owns foreground rights.
        if (!string.IsNullOrEmpty(session.PTermId))
        {
            var ptHwnd = FindPTermWindow(session.PTermId);
            if (ptHwnd != IntPtr.Zero) return BringToFront(ptHwnd);
        }

        if (session.Pid is int directPid && directPid > 0)
        {
            var (byPidFast, _) = SnapshotProcesses();
            if (byPidFast.ContainsKey(directPid))
            {
                var hwnd = FindWindowForProcessChain(directPid, byPidFast);
                if (hwnd != IntPtr.Zero) return BringToFront(hwnd);
            }
        }

        // 2. Async resolution for detached PTerm sessions, Codex sessions, and pre-upgrade Antigravity rows.
        IntPtr resolved = await Task.Run(() => ResolveOrOpenWindowAsync(session));
        return resolved != IntPtr.Zero && BringToFront(resolved);
    }

    static async Task<IntPtr> ResolveOrOpenWindowAsync(SessionContext session)
    {
        var (byPid, children) = SnapshotProcesses();
        string? ptermExe = ResolveOnPath("pterm.exe");
        List<PTermRow>? ptermRows = null;

        async Task<List<PTermRow>> GetPTermRowsAsync()
        {
            if (ptermRows != null) return ptermRows;
            ptermRows = ptermExe != null ? await QueryPTermListAsync(ptermExe).ConfigureAwait(false) : [];
            return ptermRows;
        }

        // 2A. Known PTermId with no currently open viewer (detached in background).
        if (!string.IsNullOrEmpty(session.PTermId) && ptermExe != null)
        {
            var rows = await GetPTermRowsAsync().ConfigureAwait(false);
            var match = rows.FirstOrDefault(r => r.Running &&
                string.Equals(r.Id, session.PTermId, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                string label = string.IsNullOrEmpty(session.Folder) ? match.Name : session.Folder;
                return await OpenPTermViewerAsync(ptermExe, match.Id, label).ConfigureAwait(false);
            }
        }

        // 2B. Known live PID whose ancestor shell is a PTerm session root.
        if (session.Pid is int spid && spid > 0 && byPid.ContainsKey(spid) && ptermExe != null)
        {
            var ancestors = new HashSet<int>();
            int cur = spid;
            for (int depth = 0; depth < 12; depth++)
            {
                if (!ancestors.Add(cur) || !byPid.TryGetValue(cur, out var node) || node.ParentPid <= 0) break;
                cur = node.ParentPid;
            }
            var rows = await GetPTermRowsAsync().ConfigureAwait(false);
            var match = rows.FirstOrDefault(r => r.Running && ancestors.Contains(r.Pid));
            if (match != null)
            {
                string label = string.IsNullOrEmpty(session.Folder) ? match.Name : session.Folder;
                return await OpenPTermViewerAsync(ptermExe, match.Id, label).ConfigureAwait(false);
            }
        }

        // 2C. Folder / provider resolution (all Codex sessions + pre-upgrade idle Antigravity rows).
        string targetExe = string.Equals(session.Provider, "Codex", StringComparison.OrdinalIgnoreCase)
            ? "codex.exe" : "agy.exe";

        if (ptermExe != null && !string.IsNullOrEmpty(session.Folder))
        {
            var rows = await GetPTermRowsAsync().ConfigureAwait(false);
            bool FolderMatches(PTermRow r) =>
                string.Equals(Parse.FolderLeaf(r.Cwd), session.Folder, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(r.Name, session.Folder, StringComparison.OrdinalIgnoreCase);

            var match = rows.FirstOrDefault(r => r.Running && FolderMatches(r) && HasDescendantExe(r.Pid, targetExe, children))
                ?? rows.FirstOrDefault(r => r.Running && FolderMatches(r));
            if (match != null)
            {
                string label = string.IsNullOrEmpty(session.Folder) ? match.Name : session.Folder;
                return await OpenPTermViewerAsync(ptermExe, match.Id, label).ConfigureAwait(false);
            }
        }

        // Direct (non-PTerm) live agent terminal windows.
        var directWindows = new List<(IntPtr Hwnd, string Title)>();
        var seenHwnds = new HashSet<IntPtr>();
        foreach (int agentPid in FindRootAgentPids(targetExe, byPid))
        {
            var hwnd = FindWindowForProcessChain(agentPid, byPid);
            if (hwnd == IntPtr.Zero || !seenHwnds.Add(hwnd)) continue;
            string title = GetWindowTitle(hwnd);
            if (title.Contains("[PTerm] ", StringComparison.Ordinal)) continue;
            directWindows.Add((hwnd, title));
        }

        if (!string.IsNullOrEmpty(session.Folder))
        {
            var titled = directWindows.FirstOrDefault(w => TitleContainsFolder(w.Title, session.Folder));
            if (titled.Hwnd != IntPtr.Zero) return titled.Hwnd;
        }
        if (directWindows.Count == 1) return directWindows[0].Hwnd;

        // Final fallback: visible terminal or IDE window whose title matches the session folder.
        if (!string.IsNullOrEmpty(session.Folder))
        {
            var fallback = FindWindowByFolderTitle(session.Folder);
            if (fallback != IntPtr.Zero) return fallback;
        }

        return IntPtr.Zero;
    }

    public static List<int> GetInteractiveAncestors(int startPid, IReadOnlyDictionary<int, ProcEntry> byPid)
    {
        var list = new List<int>(8);
        var visited = new HashSet<int>();
        int cur = startPid;
        for (int depth = 0; depth < 10; depth++)
        {
            if (cur <= 0 || !visited.Add(cur) || !byPid.TryGetValue(cur, out var node)) break;
            if (string.Equals(node.ExeName, "WindowsTerminal.exe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(node.ExeName, "explorer.exe", StringComparison.OrdinalIgnoreCase))
                break;
            list.Add(cur);
            cur = node.ParentPid;
        }
        return list;
    }

    public static List<int> FindRootAgentPids(string targetExe, IReadOnlyDictionary<int, ProcEntry> byPid)
    {
        var result = new List<int>();
        foreach (var node in byPid.Values)
        {
            if (!string.Equals(node.ExeName, targetExe, StringComparison.OrdinalIgnoreCase)) continue;
            if (byPid.TryGetValue(node.ParentPid, out var parent) &&
                string.Equals(parent.ExeName, targetExe, StringComparison.OrdinalIgnoreCase))
                continue;
            result.Add(node.Pid);
        }
        return result;
    }

    public static bool HasDescendantExe(int rootPid, string targetExe, IReadOnlyDictionary<int, List<ProcEntry>> children)
    {
        if (rootPid <= 0 || string.IsNullOrEmpty(targetExe)) return false;
        var queue = new Queue<int>();
        var visited = new HashSet<int> { rootPid };
        queue.Enqueue(rootPid);
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            if (!children.TryGetValue(cur, out var kids)) continue;
            foreach (var kid in kids)
            {
                if (string.Equals(kid.ExeName, targetExe, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (visited.Add(kid.Pid))
                    queue.Enqueue(kid.Pid);
            }
        }
        return false;
    }

    public static bool TitleContainsFolder(string? title, string? folder)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(folder)) return false;
        string t = title;
        string f = folder.Trim();
        int idx = 0;
        while ((idx = t.IndexOf(f, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool leftOk = idx == 0 || !IsFolderTokenChar(t[idx - 1]);
            int end = idx + f.Length;
            bool rightOk = end >= t.Length || !IsFolderTokenChar(t[end]);
            if (leftOk && rightOk) return true;
            idx++;
        }
        return false;
    }

    static bool IsFolderTokenChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';

    public static List<PTermRow> ParsePTermList(string? output)
    {
        var rows = new List<PTermRow>();
        if (string.IsNullOrWhiteSpace(output)) return rows;
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        int headerIdx = -1;
        int nameCol = -1, stateCol = -1, pidCol = -1, uptimeCol = -1, cwdCol = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith("ID ", StringComparison.Ordinal) &&
                (nameCol = line.IndexOf("NAME", StringComparison.Ordinal)) > 0 &&
                (stateCol = line.IndexOf("STATE", StringComparison.Ordinal)) > nameCol &&
                (pidCol = line.IndexOf("PID", StringComparison.Ordinal)) > stateCol &&
                (uptimeCol = line.IndexOf("UPTIME", StringComparison.Ordinal)) > pidCol &&
                (cwdCol = line.IndexOf("CWD", StringComparison.Ordinal)) > uptimeCol)
            {
                headerIdx = i;
                break;
            }
        }
        if (headerIdx < 0) return rows;

        static string Slice(string s, int start, int end)
        {
            if (start >= s.Length) return "";
            int len = Math.Min(end, s.Length) - start;
            return len > 0 ? s.Substring(start, len).Trim() : "";
        }

        for (int i = headerIdx + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length < pidCol || line.All(c => c == '-')) continue;
            string id = Slice(line, 0, nameCol).ToLowerInvariant();
            if (id.Length is < 6 or > 16 || !id.All(char.IsAsciiHexDigit)) continue;
            string name = Slice(line, nameCol, stateCol);
            // NAME sits before SHELL; trim trailing shell column if present.
            int shellCol = lines[headerIdx].IndexOf("SHELL", StringComparison.Ordinal);
            if (shellCol > nameCol && shellCol < stateCol)
                name = Slice(line, nameCol, shellCol);
            string state = Slice(line, stateCol, pidCol);
            string pidText = Slice(line, pidCol, uptimeCol);
            if (!int.TryParse(pidText, out int pid)) pid = 0;
            string cwd = cwdCol < line.Length ? line[cwdCol..].Trim() : "";
            bool running = !state.StartsWith("Exited", StringComparison.OrdinalIgnoreCase);
            bool attached = state.StartsWith("Attached", StringComparison.OrdinalIgnoreCase);
            rows.Add(new PTermRow(id, name, running, attached, pid, cwd));
        }
        return rows;
    }

    static IntPtr FindPTermWindow(string ptermId)
    {
        if (string.IsNullOrWhiteSpace(ptermId)) return IntPtr.Zero;
        string propKey = $"PTerm.Session.{ptermId}";
        string marker = $"({ptermId})";
        IntPtr registered = IntPtr.Zero, titled = IntPtr.Zero;

        EnumWindows((hWnd, _) =>
        {
            if (GetPropW(hWnd, propKey) != IntPtr.Zero)
            {
                IntPtr host = GetWindow(hWnd, GW_OWNER);
                if (host == IntPtr.Zero) host = hWnd;
                if (IsWindowVisible(host))
                {
                    registered = host;
                    return false;
                }
            }

            if (titled != IntPtr.Zero || !IsWindowVisible(hWnd)) return true;
            string title = GetWindowTitle(hWnd);
            if (title.Contains("[PTerm] ", StringComparison.Ordinal) &&
                title.EndsWith(marker, StringComparison.OrdinalIgnoreCase))
                titled = hWnd;
            return true;
        }, IntPtr.Zero);

        return registered != IntPtr.Zero ? registered : titled;
    }

    static IntPtr FindWindowForProcessChain(int startPid, IReadOnlyDictionary<int, ProcEntry> byPid)
    {
        var ancestors = GetInteractiveAncestors(startPid, byPid);
        if (ancestors.Count == 0) return IntPtr.Zero;

        // Snapshot windows once and match in ancestor order (nearest process first).
        var byOwnerPid = new Dictionary<int, List<IntPtr>>();
        var ancSet = new HashSet<int>(ancestors);
        EnumWindows((hWnd, _) =>
        {
            GetWindowThreadProcessId(hWnd, out uint wPid);
            int pid = (int)wPid;
            if (!ancSet.Contains(pid)) return true;
            if (!byOwnerPid.TryGetValue(pid, out var list))
            {
                list = new List<IntPtr>(2);
                byOwnerPid[pid] = list;
            }
            list.Add(hWnd);
            return true;
        }, IntPtr.Zero);

        foreach (int ancPid in ancestors)
        {
            if (!byOwnerPid.TryGetValue(ancPid, out var hwnds)) continue;
            // First pass: PseudoConsoleWindow -> GW_OWNER resolves the exact Windows Terminal window.
            foreach (var w in hwnds)
            {
                IntPtr owner = GetWindow(w, GW_OWNER);
                if (owner != IntPtr.Zero && IsWindowVisible(owner))
                    return owner;
            }
            // Second pass: classic console host or standalone GUI terminal window.
            foreach (var w in hwnds)
            {
                if (IsWindowVisible(w) && GetWindowTextLengthW(w) > 0)
                    return w;
            }
        }
        return IntPtr.Zero;
    }

    static IntPtr FindWindowByFolderTitle(string folder)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            string title = GetWindowTitle(hWnd);
            if (title.Length == 0 || !TitleContainsFolder(title, folder)) return true;
            string cls = GetWindowClass(hWnd);
            bool isTerminal = cls is "CASCADIA_HOSTING_WINDOW_CLASS" or "ConsoleWindowClass" or "org.wezfurlong.wezterm";
            bool isIde = cls == "Chrome_WidgetWin_1" &&
                (title.EndsWith("Visual Studio Code", StringComparison.OrdinalIgnoreCase) ||
                 title.EndsWith("Antigravity", StringComparison.OrdinalIgnoreCase) ||
                 title.EndsWith("Cursor", StringComparison.OrdinalIgnoreCase));
            if (isTerminal || isIde)
            {
                found = hWnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    static async Task<List<PTermRow>> QueryPTermListAsync(string ptermExe)
    {
        try
        {
            using var cts = new CancellationTokenSource(2000);
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo(ptermExe)
                {
                    ArgumentList = { "list" },
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8
                }
            };
            proc.Start();
            proc.StandardInput.Close();
            try
            {
                var stdout = proc.StandardOutput.ReadToEndAsync(cts.Token);
                var stderr = proc.StandardError.BaseStream.CopyToAsync(Stream.Null, cts.Token);
                await Task.WhenAll(stdout, stderr, proc.WaitForExitAsync(cts.Token)).ConfigureAwait(false);
                if (proc.ExitCode != 0) return [];
                return ParsePTermList(await stdout.ConfigureAwait(false));
            }
            finally
            {
                try { if (!proc.HasExited) proc.Kill(); } catch (InvalidOperationException) { }
            }
        }
        catch (Exception) { return []; }
    }

    static async Task<IntPtr> OpenPTermViewerAsync(string ptermExe, string id, string label)
    {
        var existing = FindPTermWindow(id);
        if (existing != IntPtr.Zero) return existing;

        string safeTitle = string.IsNullOrWhiteSpace(label) || label.Contains(';')
            ? $"[PTerm] ({id})"
            : $"[PTerm] {label} ({id})";
        string? wtExe = ResolveOnPath("wt.exe");
        try
        {
            AllowAnyForeground();
            if (wtExe != null)
            {
                var psi = new ProcessStartInfo(wtExe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-w");
                psi.ArgumentList.Add("new");
                psi.ArgumentList.Add("--title");
                psi.ArgumentList.Add(safeTitle);
                psi.ArgumentList.Add(ptermExe);
                psi.ArgumentList.Add("attach");
                psi.ArgumentList.Add(id);
                Process.Start(psi);
            }
            else
            {
                Process.Start(new ProcessStartInfo(ptermExe, $"attach {id}") { UseShellExecute = true });
            }
        }
        catch (Exception) { return IntPtr.Zero; }

        for (int i = 0; i < 35; i++)
        {
            await Task.Delay(100).ConfigureAwait(false);
            var h = FindPTermWindow(id);
            if (h != IntPtr.Zero) return h;
        }
        return IntPtr.Zero;
    }

    static string? ResolveOnPath(string exeName)
    {
        if (string.Equals(exeName, "wt.exe", StringComparison.OrdinalIgnoreCase))
        {
            string winApps = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", "wt.exe");
            if (File.Exists(winApps)) return winApps;
        }
        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVar)) return null;
        foreach (var rawDir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var dir = rawDir.Trim().Trim('"');
                if (dir.Length == 0) continue;
                var candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate)) return candidate;
            }
            catch (Exception) { }
        }
        return null;
    }

    static (Dictionary<int, ProcEntry> ByPid, Dictionary<int, List<ProcEntry>> Children) SnapshotProcesses()
    {
        var byPid = new Dictionary<int, ProcEntry>(256);
        var children = new Dictionary<int, List<ProcEntry>>(128);
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return (byPid, children);
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snap, ref entry))
            {
                do
                {
                    var node = new ProcEntry((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, entry.szExeFile ?? "");
                    byPid[node.Pid] = node;
                    if (!children.TryGetValue(node.ParentPid, out var list))
                    {
                        list = new List<ProcEntry>(2);
                        children[node.ParentPid] = list;
                    }
                    list.Add(node);
                }
                while (Process32NextW(snap, ref entry));
            }
        }
        finally { CloseHandle(snap); }
        return (byPid, children);
    }

    static string GetWindowTitle(IntPtr hWnd)
    {
        int len = GetWindowTextLengthW(hWnd);
        if (len <= 0) return "";
        var sb = new StringBuilder(len + 1);
        GetWindowTextW(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    static string GetWindowClass(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        int len = GetClassNameW(hWnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : "";
    }

    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetPropW(IntPtr hWnd, string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern bool AllowSetForegroundWindow(int dwProcessId);

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
}
