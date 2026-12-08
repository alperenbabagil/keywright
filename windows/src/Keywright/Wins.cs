// Top-level windows and apps: list, find, activate, launch, quit.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using Keywright.Core;
using static Keywright.Native;

namespace Keywright;

sealed record Win(IntPtr Hwnd, int Pid, string Exe, string Title, string Class, Rectangle Bounds, bool Minimized, bool Topmost, bool Tool);

static class Wins
{
    public static Rectangle Bounds(IntPtr h)
    {
        if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT r, System.Runtime.InteropServices.Marshal.SizeOf<RECT>()) != 0)
            GetWindowRect(h, out r);
        return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    static bool Cloaked(IntPtr h) => DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int v, 4) == 0 && v != 0;

    static readonly Dictionary<int, string> exeCache = new();
    public static string ExeName(int pid)
    {
        lock (exeCache)
        {
            if (exeCache.TryGetValue(pid, out var e)) return e;
            var p = ProcessPath(pid);
            var name = p != null ? Path.GetFileName(p) : TryName(pid);
            if (exeCache.Count > 2000) exeCache.Clear();
            exeCache[pid] = name;
            return name;
        }
    }
    static string TryName(int pid) { try { return Process.GetProcessById(pid).ProcessName + ".exe"; } catch { return "?"; } }

    static string Text(IntPtr h)
    {
        int n = GetWindowTextLengthW(h);
        if (n <= 0) return "";
        var sb = new StringBuilder(n + 1);
        GetWindowTextW(h, sb, sb.Capacity);
        return sb.ToString();
    }

    static string ClassOf(IntPtr h) { var sb = new StringBuilder(256); GetClassNameW(h, sb, 256); return sb.ToString(); }

    /// Visible top-level windows, front to back.
    public static List<Win> List(bool includeOffscreen = false)
    {
        var list = new List<Win>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || Cloaked(h)) return true;
            GetWindowThreadProcessId(h, out int pid);
            var b = Bounds(h);
            bool min = IsIconic(h);
            if (!includeOffscreen && (b.Width <= 1 || b.Height <= 1) && !min) return true;
            int ex = GetWindowLongW(h, GWL_EXSTYLE);
            list.Add(new Win(h, pid, ExeName(pid), Text(h), ClassOf(h), b, min, (ex & WS_EX_TOPMOST) != 0, (ex & WS_EX_TOOLWINDOW) != 0));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static Dictionary<string, object?> Json(Win w, IntPtr fg) => new()
    {
        ["id"] = (long)w.Hwnd, ["app"] = Path.GetFileNameWithoutExtension(w.Exe), ["exe"] = w.Exe, ["pid"] = w.Pid,
        ["title"] = w.Title, ["className"] = w.Class, ["bounds"] = Displays.Rect(w.Bounds),
        ["minimized"] = w.Minimized, ["topmost"] = w.Topmost, ["toolWindow"] = w.Tool, ["foreground"] = w.Hwnd == fg,
    };

    /// App names match the exe with or without .exe, the process id, or the window's app name.
    public static bool Matches(Win w, string app)
    {
        if (int.TryParse(app, out var pid)) return w.Pid == pid;
        var a = app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? app[..^4] : app;
        return string.Equals(Path.GetFileNameWithoutExtension(w.Exe), a, StringComparison.OrdinalIgnoreCase);
    }

    public static List<Win> Of(string app) => List().Where(w => Matches(w, app)).ToList();

    /// One window: by id, else app (+ optional title substring or index).
    public static Win Find(string? app, string? window, long? id = null)
    {
        if (id is long hid)
        {
            var w = List(true).FirstOrDefault(x => (long)x.Hwnd == hid);
            return w ?? throw new ToolError($"no visible window with id {hid} (see list_windows)");
        }
        if (app == null) throw new ToolError("give app (exe name like notepad, or a pid) or a window id");
        // Open menus and their shadows are windows too: an app's own windows come first.
        var wins = Of(app).OrderBy(w => w.Class is "#32768" or "SysShadow" ? 1 : 0).ToList();
        if (wins.Count == 0) throw new ToolError($"{app} has no visible window (see list_windows / running_apps)");
        if (window == null) return wins[0];
        if (int.TryParse(window, out var idx)) return idx >= 0 && idx < wins.Count ? wins[idx] : throw new ToolError($"{app} has {wins.Count} window(s); index {idx} is out of range");
        return wins.FirstOrDefault(w => w.Title.Contains(window, StringComparison.OrdinalIgnoreCase))
            ?? throw new ToolError($"no {app} window whose title contains '{window}': {string.Join(" | ", wins.Select(w => w.Title))}");
    }

    public static Dictionary<string, object?> Active()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return new() { ["app"] = null };
        GetWindowThreadProcessId(fg, out int pid);
        return new() { ["app"] = Path.GetFileNameWithoutExtension(ExeName(pid)), ["pid"] = pid, ["windowId"] = (long)fg, ["title"] = Text(fg) };
    }

    public static string ActiveExe()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return "";
        GetWindowThreadProcessId(fg, out int pid);
        return ExeName(pid);
    }

    /// Brings a window to the front. Windows only lets the foreground process do that, so
    /// Keywright briefly joins the foreground window's input queue.
    public static bool Activate(IntPtr h)
    {
        if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
        var fg = GetForegroundWindow();
        if (fg == h) return true;
        uint me = GetCurrentThreadId(), them = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out _);
        bool attached = them != 0 && them != me && AttachThreadInput(me, them, true);
        try
        {
            BringWindowToTop(h);
            SetForegroundWindow(h);
        }
        finally { if (attached) AttachThreadInput(me, them, false); }
        for (int i = 0; i < 20 && GetForegroundWindow() != h; i++) Control.Sleep(25, checkPause: false);
        return GetForegroundWindow() == h;
    }

    /// Windows that a test can't (and must not) answer: UAC, credential prompts, the lock screen.
    static readonly Dictionary<string, string> PromptExes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["consent.exe"] = "uac", ["CredentialUIBroker.exe"] = "credentials", ["LogonUI.exe"] = "logon",
        ["UserAccountBroker.exe"] = "account",
    };

    public static List<Dictionary<string, object?>> SystemPrompts(List<Win> wins)
    {
        var list = wins.Where(w => PromptExes.ContainsKey(w.Exe))
            .Select(w => new Dictionary<string, object?> { ["id"] = (long)w.Hwnd, ["app"] = w.Exe, ["title"] = w.Title, ["promptKind"] = PromptExes[w.Exe] }).ToList();
        // UAC draws on the secure desktop, where no window can be listed: its process is the sign.
        if (!list.Any(p => (string?)p["promptKind"] == "uac") && Process.GetProcessesByName("consent").Length > 0)
            list.Add(new() { ["app"] = "consent.exe", ["promptKind"] = "uac", ["note"] = "A UAC prompt is showing on the secure desktop: screenshots show it black and input can't reach it." });
        return list;
    }

    public static List<Process> Processes(string app)
    {
        if (int.TryParse(app, out var pid)) { try { return new() { Process.GetProcessById(pid) }; } catch { return new(); } }
        var name = app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? app[..^4] : app;
        if (name.Contains('\\') || name.Contains('/'))
        {
            var exe = Path.GetFileNameWithoutExtension(name);
            return Process.GetProcessesByName(exe).Where(p => string.Equals(ProcessPath(p.Id), app, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        return Process.GetProcessesByName(name).ToList();
    }
}
