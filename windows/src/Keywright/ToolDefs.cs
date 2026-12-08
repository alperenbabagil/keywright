using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Speech.Synthesis;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using Keywright.Core;
using static Keywright.Native;

namespace Keywright;

static partial class Tools
{
    static List<ToolDef>? all;
    public static List<ToolDef> All => all ??= Info().Concat(Mouse()).Concat(Keyboard()).Concat(ScreenTools()).Concat(WindowTools()).Concat(Accessibility()).Concat(ClipboardTools()).Concat(MenuTools()).Concat(MediaTools()).ToList();

    static ToolOutput Out(Dictionary<string, object?>? d = null) => new(d ?? new());

    // ---------------- Info ----------------
    static IEnumerable<ToolDef> Info()
    {
        yield return new("status", "Keywright state: locked/paused, version, server address, cursor, displays count, held inputs, the human-input monitor's totals. Like every result it carries humanInput.",
            S.Object(), a => Out(new()
            {
                ["version"] = App.Version, ["paused"] = Control.Paused, ["server"] = App.ServerAddress,
                ["displays"] = System.Windows.Forms.Screen.AllScreens.Length, ["held"] = Driver.Shared.Held(),
                ["humanInputMonitor"] = HumanInput.Shared.Summary(), ["autoLock"] = App.Shared.Limits.Summary,
                ["platform"] = "windows", ["os"] = Environment.OSVersion.VersionString,
            }), WhilePaused: true);

        yield return new("displays", "Every display: id, name, bounds and workArea in desktop pixels (origin top-left of the primary display, y down), scale (DPI / 96), isMain, and neighbours (which display touches which edge, over which stretch).",
            S.Object(), a => Out(new() { ["displays"] = Displays.All() }), WhilePaused: true);

        yield return new("cursor", "Current cursor position (desktop pixels) and the display under it.",
            S.Object(), a => Out(), WhilePaused: true);

        yield return new("sleep", "Wait ms milliseconds (max 60000).",
            S.Object(new JsonObject { ["ms"] = S.Num("Milliseconds") }, "ms"), a =>
            {
                Control.Sleep(Math.Clamp(a.Req("ms"), 0, 60000));
                return Out();
            });

        yield return new("say", "Tell the person at the PC, out loud, that you started or ended controlling it: {event: \"start\"} says \"Started controlling your PC with Keywright\", {event: \"end\"} says \"Ended controlling your PC with Keywright\". Call start once before your first action and end once when you're finished. Waits until it has finished speaking.",
            S.Object(new JsonObject { ["event"] = S.Enum("start or end", "start", "end") }, "event"), a =>
            {
                var ev = a.Enum("event", "start", "start", "end");
                var text = ev == "start" ? "Started controlling your PC with Keywright" : "Ended controlling your PC with Keywright";
                using (var synth = new SpeechSynthesizer())
                {
                    synth.SetOutputToDefaultAudioDevice();
                    synth.Speak(text);
                }
                Log.Write($"said: {text}");
                return Out(new() { ["said"] = text });
            }, WhilePaused: true);
    }

    // ---------------- Mouse ----------------
    static IEnumerable<ToolDef> Mouse()
    {
        yield return new("warp", "Put the cursor at (x, y) with a real move event (apps see hover).",
            S.Object(new JsonObject { ["x"] = S.Num("Desktop x"), ["y"] = S.Num("Desktop y") }, "x", "y"), a =>
            {
                Driver.Shared.Warp(a.Req("x"), a.Req("y"));
                return Out();
            });

        yield return new("move", "Move by (dx, dy) per step for `steps` steps, `intervalMs` apart (each step a real move event; a held button makes it a drag).",
            S.Object(new JsonObject
            {
                ["dx"] = S.Num("Per-step delta x"), ["dy"] = S.Num("Per-step delta y"), ["steps"] = S.Int("Steps (default 1)"),
                ["intervalMs"] = S.Num("Gap between steps (default 8)"), ["modifiers"] = ModsSchema(),
            }, "dx", "dy"), a => WithModifiers(a, () =>
            {
                Driver.Shared.MoveBy(a.Req("dx"), a.Req("dy"), a.Int("steps", 1), a.Double("intervalMs", 8));
                return Out();
            }));

        yield return new("move_to", "Glide smoothly (ease-in-out) from the current position to (x, y) over durationMs, like a real mouse.",
            S.Object(new JsonObject { ["x"] = S.Num("Desktop x"), ["y"] = S.Num("Desktop y"), ["durationMs"] = S.Num("Default 300"), ["modifiers"] = ModsSchema() }, "x", "y"),
            a => WithModifiers(a, () =>
            {
                double x = a.Req("x"), y = a.Req("y");
                Driver.Shared.Glide(x, y, a.Double("durationMs", 300));
                var (cx, cy) = Driver.Cursor();
                return Out(new() { ["arrived"] = Math.Abs(cx - x) <= 1 && Math.Abs(cy - y) <= 1 });
            }));

        yield return new("drag", "Drag with a button held: from the current position (or fromX/fromY) to (x, y) over durationMs, or by (dx, dy) × steps. Presses `button` first unless already held via down, then releases what it pressed (release: false keeps it down).",
            S.Object(new JsonObject
            {
                ["fromX"] = S.Num("Start x (default: current)"), ["fromY"] = S.Num("Start y"),
                ["x"] = S.Num("End x"), ["y"] = S.Num("End y"), ["durationMs"] = S.Num("For x/y: default 400"),
                ["dx"] = S.Num("Per-step delta x"), ["dy"] = S.Num("Per-step delta y"), ["steps"] = S.Int("Steps for dx/dy (default 1)"),
                ["intervalMs"] = S.Num("Gap for dx/dy steps (default 8)"), ["button"] = ButtonSchema(),
                ["release"] = S.Bool("Release the button at the end (default true)"), ["modifiers"] = ModsSchema(),
            }), a => WithModifiers(a, () =>
            {
                var button = a.Str("button", "left");
                if (a.Double("fromX") is double fx) Driver.Shared.MoveTo(fx, a.Req("fromY"));
                bool pressed = false;
                if (!Driver.Shared.Holding(button)) { Driver.Shared.Down(button); pressed = true; Control.Sleep(60); }
                try
                {
                    if (a.Double("x") is double x) Driver.Shared.Glide(x, a.Req("y"), a.Double("durationMs", 400));
                    else Driver.Shared.MoveBy(a.Req("dx"), a.Req("dy"), a.Int("steps", 1), a.Double("intervalMs", 8));
                    Control.Sleep(60);
                }
                finally { if (pressed && a.Bool("release", true)) Driver.Shared.Up(button); }
                return Out();
            }));

        yield return new("push_edge", "Drive into a display edge like a user pushing the mouse off-screen: start just inside the edge at `along` (0 = top/left end, 1 = bottom/right end), glide to the edge, wait dwellMs, then keep pushing outward with `steps` relative moves of `distance` total. Triggers screen-edge features.",
            S.Object(new JsonObject
            {
                ["edge"] = S.Enum("Edge of the display under the cursor (or `display`)", "left", "right", "top", "bottom"),
                ["display"] = S.Int("Display id (default: under the cursor)"), ["along"] = S.Num("0-1 along the edge (default 0.5)"),
                ["dwellMs"] = S.Num("Pause at the edge before pushing (default 0)"), ["distance"] = S.Num("Total push in pixels (default 200)"),
                ["steps"] = S.Int("Push events (default 10)"), ["intervalMs"] = S.Num("Gap (default 10)"), ["modifiers"] = ModsSchema(),
            }, "edge"), a => WithModifiers(a, () =>
            {
                var edge = a.Enum("edge", "right", "left", "right", "top", "bottom");
                var (cx, cy) = Driver.Cursor();
                int idx = a.Int("display") ?? Math.Max(0, Displays.IndexAt(cx, cy));
                var b = Displays.Bounds(idx);
                double along = Math.Clamp(a.Double("along", 0.5), 0, 1);
                (double sx, double sy, double ex, double ey, int ux, int uy) = edge switch
                {
                    "left" => ((double, double, double, double, int, int))(b.Left + 40.0, b.Top + along * (b.Height - 1), b.Left, b.Top + along * (b.Height - 1), -1, 0),
                    "right" => (b.Right - 41.0, b.Top + along * (b.Height - 1), b.Right - 1.0, b.Top + along * (b.Height - 1), 1, 0),
                    "top" => (b.Left + along * (b.Width - 1), b.Top + 40.0, b.Left + along * (b.Width - 1), (double)b.Top, 0, -1),
                    _ => (b.Left + along * (b.Width - 1), b.Bottom - 41.0, b.Left + along * (b.Width - 1), b.Bottom - 1.0, 0, 1),
                };
                Driver.Shared.MoveTo(sx, sy);
                Driver.Shared.Glide(ex, ey, 150);
                Control.Sleep(a.Double("dwellMs", 0));
                int steps = Math.Max(1, a.Int("steps", 10));
                int per = Math.Max(1, (int)Math.Round(a.Double("distance", 200) / steps));
                for (int i = 0; i < steps; i++) { Driver.Shared.MoveRelative(ux * per, uy * per); Control.Sleep(a.Double("intervalMs", 10)); }
                return Out(new() { ["display"] = idx, ["edge"] = edge });
            }));

        yield return new("click", "Click a mouse button (count 1-3 for single/double/triple) at the current position, or move to (x, y) first. Modifiers are held around the click.",
            S.Object(new JsonObject { ["x"] = S.Num("Desktop x"), ["y"] = S.Num("Desktop y"), ["button"] = ButtonSchema(), ["count"] = S.Int("1-3 (default 1)"), ["modifiers"] = ModsSchema() }),
            a => WithModifiers(a, () =>
            {
                if (a.Double("x") is double x) { Driver.Shared.MoveTo(x, a.Req("y")); Control.Sleep(30); }
                Driver.Shared.Click(a.Str("button", "left"), a.Int("count", 1));
                return Out();
            }));

        yield return new("down", "Press and hold a mouse button at the current position (released by up, release_all, pause, lock, quit or an error).",
            S.Object(new JsonObject { ["button"] = ButtonSchema() }), a => { Driver.Shared.Down(a.Str("button", "left")); return Out(); });

        yield return new("up", "Release a mouse button at the current position.",
            S.Object(new JsonObject { ["button"] = ButtonSchema() }), a => { Driver.Shared.Up(a.Str("button", "left")); return Out(); });

        yield return new("scroll", "Scroll the wheel at the cursor (or at x, y). Positive dy = wheel up (content moves down), positive dx = right. unit notch (default: one wheel click, usually 3 lines), line, or raw (wheel-delta units, 120 per notch, for smooth scrolling).",
            S.Object(new JsonObject
            {
                ["dx"] = S.Num("Horizontal amount"), ["dy"] = S.Num("Vertical amount"), ["unit"] = S.Enum("Default notch", "notch", "line", "raw"),
                ["x"] = S.Num("Move here first"), ["y"] = S.Num("Move here first"), ["modifiers"] = ModsSchema(),
            }), a => WithModifiers(a, () =>
            {
                if (a.Double("x") is double x) Driver.Shared.MoveTo(x, a.Req("y"));
                double mul = a.Enum("unit", "notch", "notch", "line", "raw") switch { "notch" => 120, "line" => 40, _ => 1 };
                Driver.Shared.Scroll((int)Math.Round(a.Double("dx", 0) * mul), (int)Math.Round(a.Double("dy", 0) * mul));
                return Out();
            }));
    }

    // ---------------- Keyboard ----------------
    static IEnumerable<ToolDef> Keyboard()
    {
        yield return new("key", "Press a key with optional modifiers (real modifier presses). key is a name (esc, return, tab, space, delete = Backspace, forwarddelete, left/right/up/down, home, end, pageup, pagedown, f1-f24, a-z, 0-9, volumeup/volumedown/mute, win…), one character (mapped through the active keyboard layout), a virtual-key code like 0x1B, or a whole shortcut like ctrl+shift+t.",
            S.Object(new JsonObject { ["key"] = S.Str("Key name, character, code or shortcut"), ["modifiers"] = ModsSchema(), ["holdMs"] = S.Num("Hold the key this long (default 0)") }, "key"),
            a =>
            {
                var (comboMods, keyName) = KeyMap.SplitCombo(a.ReqStr("key"));
                var (vk, layoutMods) = Driver.Resolve(keyName);
                var mods = comboMods.Concat(Mods(a)).Concat(layoutMods).Distinct().ToList();
                Driver.Shared.PressModifiers(mods);
                try { Driver.Shared.Tap(vk, a.Double("holdMs", 0)); }
                finally { Driver.Shared.ReleaseModifiers(mods); }
                return Out(new() { ["vk"] = $"0x{vk:X2}", ["modifiers"] = mods.Select(m => m.ToString().ToLowerInvariant()).ToList() });
            });

        yield return new("type_text", "Type Unicode text into the active app (layout-independent Unicode key events; newline = Return, tab = Tab).",
            S.Object(new JsonObject { ["text"] = S.Str("Text"), ["intervalMs"] = S.Num("Gap between characters (default 0)") }, "text"),
            a => { var t = a.ReqStr("text"); Driver.Shared.TypeText(t, a.Double("intervalMs", 0)); return Out(new() { ["typed"] = t.Length }); });

        yield return new("hold", "Hold keys and modifiers down for ms, then release them in reverse order.",
            S.Object(new JsonObject { ["keys"] = S.Strs("Keys or modifiers (ctrl, alt, shift, win, a, f5…)"), ["ms"] = S.Num("How long (default 500)") }, "keys"),
            a =>
            {
                var vks = a.Strings("keys")!.Select(k => Driver.Resolve(k).vk).ToList();
                try
                {
                    foreach (var vk in vks) Driver.Shared.KeyDown(vk);
                    Control.Sleep(a.Double("ms", 500));
                }
                finally { foreach (var vk in Enumerable.Reverse(vks)) { try { Driver.Shared.KeyUp(vk); } catch (LockedError) { } } }
                return Out();
            });

        yield return new("chord", "Hold modifiers while running steps in one call, then release them: e.g. hold [alt], steps [{key: {key: \"tab\"}}, {sleepMs: 200}, {key: {key: \"tab\"}}] is Alt held through two Tabs. Each step is one key: a tool (key, type_text, click, move, move_to, warp, drag, scroll, down, up, push_edge) with its arguments, sleepMs, or release (modifiers to let go early; [] = all held).",
            S.Object(new JsonObject
            {
                ["hold"] = S.Strs("Modifiers held through the steps"),
                ["steps"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object" }, ["description"] = "Steps" },
            }, "hold", "steps"), a =>
            {
                var held = Mods(a, "hold");
                Driver.Shared.PressModifiers(held);
                var done = new List<string>();
                try
                {
                    var steps = a.Raw["steps"] as JsonArray ?? throw new ToolError("steps must be an array");
                    foreach (var s in steps)
                    {
                        if (s is not JsonObject step || step.Count != 1) throw new ToolError("each step is an object with one key");
                        var (k, v) = step.First();
                        if (k == "sleepMs") { Control.Sleep(v!.GetValue<double>()); done.Add(k); continue; }
                        if (k == "release")
                        {
                            var names = (v as JsonArray)?.Select(x => KeyMap.ParseModifier(x!.GetValue<string>())).ToList() ?? new();
                            var let = names.Count == 0 ? held.ToList() : names;
                            Driver.Shared.ReleaseModifiers(let);
                            held = held.Except(let).ToList();
                            done.Add(k); continue;
                        }
                        string[] allowed = { "key", "type_text", "click", "move", "move_to", "warp", "drag", "scroll", "down", "up", "push_edge" };
                        if (!allowed.Contains(k)) throw new ToolError($"chord step '{k}' isn't allowed: {string.Join(", ", allowed)}, sleepMs, release");
                        All.First(d => d.Name == k).Run(new Args(v as JsonObject));
                        done.Add(k);
                    }
                }
                finally { Driver.Shared.ReleaseModifiers(held); }
                return Out(new() { ["steps"] = done });
            });

        yield return new("release_all", "Release every mouse button, key and modifier Keywright is holding.",
            S.Object(), a => { Driver.Shared.ReleaseAll(); return Out(); }, WhilePaused: true);
    }

    // ---------------- Screen ----------------
    static IEnumerable<ToolDef> ScreenTools()
    {
        yield return new("screenshot", "Screenshot of a display (default primary), a rect in desktop pixels, or a window id (from list_windows; its own pixels even when covered). scale shrinks the image (default: 1, or less to keep it within maxWidth, default 1920). Returns the image, the saved path and the mapping: desktop x = originX + imageX / scale.",
            S.Object(new JsonObject
            {
                ["display"] = S.Int("Display id"), ["rect"] = RectSchema(), ["window"] = S.Int("Window id from list_windows"),
                ["scale"] = S.Num("Image pixels per desktop pixel (0.1-1)"), ["maxWidth"] = S.Int("Shrink to at most this width when scale isn't given (default 1920)"),
            }), a =>
            {
                Bitmap bmp; Rectangle area;
                if (a.Int("window") is int hwnd) bmp = Capture.GrabWindow((IntPtr)hwnd, out area);
                else
                {
                    area = RectArg(a) ?? Displays.Bounds(a.Int("display"));
                    bmp = Capture.Grab(area);
                }
                double scale = a.Double("scale") is double s ? Math.Clamp(s, 0.1, 1) : Math.Min(1, (double)a.Int("maxWidth", 1920) / Math.Max(1, bmp.Width));
                bmp = Capture.Scaled(bmp, scale);
                var (b64, path, bytes) = Capture.SavePng(bmp, "screenshot");
                var o = Out(new()
                {
                    ["path"] = path, ["bytes"] = bytes, ["width"] = bmp.Width, ["height"] = bmp.Height,
                    ["mapping"] = new Dictionary<string, object?> { ["originX"] = area.X, ["originY"] = area.Y, ["scale"] = scale },
                });
                bmp.Dispose();
                o.Image = (b64, "image/png");
                return o;
            });

        yield return new("wait_screen_stable", "Wait until the screen (or rect / display) stops changing for stableMs. Returns stable and elapsedMs.",
            S.Object(new JsonObject { ["display"] = S.Int("Display id"), ["rect"] = RectSchema(), ["stableMs"] = S.Num("Default 500"), ["timeoutMs"] = S.Num("Default 10000") }),
            a =>
            {
                var r = RectArg(a) ?? Displays.Bounds(a.Int("display"));
                var sw = Stopwatch.StartNew();
                double stableMs = a.Double("stableMs", 500), timeout = a.Double("timeoutMs", 10000);
                var last = Capture.Fingerprint(r);
                var since = sw.ElapsedMilliseconds;
                while (sw.ElapsedMilliseconds < timeout)
                {
                    Control.Sleep(100, checkPause: false);
                    var now = Capture.Fingerprint(r);
                    if (Capture.Difference(last, now) > 0.001) { last = now; since = sw.ElapsedMilliseconds; }
                    else if (sw.ElapsedMilliseconds - since >= stableMs) return Out(new() { ["stable"] = true, ["elapsedMs"] = sw.ElapsedMilliseconds });
                }
                return Out(new() { ["stable"] = false, ["elapsedMs"] = sw.ElapsedMilliseconds });
            }, WhilePaused: true);

        yield return new("wait_for_screen_change", "Wait until the screen (or rect / display) changes from how it looks now. Returns changed, elapsedMs, changedFraction.",
            S.Object(new JsonObject { ["display"] = S.Int("Display id"), ["rect"] = RectSchema(), ["threshold"] = S.Num("Fraction of samples that must change (default 0.002)"), ["timeoutMs"] = S.Num("Default 10000") }),
            a =>
            {
                var r = RectArg(a) ?? Displays.Bounds(a.Int("display"));
                var sw = Stopwatch.StartNew();
                var first = Capture.Fingerprint(r);
                double threshold = a.Double("threshold", 0.002), timeout = a.Double("timeoutMs", 10000);
                while (sw.ElapsedMilliseconds < timeout)
                {
                    Control.Sleep(80, checkPause: false);
                    var d = Capture.Difference(first, Capture.Fingerprint(r));
                    if (d >= threshold) return Out(new() { ["changed"] = true, ["elapsedMs"] = sw.ElapsedMilliseconds, ["changedFraction"] = Math.Round(d, 4) });
                }
                return Out(new() { ["changed"] = false, ["elapsedMs"] = sw.ElapsedMilliseconds });
            }, WhilePaused: true);
    }

    // ---------------- Windows & apps ----------------
    static IEnumerable<ToolDef> WindowTools()
    {
        yield return new("list_windows", "Visible top-level windows front to back: id (pass to screenshot, activate_app, ax_tree), app, exe, pid, title, className, bounds, minimized, topmost, toolWindow, foreground. systemPrompts lists UAC, credential and logon prompts a test cannot answer itself: ask the human to handle those.",
            S.Object(new JsonObject { ["app"] = AppSchema(), ["includeOffscreen"] = S.Bool("Also zero-size windows (default false)") }),
            a =>
            {
                var all = Wins.List(a.Bool("includeOffscreen", false));
                var fg = GetForegroundWindow();
                var shown = a.Str("app") is string app ? all.Where(w => Wins.Matches(w, app)).ToList() : all;
                var o = Out(new() { ["windows"] = shown.Select(w => Wins.Json(w, fg)).ToList() });
                var prompts = Wins.SystemPrompts(all);
                if (prompts.Count > 0) o.Json["systemPrompts"] = prompts;
                return o;
            }, WhilePaused: true);

        yield return new("running_apps", "Running apps (processes with a visible window): app, exe, pid, path, windows, active. includeBackground lists every process of this user.",
            S.Object(new JsonObject { ["includeBackground"] = S.Bool("Every process (default false)") }),
            a =>
            {
                var fgPid = Wins.Active()["pid"] as int?;
                if (a.Bool("includeBackground", false))
                {
                    var snap = PeerFinder.Snapshot();
                    return Out(new() { ["processes"] = snap.OrderBy(kv => kv.Value.exe).Select(kv => new Dictionary<string, object?> { ["pid"] = kv.Key, ["exe"] = kv.Value.exe, ["parent"] = kv.Value.parent }).ToList() });
                }
                var apps = Wins.List().GroupBy(w => w.Pid).Select(g => new Dictionary<string, object?>
                {
                    ["app"] = Path.GetFileNameWithoutExtension(g.First().Exe), ["exe"] = g.First().Exe, ["pid"] = g.Key,
                    ["path"] = ProcessPath(g.Key), ["windows"] = g.Count(), ["active"] = g.Key == fgPid,
                }).ToList();
                return Out(new() { ["apps"] = apps });
            }, WhilePaused: true);

        yield return new("activate_app", "Bring an app's window (or a window id) to the front.",
            S.Object(new JsonObject { ["app"] = AppSchema(), ["window"] = S.Str("Title substring or index among the app's windows"), ["windowId"] = S.Int("Window id from list_windows") }),
            a =>
            {
                var w = Wins.Find(a.Str("app"), a.Str("window"), a.Int("windowId"));
                bool ok = Wins.Activate(w.Hwnd);
                if (!ok) throw new ToolError($"Windows refused to bring {w.Exe} '{w.Title}' to the front (foreground lock). Click its window or taskbar button instead.");
                return Out(new() { ["window"] = Wins.Json(w, w.Hwnd) });
            });

        yield return new("launch_app", "Start a program: path to an exe, a name Windows can find (notepad, calc, msedge, an App Paths name), or a shell target. Waits for its first window (waitMs, default 10000; 0 = don't wait).",
            S.Object(new JsonObject { ["app"] = S.Str("Exe path or name"), ["path"] = S.Str("Same as app"), ["args"] = S.Strs("Arguments"), ["workingDirectory"] = S.Str("Start in this folder"), ["waitMs"] = S.Num("Default 10000") }),
            a =>
            {
                var target = a.Str("app") ?? a.Str("path") ?? throw new ToolError("app (or path) is required");
                var psi = new ProcessStartInfo(target) { UseShellExecute = true };
                foreach (var arg in a.Strings("args") ?? new()) psi.ArgumentList.Add(arg);
                if (a.Str("workingDirectory") is string wd) psi.WorkingDirectory = wd;
                Process? p;
                try { p = Process.Start(psi); }
                catch (System.ComponentModel.Win32Exception e) { throw new ToolError($"couldn't start {target}: {e.Message}"); }
                var o = new Dictionary<string, object?> { ["started"] = target, ["pid"] = p?.Id };
                double wait = a.Double("waitMs", 10000);
                if (wait > 0)
                {
                    var exe = Path.GetFileNameWithoutExtension(target);
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < wait)
                    {
                        var w = Wins.List().FirstOrDefault(x => (p != null && x.Pid == p.Id) || string.Equals(Path.GetFileNameWithoutExtension(x.Exe), exe, StringComparison.OrdinalIgnoreCase));
                        if (w != null) { o["window"] = Wins.Json(w, GetForegroundWindow()); break; }
                        Control.Sleep(150, checkPause: false);
                    }
                    if (!o.ContainsKey("window")) o["window"] = null;
                }
                return Out(o);
            });

        yield return new("quit_app", "Quit an app: ask its windows to close (WM_CLOSE) and wait up to timeoutMs (default 5000); force: true kills the processes.",
            S.Object(new JsonObject { ["app"] = AppSchema(), ["force"] = S.Bool("Kill (default false)"), ["timeoutMs"] = S.Num("Default 5000") }, "app"),
            a =>
            {
                var app = a.ReqStr("app");
                var procs = Wins.Processes(app);
                if (procs.Count == 0) throw new ToolError($"{app} isn't running");
                if (a.Bool("force", false)) foreach (var p in procs) { try { p.Kill(); } catch { } }
                else foreach (var w in Wins.Of(app)) PostMessageW(w.Hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < a.Double("timeoutMs", 5000) && procs.Any(p => { try { return !p.HasExited; } catch { return false; } }))
                    Control.Sleep(100, checkPause: false);
                var left = procs.Where(p => { try { return !p.HasExited; } catch { return false; } }).Select(p => p.Id).ToList();
                return Out(new() { ["exited"] = left.Count == 0, ["stillRunning"] = left });
            });

        yield return new("open_url", "Open a URL in the default browser (or with app).",
            S.Object(new JsonObject { ["url"] = S.Str("URL"), ["app"] = S.Str("Exe to open it with (msedge, chrome, firefox)") }, "url"),
            a => { ShellOpen(a.ReqStr("url"), a.Str("app")); return Out(); });

        yield return new("open_file", "Open a file or folder with its default app (or with app).",
            S.Object(new JsonObject { ["path"] = S.Str("File or folder"), ["app"] = S.Str("Exe to open it with") }, "path"),
            a =>
            {
                var path = a.ReqStr("path");
                if (!File.Exists(path) && !Directory.Exists(path)) throw new ToolError($"no such file or folder: {path}");
                ShellOpen(path, a.Str("app"));
                return Out();
            });

        yield return new("wait_for_window", "Wait until an app has a visible window (optionally whose title contains titleContains).",
            S.Object(new JsonObject { ["app"] = AppSchema(), ["titleContains"] = S.Str("Title substring"), ["timeoutMs"] = S.Num("Default 10000") }),
            a =>
            {
                var app = a.Str("app"); var title = a.Str("titleContains");
                if (app == null && title == null) throw new ToolError("give app and/or titleContains");
                var sw = Stopwatch.StartNew();
                while (true)
                {
                    var w = Wins.List().FirstOrDefault(x => (app == null || Wins.Matches(x, app)) && (title == null || x.Title.Contains(title, StringComparison.OrdinalIgnoreCase)));
                    if (w != null) return Out(new() { ["found"] = true, ["window"] = Wins.Json(w, GetForegroundWindow()), ["elapsedMs"] = sw.ElapsedMilliseconds });
                    if (sw.ElapsedMilliseconds >= a.Double("timeoutMs", 10000)) return Out(new() { ["found"] = false, ["elapsedMs"] = sw.ElapsedMilliseconds });
                    Control.Sleep(150, checkPause: false);
                }
            }, WhilePaused: true);
    }

    static void ShellOpen(string target, string? app)
    {
        var psi = app == null ? new ProcessStartInfo(target) { UseShellExecute = true } : new ProcessStartInfo(app) { UseShellExecute = true, ArgumentList = { target } };
        try { Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception e) { throw new ToolError($"couldn't open {target}: {e.Message}"); }
    }

    // ---------------- Accessibility (UI Automation) ----------------
    static JsonObject QuerySchema() => S.Obj("Element query (first match is used)", new JsonObject
    {
        ["role"] = S.Str("Control type, e.g. Button, Edit, MenuItem, CheckBox, ListItem"), ["title"] = S.Str("Exact name"),
        ["titleContains"] = S.Str("Case-insensitive substring of name or help text"), ["identifier"] = S.Str("AutomationId"),
        ["value"] = S.Str("Exact value as text"), ["className"] = S.Str("Win32/UIA class name"),
    });

    static JsonObject TargetProps(JsonObject extra)
    {
        var o = new JsonObject
        {
            ["app"] = AppSchema(), ["window"] = S.Str("Title substring or index among the app's windows (default: frontmost)"),
            ["windowId"] = S.Int("Window id from list_windows (instead of app)"),
        };
        foreach (var (k, v) in extra) o[k] = v!.DeepClone();
        return o;
    }

    static AutomationElement RootOf(Args a) => Uia.Root(Wins.Find(a.Str("app"), a.Str("window"), a.Int("windowId")));

    static IEnumerable<ToolDef> Accessibility()
    {
        yield return new("ax_tree", "UI Automation tree of an app's window (control view). Nodes: role (control type), title (name), value, identifier (AutomationId), className, enabled, focused, frame (desktop pixels), path (child indexes from the window; pass it to ax_press etc.).",
            S.Object(TargetProps(new JsonObject { ["maxDepth"] = S.Int("Default 8"), ["maxNodes"] = S.Int("Default 400") })),
            a => Out(Uia.Tree(RootOf(a), a.Int("maxDepth", 8), a.Int("maxNodes", 400))), WhilePaused: true);

        yield return new("ax_find", "Find UI Automation elements matching role / title / titleContains / identifier / value / className. Returns nodes with paths and actions.",
            S.Object(TargetProps(new JsonObject
            {
                ["role"] = S.Str("Control type, e.g. Button"), ["title"] = S.Str("Exact name"), ["titleContains"] = S.Str("Substring of name or help text"),
                ["identifier"] = S.Str("AutomationId"), ["value"] = S.Str("Exact value"), ["className"] = S.Str("Class name"), ["limit"] = S.Int("Default 20"),
            })),
            a =>
            {
                var q = Uia.Query.From(a);
                if (q.Empty) throw new ToolError("give at least one of role, title, titleContains, identifier, value, className");
                var hits = Uia.Find(RootOf(a), q, a.Int("limit", 20));
                return Out(new() { ["matches"] = hits.Select(h => Uia.Node(h.e, h.path, withActions: true)).ToList() });
            }, WhilePaused: true);

        yield return new("ax_press", "Press an element (Invoke, else Toggle, Select or Expand/Collapse) given by path or query.",
            S.Object(TargetProps(new JsonObject { ["path"] = S.Ints("Path from ax_tree / ax_find"), ["query"] = QuerySchema() })),
            a =>
            {
                var (e, path) = Uia.Resolve(RootOf(a), a);
                var how = Uia.Press(e);
                return Out(new() { ["pressed"] = Uia.Node(e, path), ["action"] = how });
            });

        yield return new("ax_set_value", "Set an element's value (text fields via ValuePattern, sliders via RangeValue, checkboxes via Toggle with true/false) by path or query.",
            S.Object(TargetProps(new JsonObject { ["path"] = S.Ints("Path"), ["query"] = QuerySchema(), ["value"] = S.Str("New value") }), "value"),
            a =>
            {
                var (e, path) = Uia.Resolve(RootOf(a), a);
                var how = Uia.SetValue(e, a.ReqStr("value"));
                return Out(new() { ["element"] = Uia.Node(e, path), ["via"] = how });
            });

        yield return new("ax_focus", "Give an element keyboard focus by path or query (its window comes forward).",
            S.Object(TargetProps(new JsonObject { ["path"] = S.Ints("Path"), ["query"] = QuerySchema() })),
            a =>
            {
                var w = Wins.Find(a.Str("app"), a.Str("window"), a.Int("windowId"));
                Wins.Activate(w.Hwnd);
                var (e, path) = Uia.Resolve(Uia.Root(w), a);
                e.SetFocus();
                return Out(new() { ["focused"] = Uia.Node(e, path) });
            });

        yield return new("wait_for_ax", "Wait until an element matching query appears in the app's window.",
            S.Object(TargetProps(new JsonObject { ["query"] = QuerySchema(), ["timeoutMs"] = S.Num("Default 10000") }), "query"),
            a =>
            {
                var q = Uia.Query.From(a.Object("query")!);
                var sw = Stopwatch.StartNew();
                while (true)
                {
                    try
                    {
                        var hits = Uia.Find(RootOf(a), q, 1);
                        if (hits.Count > 0) return Out(new() { ["found"] = true, ["element"] = Uia.Node(hits[0].e, hits[0].path, true), ["elapsedMs"] = sw.ElapsedMilliseconds });
                    }
                    catch (ToolError) when (sw.ElapsedMilliseconds < a.Double("timeoutMs", 10000)) { }
                    if (sw.ElapsedMilliseconds >= a.Double("timeoutMs", 10000)) return Out(new() { ["found"] = false, ["elapsedMs"] = sw.ElapsedMilliseconds });
                    Control.Sleep(200, checkPause: false);
                }
            }, WhilePaused: true);
    }

    // ---------------- Clipboard ----------------
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();

    static IEnumerable<ToolDef> ClipboardTools()
    {
        yield return new("clipboard_get", "Clipboard contents: text, file paths, available formats, changeCount.",
            S.Object(), a => Out(App.OnUi(() =>
            {
                var d = System.Windows.Forms.Clipboard.GetDataObject();
                var o = new Dictionary<string, object?>
                {
                    ["text"] = System.Windows.Forms.Clipboard.ContainsText() ? System.Windows.Forms.Clipboard.GetText() : null,
                    ["formats"] = d?.GetFormats()?.ToList() ?? new List<string>(),
                    ["changeCount"] = GetClipboardSequenceNumber(),
                };
                if (System.Windows.Forms.Clipboard.ContainsFileDropList()) o["files"] = System.Windows.Forms.Clipboard.GetFileDropList().Cast<string>().ToList();
                return o;
            })), WhilePaused: true);

        yield return new("clipboard_set", "Set the clipboard to text or to file paths.",
            S.Object(new JsonObject { ["text"] = S.Str("Text"), ["files"] = S.Strs("File paths") }),
            a =>
            {
                var text = a.Str("text"); var files = a.Strings("files");
                if (text == null && files == null) throw new ToolError("give text or files");
                App.OnUi(() =>
                {
                    if (files != null)
                    {
                        var sc = new System.Collections.Specialized.StringCollection();
                        sc.AddRange(files.Select(Path.GetFullPath).ToArray());
                        System.Windows.Forms.Clipboard.SetFileDropList(sc);
                    }
                    else if (text!.Length == 0) System.Windows.Forms.Clipboard.Clear();
                    else System.Windows.Forms.Clipboard.SetText(text);
                    return 0;
                });
                return Out(new() { ["changeCount"] = GetClipboardSequenceNumber() });
            });

        yield return new("clipboard_change_count", "The clipboard sequence number (increments on every copy).",
            S.Object(), a => Out(new() { ["changeCount"] = GetClipboardSequenceNumber() }), WhilePaused: true);
    }

    // ---------------- Menus, tray icons, focus ----------------
    static IEnumerable<ToolDef> MenuTools()
    {
        yield return new("menu", "Pick an item from an app window's menu bar, e.g. [\"File\", \"Save As\"] or [\"View\", \"Zoom\", \"Zoom In\"] (names as shown, without & or shortcuts). popup: true picks from the menu that is open right now instead (a context menu or a tray icon's menu, after a right click). An empty itemPath with popup: true lists the open menu's items.",
            S.Object(new JsonObject
            {
                ["app"] = AppSchema(), ["window"] = S.Str("Title substring or index"), ["windowId"] = S.Int("Window id"),
                ["itemPath"] = S.Strs("Item names, outermost first"), ["popup"] = S.Bool("Pick from the open popup menu (default false)"),
            }, "itemPath"), a =>
            {
                var path = a.Strings("itemPath") ?? new();
                bool popup = a.Bool("popup", false);
                if (popup && path.Count == 0) return Out(new() { ["items"] = Menus.PopupItems() });
                var w = popup && a.Str("app") == null && a.Int("windowId") == null ? null : Wins.Find(a.Str("app"), a.Str("window"), a.Int("windowId"));
                using (HumanInput.Shared.OwnUiaAction()) return Out(Menus.Pick(w, path, popup));
            });

        yield return new("status_items", "Icons in the notification area (system tray), left to right: name (the icon's tooltip), area (visible on the taskbar, or overflow behind the ^ button), index, frame and center in desktop pixels. includeOverflow opens the ^ panel to list hidden icons too.",
            S.Object(new JsonObject { ["app"] = S.Str("Only icons whose name contains this"), ["includeOverflow"] = S.Bool("Open the hidden-icons panel and list those too (default false)") }),
            a =>
            {
                var icons = Menus.TrayIcons(a.Bool("includeOverflow", false));
                if (a.Str("app") is string f) icons = icons.Where(i => i.Name.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
                return Out(new() { ["items"] = icons.Select(Menus.Json).ToList() });
            }, WhilePaused: true);

        yield return new("click_status_item", "Click a notification-area (tray) icon chosen by a part of its name (see status_items) and index among the matches (default 0): a real mouse click at its centre. button right opens its context menu (then pick with menu {popup: true}); count 2 double-clicks. Opens the hidden-icons panel when the icon is there.",
            S.Object(new JsonObject { ["app"] = S.Str("Part of the icon's name"), ["index"] = S.Int("Among the matches (default 0)"), ["button"] = ButtonSchema(), ["count"] = S.Int("1 or 2") }, "app"),
            a =>
            {
                var icon = Menus.FindIcon(a.ReqStr("app"), a.Int("index", 0));
                if (icon.Frame.IsEmpty) throw new ToolError($"'{icon.Name}' has no place on screen");
                Driver.Shared.MoveTo(icon.Frame.X + icon.Frame.Width / 2, icon.Frame.Y + icon.Frame.Height / 2);
                Control.Sleep(60);
                Driver.Shared.Click(a.Str("button", "left"), a.Int("count", 1));
                return Out(new() { ["clicked"] = Menus.Json(icon) });
            });

        yield return new("menu_extra", "Open a notification-area (tray) icon's context menu with a right click and pick itemPath in it (e.g. [\"Settings\"]). An empty itemPath opens the menu and lists its items.",
            S.Object(new JsonObject { ["app"] = S.Str("Part of the icon's name"), ["index"] = S.Int("Among the matches (default 0)"), ["itemPath"] = S.Strs("Item names") }, "app"),
            a =>
            {
                var icon = Menus.FindIcon(a.ReqStr("app"), a.Int("index", 0));
                Driver.Shared.MoveTo(icon.Frame.X + icon.Frame.Width / 2, icon.Frame.Y + icon.Frame.Height / 2);
                Control.Sleep(60);
                Driver.Shared.Click("right", 1);
                Control.Sleep(400);
                var path = a.Strings("itemPath") ?? new();
                if (path.Count == 0) return Out(new() { ["icon"] = Menus.Json(icon), ["items"] = Menus.PopupItems() });
                using (HumanInput.Shared.OwnUiaAction()) return Out(Menus.Pick(null, path, popup: true));
            });

        yield return new("watch_focus", "Focus timeline. action start: begin recording foreground-window changes (foregroundChanged, with appActivated/appDeactivated when the app changes, and minimized/restored). Each event: seq, t (ms since start), atMillis, kind, pid, app, window {windowId, title, bounds}. action read: events after since (use the returned next as the next since) plus bounces — a window that lost the foreground and got it back within bounceMs (default 200). action stop: stop recording.",
            S.Object(new JsonObject
            {
                ["action"] = S.Enum("Default read", "start", "read", "stop"), ["since"] = S.Int("read: events with seq > since"),
                ["limit"] = S.Int("read: max events (default 500)"), ["bounceMs"] = S.Num("read: max gap for a bounce (default 200)"),
            }), a => a.Enum("action", "read", "start", "read", "stop") switch
            {
                "start" => Out(FocusWatch.Shared.Start()),
                "stop" => Out(FocusWatch.Shared.Stop()),
                _ => Out(FocusWatch.Shared.Read(a.Int("since", 0), a.Int("limit", 500), a.Double("bounceMs", 200))),
            }, WhilePaused: true);
    }

    // ---------------- Microphone and cameras ----------------
    static IEnumerable<ToolDef> MediaTools()
    {
        yield return new("list_media_devices", "Microphones and cameras: id, name, state, default, and whether Windows lets desktop apps use the microphone and camera (Settings › Privacy). Lists only.",
            S.Object(), a => Out(MediaDevices.List()), WhilePaused: true);

        yield return new("record_audio", "Record sound from a microphone to a .wav. {seconds} records and returns when done (max 600); {action: start} returns at once with an id while it keeps recording (stops by itself after maxSeconds, default 600), then {action: stop, id} finishes it; {action: list} shows running ones. The result has path, bytes, durationSeconds, peakDb/rmsDb (dBFS), digitalSilence and loud: stretches at or above loudDb (default -35) as {start, end, peakDb} in seconds. Locking or pausing Keywright stops a recording and deletes the file.",
            S.Object(new JsonObject
            {
                ["action"] = S.Enum("Default record (needs seconds)", "record", "start", "stop", "list"), ["seconds"] = S.Num("record: how long (max 600)"),
                ["maxSeconds"] = S.Num("start: stop by itself after this long (default 600, max 3600)"), ["id"] = S.Str("stop: which recording"),
                ["device"] = S.Str("Microphone id or a unique part of its name (default: the default microphone)"),
                ["path"] = S.Str("Output .wav"), ["loudDb"] = S.Num("Loud level in dBFS (default -35)"),
            }), a =>
            {
                switch (a.Enum("action", "record", "record", "start", "stop", "list"))
                {
                    case "list": return Out(new() { ["running"] = AudioRecording.ListRunning() });
                    case "stop": return Out(AudioRecording.Find(a.Str("id")).Stop());
                    case "start":
                        var r = AudioRecording.Start(a.Str("device"), a.Str("path"), Math.Clamp(a.Double("maxSeconds", 600), 1, 3600), a.Double("loudDb", -35));
                        return Out(new() { ["id"] = r.Id, ["path"] = r.Path, ["device"] = r.Device, ["recording"] = true });
                    default:
                        var secs = a.Double("seconds") ?? throw new ToolError("seconds is required (or use action start/stop)");
                        var rec = AudioRecording.Start(a.Str("device"), a.Str("path"), 0, a.Double("loudDb", -35));
                        try { Control.Sleep(Math.Clamp(secs, 0.1, 600) * 1000, checkPause: true); }
                        catch { AudioRecording.DiscardAll("call ended early"); throw; }
                        return Out(rec.Stop());
                }
            });

        yield return new("capture_camera_frame", "One still from a camera (the laptop's own or a USB webcam). Waits warmupMs after the camera starts so exposure settles. Returns the image, the saved path, its pixel size and the device.",
            S.Object(new JsonObject
            {
                ["device"] = S.Str("Camera id or a unique part of its name (default: the front camera)"), ["path"] = S.Str("Save here (.jpg or .png)"),
                ["warmupMs"] = S.Num("Default 1000"), ["timeoutMs"] = S.Num("Default 10000"), ["inline"] = S.Bool("Return the image in the result (default true)"),
            }), a =>
            {
                var o = Out(Camera.Still(a.Str("device"), a.Str("path"), a.Double("warmupMs", 1000), a.Double("timeoutMs", 10000), out var bytes, out var mime));
                if (a.Bool("inline", true)) o.Image = (Convert.ToBase64String(bytes), mime);
                return o;
            });
    }
}
