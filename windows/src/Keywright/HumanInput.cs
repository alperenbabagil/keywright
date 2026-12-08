// Counts input Keywright did not post: low-level mouse and keyboard hooks see every event, and
// Keywright marks its own with a dwExtraInfo value. Only counts and kinds are kept, never keys.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Keywright.Core;

namespace Keywright;

sealed class HumanInput
{
    public static readonly HumanInput Shared = new();
    /// Marks events Keywright posts ("KWRT").
    public static readonly IntPtr Marker = (IntPtr)0x4B575254;

    readonly object gate = new();
    int total, sinceMark;
    readonly Dictionary<string, int> kindsSinceMark = new();
    long lastAtMs;
    string? lastKind;
    int injectedByOthers, ownUia;
    int uiaDepth;

    /// While a UI Automation action runs, Windows' own UIA proxies may post injected keys for it
    /// (expanding a Win32 menu does): those come from Keywright, so they aren't counted as human.
    public IDisposable OwnUiaAction() { Interlocked.Increment(ref uiaDepth); return new Done(() => Interlocked.Decrement(ref uiaDepth)); }
    sealed class Done : IDisposable { readonly Action a; public Done(Action a) { this.a = a; } public void Dispose() => a(); }
    bool live;
    Thread? thread;
    Native.HookProc? mouseProc, keyProc;   // kept alive while hooked

    static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public void Start()
    {
        if (thread != null) return;
        thread = new Thread(Run) { IsBackground = true, Name = "keywright-human-input" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    void Run()
    {
        mouseProc = MouseHook;
        keyProc = KeyHook;
        var mod = Native.GetModuleHandleW(null);
        var m = Native.SetWindowsHookExW(Native.WH_MOUSE_LL, mouseProc, mod, 0);
        var k = Native.SetWindowsHookExW(Native.WH_KEYBOARD_LL, keyProc, mod, 0);
        live = m != IntPtr.Zero && k != IntPtr.Zero;
        if (!live) Log.Write($"human-input hooks failed: mouse={m != IntPtr.Zero} keyboard={k != IntPtr.Zero} err={Marshal.GetLastWin32Error()}");
        Application.Run();   // hooks are serviced by this thread's message loop
    }

    void Count(string kind, bool injected)
    {
        lock (gate)
        {
            if (injected && Volatile.Read(ref uiaDepth) > 0) { ownUia++; return; }
            total++; sinceMark++;
            kindsSinceMark[kind] = kindsSinceMark.GetValueOrDefault(kind) + 1;
            lastAtMs = NowMs; lastKind = kind;
            if (injected) injectedByOthers++;
        }
    }

    IntPtr MouseHook(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0)
        {
            var s = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(l);
            if (s.dwExtraInfo != Marker)
            {
                var kind = (int)w switch
                {
                    0x200 => "mouseMove", 0x20A or 0x20E => "scroll",
                    0x201 or 0x202 or 0x204 or 0x205 or 0x207 or 0x208 or 0x20B or 0x20C => "mouseButton",
                    _ => "mouse",
                };
                Count(kind, (s.flags & Native.LLMHF_INJECTED) != 0);
            }
        }
        return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
    }

    IntPtr KeyHook(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0)
        {
            var s = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(l);
            if (s.dwExtraInfo != Marker) Count("key", (s.flags & Native.LLKHF_INJECTED) != 0);
        }
        return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
    }

    public int Total { get { lock (gate) return total; } }

    public void RequireQuiet(double ms)
    {
        if (ms <= 0) return;
        lock (gate)
        {
            if (lastAtMs > 0 && NowMs - lastAtMs < ms)
                throw new ToolError($"human input ({lastKind}) {NowMs - lastAtMs} ms ago, within humanQuietMs {(int)ms}: nothing was posted. Wait for the human to stop, or lower humanQuietMs.");
        }
    }

    public Dictionary<string, object?> Report(bool advance, int? duringFrom = null)
    {
        lock (gate)
        {
            var o = new Dictionary<string, object?> { ["sinceLastCall"] = sinceMark, ["live"] = live };
            if (kindsSinceMark.Count > 0) o["kinds"] = kindsSinceMark.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
            if (duringFrom is int f) o["duringCall"] = total - f;
            if (lastAtMs > 0) { o["lastAtMillis"] = lastAtMs; o["msAgo"] = NowMs - lastAtMs; o["lastKind"] = lastKind; }
            if (injectedByOthers > 0) o["injectedByOtherPrograms"] = injectedByOthers;
            if (advance) { sinceMark = 0; kindsSinceMark.Clear(); }
            return o;
        }
    }

    public Dictionary<string, object?> Summary()
    {
        lock (gate) return new() { ["total"] = total, ["live"] = live, ["injectedByOtherPrograms"] = injectedByOthers, ["postedByUiaActions"] = ownUia };
    }
}
