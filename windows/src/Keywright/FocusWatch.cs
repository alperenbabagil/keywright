// Focus timeline: foreground-window changes (SetWinEventHook EVENT_SYSTEM_FOREGROUND), from which
// app activations and bounces (a window losing the foreground and getting it back fast) follow.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Keywright;

sealed class FocusWatch
{
    public static readonly FocusWatch Shared = new();

    delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc proc, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
    const uint EVENT_SYSTEM_FOREGROUND = 3, EVENT_SYSTEM_MINIMIZESTART = 0x16, EVENT_SYSTEM_MINIMIZEEND = 0x17, WINEVENT_OUTOFCONTEXT = 0;

    sealed record Ev(int Seq, long T, long At, string Kind, int Pid, string App, Dictionary<string, object?>? Window, IntPtr Hwnd);

    readonly object gate = new();
    readonly List<Ev> events = new();
    int seq;
    Stopwatch clock = new();
    Thread? thread;
    ApplicationContext? loop;
    WinEventProc? proc;
    int lastPid = -1;
    bool running;

    public Dictionary<string, object?> Start()
    {
        Stop();
        lock (gate) { events.Clear(); seq = 0; lastPid = -1; clock = Stopwatch.StartNew(); running = true; }
        var ready = new ManualResetEventSlim();
        thread = new Thread(() =>
        {
            proc = OnEvent;
            var h1 = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, proc, 0, 0, WINEVENT_OUTOFCONTEXT);
            var h2 = SetWinEventHook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND, IntPtr.Zero, proc, 0, 0, WINEVENT_OUTOFCONTEXT);
            loop = new ApplicationContext();
            ready.Set();
            Application.Run(loop);
            UnhookWinEvent(h1); UnhookWinEvent(h2);
        }) { IsBackground = true, Name = "keywright-focus-watch" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait(2000);
        // The starting point, so the first change has something to differ from.
        Record("initial", Native.GetForegroundWindow());
        return new() { ["started"] = true, ["active"] = Wins.Active() };
    }

    public Dictionary<string, object?> Stop()
    {
        bool was;
        lock (gate) { was = running; running = false; }
        if (loop != null) { var l = loop; loop = null; try { l.ExitThread(); } catch { } }
        thread?.Join(1000);
        thread = null;
        lock (gate) return new() { ["stopped"] = was, ["events"] = events.Count };
    }

    public bool Running { get { lock (gate) return running; } }

    void OnEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != 0) return;
        Record(ev switch { EVENT_SYSTEM_FOREGROUND => "foregroundChanged", EVENT_SYSTEM_MINIMIZESTART => "minimized", _ => "restored" }, hwnd);
    }

    void Record(string kind, IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out int pid);
        var exe = hwnd == IntPtr.Zero ? "" : Wins.ExeName(pid);
        var app = Path.GetFileNameWithoutExtension(exe);
        Dictionary<string, object?>? win = null;
        if (hwnd != IntPtr.Zero)
        {
            var sb = new StringBuilder(512);
            Native.GetWindowTextW(hwnd, sb, sb.Capacity);
            win = new() { ["windowId"] = (long)hwnd, ["title"] = sb.ToString(), ["bounds"] = Displays.Rect(Wins.Bounds(hwnd)) };
        }
        lock (gate)
        {
            if (!running) return;
            long t = clock.ElapsedMilliseconds, at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (kind == "foregroundChanged" && pid != lastPid && lastPid != -1)
            {
                events.Add(new Ev(++seq, t, at, "appDeactivated", lastPid, Path.GetFileNameWithoutExtension(Wins.ExeName(lastPid)), null, IntPtr.Zero));
                events.Add(new Ev(++seq, t, at, "appActivated", pid, app, null, IntPtr.Zero));
            }
            if (kind is "foregroundChanged" or "initial") lastPid = pid;
            events.Add(new Ev(++seq, t, at, kind, pid, app, win, hwnd));
            if (events.Count > 20000) events.RemoveRange(0, 5000);
        }
    }

    public Dictionary<string, object?> Read(int since, int limit, double bounceMs)
    {
        lock (gate)
        {
            var list = events.Where(e => e.Seq > since).Take(limit).ToList();
            // A bounce: the foreground left a window and came back to it within bounceMs.
            var bounces = new List<Dictionary<string, object?>>();
            var fg = events.Where(e => e.Kind is "foregroundChanged" or "initial").ToList();
            for (int i = 1; i + 1 < fg.Count; i++)
            {
                var before = fg[i - 1]; var away = fg[i]; var back = fg[i + 1];
                if (back.Seq <= since) continue;
                if (before.Hwnd == back.Hwnd && away.Hwnd != before.Hwnd && back.T - away.T <= bounceMs)
                    bounces.Add(new() { ["windowId"] = (long)back.Hwnd, ["app"] = back.App, ["lostAt"] = away.T, ["regainedAt"] = back.T, ["awayMs"] = back.T - away.T, ["to"] = away.App });
            }
            return new()
            {
                ["running"] = running,
                ["events"] = list.Select(e => new Dictionary<string, object?> { ["seq"] = e.Seq, ["t"] = e.T, ["atMillis"] = e.At, ["kind"] = e.Kind, ["pid"] = e.Pid, ["app"] = e.App, ["window"] = e.Window }).ToList(),
                ["next"] = list.Count > 0 ? list[^1].Seq : since,
                ["bounces"] = bounces,
            };
        }
    }
}
