// Posts mouse and keyboard input with SendInput, marked so the human-input monitor can tell it
// apart, and remembers what it holds down so a failure, a lock or release_all lets go of it.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Keywright.Core;
using static Keywright.Native;

namespace Keywright;

sealed class Driver
{
    public static readonly Driver Shared = new();
    readonly object gate = new();
    readonly HashSet<string> heldButtons = new();
    readonly List<ushort> heldKeys = new();
    int posted, blocked;
    readonly List<string> log = new();

    public void BeginLog() { lock (gate) { posted = 0; blocked = 0; log.Clear(); } }
    public Dictionary<string, object?> PostedSummary()
    {
        lock (gate)
        {
            var o = new Dictionary<string, object?> { ["events"] = posted };
            if (log.Count > 0) o["steps"] = log.Take(40).ToList();
            if (blocked > 0) o["blocked"] = blocked;
            return o;
        }
    }
    void Note(string s) { lock (gate) if (log.Count < 200) log.Add(s); }

    void Send(params INPUT[] inputs)
    {
        Control.CheckLocked();
        for (int i = 0; i < inputs.Length; i++)
        {
            if (inputs[i].type == INPUT_MOUSE) inputs[i].mi.dwExtraInfo = HumanInput.Marker;
            else inputs[i].ki.dwExtraInfo = HumanInput.Marker;
        }
        uint n = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        lock (gate) { posted += (int)n; blocked += inputs.Length - (int)n; }
        if (n != inputs.Length)
            throw new ToolError($"Windows blocked the input ({inputs.Length - n} of {inputs.Length} events not posted, error {Marshal.GetLastWin32Error()}): the target is probably an elevated (administrator) window or a UAC / secure-desktop prompt is showing. Keywright runs without admin rights on purpose; ask the human to handle it.");
    }

    // ---- Pointer ----

    public static (int x, int y) Cursor() { GetCursorPos(out var p); return (p.X, p.Y); }

    static INPUT AbsMove(int x, int y, uint extra = 0)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN)), vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        // ceil(p * 65536 / w) maps back to exactly pixel p.
        int nx = (int)Math.Ceiling((x - vx) * 65536.0 / vw), ny = (int)Math.Ceiling((y - vy) * 65536.0 / vh);
        return new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dx = nx, dy = ny, dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | MOUSEEVENTF_MOVE_NOCOALESCE | extra } };
    }

    /// Moves to (x, y) with a real move event (hover, drag), then makes sure it landed.
    public void MoveTo(double x, double y)
    {
        int ix = (int)Math.Round(x), iy = (int)Math.Round(y);
        Send(AbsMove(ix, iy));
        var (cx, cy) = Cursor();
        if (Math.Abs(cx - ix) > 1 || Math.Abs(cy - iy) > 1) SetCursorPos(ix, iy);
    }

    public void Warp(double x, double y) { MoveTo(x, y); Note($"warp {x},{y}"); }

    /// Relative moves like a physical mouse (subject to the pointer speed setting), for pushing past edges.
    public void MoveRelative(int dx, int dy) =>
        Send(new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dx = dx, dy = dy, dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_MOVE_NOCOALESCE } });

    /// Steps of (dx, dy) from the current position, each an absolute move, intervalMs apart.
    public void MoveBy(double dx, double dy, int steps, double intervalMs)
    {
        var (cx, cy) = Cursor();
        double x = cx, y = cy;
        for (int i = 0; i < Math.Max(1, steps); i++)
        {
            x += dx; y += dy;
            MoveTo(x, y);
            if (i < steps - 1) Control.Sleep(intervalMs);
        }
        Note($"move {steps}×({dx},{dy})");
    }

    /// Ease-in-out glide to (x, y) over durationMs.
    public void Glide(double x, double y, double durationMs)
    {
        var (sx, sy) = Cursor();
        int steps = Math.Max(1, (int)(durationMs / 8));
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            double e = t < 0.5 ? 2 * t * t : 1 - Math.Pow(-2 * t + 2, 2) / 2;
            MoveTo(sx + (x - sx) * e, sy + (y - sy) * e);
            if (i < steps) Control.Sleep(durationMs / steps);
        }
        Note($"move_to {x},{y}");
    }

    static string Physical(string button)
    {
        // "left" means the primary button, as on the Mac, even with swapped buttons.
        bool swapped = GetSystemMetrics(SM_SWAPBUTTON) != 0;
        return (button, swapped) switch { ("left", true) => "right", ("right", true) => "left", _ => button };
    }

    static (uint down, uint up, uint data) Flags(string button) => Physical(button) switch
    {
        "left" => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP, 0u),
        "right" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP, 0u),
        "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP, 0u),
        "back" or "x1" => (MOUSEEVENTF_XDOWN, MOUSEEVENTF_XUP, 1u),
        "forward" or "x2" => (MOUSEEVENTF_XDOWN, MOUSEEVENTF_XUP, 2u),
        var b => throw new ToolError($"unknown button '{b}': left, right, middle, back, forward"),
    };

    static INPUT Button(string button, bool down)
    {
        var (d, u, data) = Flags(button);
        return new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dwFlags = down ? d : u, mouseData = data } };
    }

    public void Down(string button)
    {
        Send(Button(button, true));
        lock (gate) heldButtons.Add(button);
        Note($"{button} down");
    }

    public void Up(string button)
    {
        Send(Button(button, false));
        lock (gate) heldButtons.Remove(button);
        Note($"{button} up");
    }

    public bool Holding(string button) { lock (gate) return heldButtons.Contains(button); }

    public void Click(string button, int count)
    {
        for (int i = 0; i < Math.Clamp(count, 1, 3); i++)
        {
            Send(Button(button, true), Button(button, false));
            if (i < count - 1) Control.Sleep(40);
        }
        Note($"click {button} ×{count}");
    }

    public void Scroll(int dx, int dy)
    {
        var list = new List<INPUT>();
        if (dy != 0) list.Add(new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_WHEEL, mouseData = unchecked((uint)dy) } });
        if (dx != 0) list.Add(new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_HWHEEL, mouseData = unchecked((uint)dx) } });
        if (list.Count > 0) Send(list.ToArray());
        Note($"scroll {dx},{dy}");
    }

    // ---- Keyboard ----

    static INPUT Key(ushort vk, bool down)
    {
        uint flags = down ? 0 : KEYEVENTF_KEYUP;
        if (KeyMap.IsExtended(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
        return new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wVk = vk, wScan = (ushort)MapVirtualKeyW(vk, 0), dwFlags = flags } };
    }

    public void KeyDown(ushort vk) { Send(Key(vk, true)); lock (gate) if (!heldKeys.Contains(vk)) heldKeys.Add(vk); }
    public void KeyUp(ushort vk) { Send(Key(vk, false)); lock (gate) heldKeys.Remove(vk); }

    public void PressModifiers(IEnumerable<Modifier> mods) { foreach (var m in mods) KeyDown(m.Vk()); }
    public void ReleaseModifiers(IEnumerable<Modifier> mods) { foreach (var m in mods.Reverse()) { try { KeyUp(m.Vk()); } catch (LockedError) { } } }

    /// The foreground window's keyboard layout, so a character maps to the key that types it there.
    static IntPtr Layout()
    {
        var fg = GetForegroundWindow();
        uint thread = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out _);
        return GetKeyboardLayout(thread);
    }

    /// A key name, a raw code or one character → (vk, modifiers the layout needs for it).
    public static (ushort vk, List<Modifier> mods) Resolve(string key)
    {
        if (KeyMap.Lookup(key) is ushort vk) return (vk, new());
        short r = VkKeyScanExW(key[0], Layout());
        if (r == -1) throw new ToolError($"'{key}' isn't on the current keyboard layout: use type_text for it");
        var mods = new List<Modifier>();
        int shift = (r >> 8) & 0xFF;
        if ((shift & 1) != 0) mods.Add(Modifier.Shift);
        if ((shift & 2) != 0) mods.Add(Modifier.Ctrl);
        if ((shift & 4) != 0) mods.Add(Modifier.Alt);
        return ((ushort)(r & 0xFF), mods);
    }

    public void Tap(ushort vk, double holdMs = 0)
    {
        if (holdMs > 0) { KeyDown(vk); Control.Sleep(holdMs); KeyUp(vk); }
        else Send(Key(vk, true), Key(vk, false));
        Note($"key 0x{vk:X2}");
    }

    /// Unicode text, layout-independent (KEYEVENTF_UNICODE); newlines and tabs as their keys.
    public void TypeText(string text, double intervalMs)
    {
        foreach (var ch in text.Replace("\r\n", "\n"))
        {
            if (ch == '\n' || ch == '\r') Send(Key(0x0D, true), Key(0x0D, false));
            else if (ch == '\t') Send(Key(0x09, true), Key(0x09, false));
            else Send(
                new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE } },
                new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } });
            if (intervalMs > 0) Control.Sleep(intervalMs);
        }
        Note($"typed {text.Length} chars");
    }

    /// Lets go of every button and key Keywright holds. Safe to call while locked.
    public void ReleaseAll()
    {
        List<string> buttons; List<ushort> keys;
        lock (gate) { buttons = heldButtons.ToList(); keys = heldKeys.ToList(); heldButtons.Clear(); heldKeys.Clear(); }
        var inputs = new List<INPUT>();
        foreach (var k in Enumerable.Reverse(keys)) inputs.Add(Key(k, false));
        foreach (var b in buttons) { try { inputs.Add(Button(b, false)); } catch { } }
        if (inputs.Count == 0) return;
        var arr = inputs.ToArray();
        for (int i = 0; i < arr.Length; i++)
        {
            if (arr[i].type == INPUT_MOUSE) arr[i].mi.dwExtraInfo = HumanInput.Marker; else arr[i].ki.dwExtraInfo = HumanInput.Marker;
        }
        SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
        Log.Write($"released {buttons.Count} button(s), {keys.Count} key(s)");
    }

    public Dictionary<string, object?> Held()
    {
        lock (gate) return new() { ["buttons"] = heldButtons.ToList(), ["keys"] = heldKeys.Select(k => $"0x{k:X2}").ToList() };
    }
}
