// The MCP tool set for Windows. Names and arguments follow the Mac app where the feature exists
// on both; every result is JSON (also as text) and carries humanInput, cursor and activeApp.
// Calls run one at a time; a failing call releases every held button and key.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Keywright.Core;

namespace Keywright;

sealed class ToolOutput
{
    public Dictionary<string, object?> Json = new();
    public (string base64, string mime)? Image;
    public ToolOutput() { }
    public ToolOutput(Dictionary<string, object?> json) { Json = json; }
}

sealed record ToolDef(string Name, string Description, JsonObject Schema, Func<Args, ToolOutput> Run, bool WhilePaused = false);

sealed class ToolHost : IToolHost
{
    public string Version => App.Version;
    public string Instructions => Tools.Instructions;
    public JsonArray ListTools() => Tools.McpTools();
    public Task<JsonObject> CallAsync(string name, JsonObject? arguments) => Tools.CallAsync(name, arguments);
}

static partial class Tools
{
    static readonly SemaphoreSlim serial = new(1, 1);

    public static readonly HashSet<string> InputTools = new() { "warp", "move", "move_to", "drag", "push_edge", "click", "down", "up", "scroll", "key", "type_text", "hold", "chord", "release_all" };
    public static readonly HashSet<string> KeyTools = new() { "key", "type_text", "hold", "chord" };

    static readonly string[] BuiltInRefuse =
    {
        "WindowsTerminal.exe", "OpenConsole.exe", "conhost.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "Code.exe", "Cursor.exe",
        "Windsurf.exe", "wezterm-gui.exe", "alacritty.exe", "mintty.exe", "Hyper.exe", "Tabby.exe", "warp.exe", "terminalo.exe",
    };

    static JsonObject InputProps() => new()
    {
        ["humanQuietMs"] = S.Num("Refuse (error, nothing posted) if human input — any mouse, key or scroll event Keywright did not post — arrived within this many ms before the call. Default 0 (off) unless set in the registry (humanQuietMs)."),
    };

    static JsonObject KeyTargetProps() => new()
    {
        ["keyTarget"] = S.Str("Refuse (nothing posted) unless this app is the active one: exe name (notepad) or pid. The keys go to the active app."),
        ["allowActive"] = S.Bool("Post even if the active app is a terminal or editor on the refuse list (default false)."),
        ["refuseIfActive"] = S.Strs("Exe names that must not be active (default: terminals and editors that may host the agent)."),
    };

    public static JsonArray McpTools()
    {
        var arr = new JsonArray();
        foreach (var d in All)
        {
            var schema = (JsonObject)d.Schema.DeepClone();
            if (schema["properties"] is JsonObject props)
            {
                if (InputTools.Contains(d.Name)) foreach (var (k, v) in InputProps()) props[k] = v!.DeepClone();
                if (KeyTools.Contains(d.Name)) foreach (var (k, v) in KeyTargetProps()) props[k] = v!.DeepClone();
            }
            arr.Add(new JsonObject { ["name"] = d.Name, ["description"] = d.Description, ["inputSchema"] = schema });
        }
        return arr;
    }

    static void RequireKeyTarget(Args a)
    {
        var exe = Wins.ActiveExe();
        var name = Path.GetFileNameWithoutExtension(exe);
        if (a.Str("keyTarget") is string target)
        {
            var t = target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? target[..^4] : target;
            var active = Wins.Active();
            bool ok = string.Equals(name, t, StringComparison.OrdinalIgnoreCase) || (int.TryParse(target, out var pid) && active["pid"] is int p && p == pid);
            if (!ok) throw new ToolError($"refused: the active app is {name}, not {target}. Bring it forward with activate_app first. Nothing posted.");
            return;
        }
        if (a.Bool("allowActive", false)) return;
        var refuse = a.Strings("refuseIfActive") ?? Settings.RefuseKeysTo?.ToList() ?? BuiltInRefuse.ToList();
        if (refuse.Any(r => string.Equals(r, exe, StringComparison.OrdinalIgnoreCase) || string.Equals(r, name, StringComparison.OrdinalIgnoreCase)))
            throw new ToolError($"refused: {name} ({exe}) is the active app, so these keys would go to it — it may be the terminal running this agent, where Esc or Ctrl+C cancels the tool call. Bring the target app forward with activate_app, pass keyTarget, or allowActive: true. Nothing posted.");
    }

    static JsonObject Envelope(Dictionary<string, object?> d) => (JsonObject)JsonSerializer.SerializeToNode(d)!;

    static JsonObject Result(Dictionary<string, object?> json, (string base64, string mime)? image, bool isError)
    {
        var structured = Envelope(json);
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = structured.ToJsonString() });
        if (image is { } img) content.Add(new JsonObject { ["type"] = "image", ["data"] = img.base64, ["mimeType"] = img.mime });
        return new JsonObject { ["content"] = content, ["structuredContent"] = structured.DeepClone(), ["isError"] = isError };
    }

    public static async Task<JsonObject> CallAsync(string name, JsonObject? arguments)
    {
        await serial.WaitAsync();
        try { return await Task.Run(() => CallSync(name, arguments)); }
        finally { serial.Release(); }
    }

    static JsonObject CallSync(string name, JsonObject? arguments)
    {
        var start = Stopwatch.StartNew();
        Control.Begin();
        try
        {
            var def = All.FirstOrDefault(d => d.Name == name);
            if (def == null) return Result(new() { ["ok"] = false, ["error"] = $"unknown tool {name}" }, null, true);
            try
            {
                Control.CheckLocked();
                if (!def.WhilePaused) Control.CheckPaused();
                var a = new Args(arguments);
                bool isInput = InputTools.Contains(name);
                int humanStart = HumanInput.Shared.Total;
                if (KeyTools.Contains(name)) RequireKeyTarget(a);
                if (isInput)
                {
                    HumanInput.Shared.RequireQuiet(a.Double("humanQuietMs") ?? Settings.HumanQuietMs);
                    Driver.Shared.BeginLog();
                }
                ToolOutput o;
                using (name.StartsWith("ax_") ? HumanInput.Shared.OwnUiaAction() : null) o = def.Run(a);
                // Locked while it ran: the result (a screenshot, a tree) must not leave.
                Control.CheckLocked();
                if (isInput) o.Json["posted"] = Driver.Shared.PostedSummary();
                o.Json["humanInput"] = HumanInput.Shared.Report(advance: true, duringFrom: humanStart);
                o.Json["cursor"] = Displays.CursorJson();
                o.Json["activeApp"] = Wins.Active();
                o.Json["ok"] = true;
                Log.Write($"tool {name} ok {start.ElapsedMilliseconds}ms");
                return Result(o.Json, o.Image, false);
            }
            catch (LockedError)
            {
                Driver.Shared.ReleaseAll();
                Log.Write($"tool {name} refused: locked");
                // Nothing about the PC (cursor, active app, input) goes out once it is locked.
                return Result(new() { ["ok"] = false, ["error"] = CallRefusal.Locked, ["locked"] = true }, null, true);
            }
            catch (Exception e)
            {
                var msg = e is ToolError ? e.Message : $"{e.GetType().Name}: {e.Message}";
                Driver.Shared.ReleaseAll();
                Log.Write($"tool {name} error: {msg}");
                if (Control.Locked) return Result(new() { ["ok"] = false, ["error"] = CallRefusal.Locked, ["locked"] = true }, null, true);
                return Result(new()
                {
                    ["ok"] = false, ["error"] = msg, ["paused"] = Control.Paused, ["cursor"] = Displays.CursorJson(),
                    ["activeApp"] = Wins.Active(), ["humanInput"] = HumanInput.Shared.Report(advance: true),
                }, null, true);
            }
        }
        finally { Control.End(); }
    }

    public const string Instructions =
        "Use Keywright to see and control this Windows PC: screenshots, clicking, typing, reading UI (UI Automation) and the clipboard. Don't drive the PC some other way (PowerShell SendKeys, AutoHotkey, Python pyautogui, nircmd, etc.): those skip the owner's lock and approval. If Keywright is locked, ask the user to unlock it from the Keywright tray icon (Windows Hello or password) and retry.\n" +
        "Call say {event: \"start\"} once before your first action and say {event: \"end\"} once when you're finished, so the person at the PC hears that you started and ended controlling it.\n" +
        "Coordinates are physical pixels on the virtual desktop (origin top-left of the primary display, y down), the same in screenshot (see its mapping), list_windows, ax_tree frames and click. Keywright is per-monitor DPI aware, so a 150% display still uses pixels.\n" +
        "Every result carries humanInput: input Keywright did not post (the human's mouse, keys, scrolls, or another program's injected events) — sinceLastCall, duringCall, kinds, msAgo. If it is non-zero around a step, the human may have interfered: re-check the screen before trusting the step. Input tools take humanQuietMs to refuse while the human is active.\n" +
        "Keys go to the active app (every result's activeApp). key, type_text, hold and chord refuse while a terminal or editor that may host you is active (Esc or Ctrl+C there cancels your own tool call); bring the target forward with activate_app or pass keyTarget. Shortcuts use ctrl (not cmd): key {key: \"c\", modifiers: [\"ctrl\"]} or key {key: \"ctrl+c\"}.\n" +
        "Keywright runs without administrator rights on purpose: Windows won't let it click or type into elevated windows or the UAC prompt. If list_windows shows systemPrompts, stop and ask the human.";

    // Helpers shared by the tool groups.
    static List<Modifier> Mods(Args a, string key = "modifiers") => (a.Strings(key) ?? new()).Select(KeyMap.ParseModifier).ToList();

    static T WithModifiers<T>(Args a, Func<T> body)
    {
        var mods = Mods(a);
        Driver.Shared.PressModifiers(mods);
        try { return body(); }
        finally { Driver.Shared.ReleaseModifiers(mods); }
    }

    static Rectangle? RectArg(Args a, string key = "rect")
    {
        if (a.Object(key) is not { } r) return null;
        return new Rectangle((int)r.Req("x"), (int)r.Req("y"), (int)r.Req("width"), (int)r.Req("height"));
    }

    static JsonObject RectSchema() => S.Obj("Rectangle in desktop pixels", new JsonObject { ["x"] = S.Num("x"), ["y"] = S.Num("y"), ["width"] = S.Num("width"), ["height"] = S.Num("height") });
    static JsonObject ModsSchema() => S.Strs("Modifiers held around it: ctrl, alt, shift, win");
    static JsonObject ButtonSchema() => S.Enum("Mouse button (default left = primary)", "left", "right", "middle", "back", "forward");
    static JsonObject AppSchema() => S.Str("App: exe name (notepad, chrome) or pid");
}
