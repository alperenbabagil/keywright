// Key and modifier names → Windows virtual-key codes. Names follow the Mac app where the key
// exists on both ("delete" is Backspace there, so it is here too); single characters are left to
// the app, which maps them through the active keyboard layout.
namespace Keywright.Core;

public enum Modifier { Ctrl, Alt, Shift, Win }

public static class KeyMap
{
    public const ushort VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B;

    public static ushort Vk(this Modifier m) => m switch
    {
        Modifier.Ctrl => VK_CONTROL, Modifier.Alt => VK_MENU, Modifier.Shift => VK_SHIFT, _ => VK_LWIN,
    };

    public static Modifier ParseModifier(string name) => name.Trim().ToLowerInvariant() switch
    {
        "ctrl" or "control" or "ctl" => Modifier.Ctrl,
        "alt" or "opt" or "option" => Modifier.Alt,
        "shift" => Modifier.Shift,
        "win" or "windows" or "super" or "meta" => Modifier.Win,
        "cmd" or "command" => throw new ToolError("cmd is a Mac key: on Windows use ctrl for shortcuts (ctrl+c, ctrl+v) or win for the Windows key"),
        "fn" => throw new ToolError("fn can't be posted on Windows (the keyboard handles it in hardware)"),
        var other => throw new ToolError($"unknown modifier '{other}': use ctrl, alt, shift or win"),
    };

    static readonly Dictionary<string, ushort> Named = Build();

    static Dictionary<string, ushort> Build()
    {
        var d = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
        {
            ["esc"] = 0x1B, ["escape"] = 0x1B, ["return"] = 0x0D, ["enter"] = 0x0D, ["tab"] = 0x09, ["space"] = 0x20,
            ["delete"] = 0x08, ["backspace"] = 0x08, ["forwarddelete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D,
            ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
            ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
            ["capslock"] = 0x14, ["printscreen"] = 0x2C, ["pause"] = 0x13, ["scrolllock"] = 0x91, ["numlock"] = 0x90,
            ["menu"] = 0x5D, ["apps"] = 0x5D, ["contextmenu"] = 0x5D,
            ["volumeup"] = 0xAF, ["volumedown"] = 0xAE, ["mute"] = 0xAD,
            ["playpause"] = 0xB3, ["nexttrack"] = 0xB0, ["prevtrack"] = 0xB1,
            ["ctrl"] = VK_CONTROL, ["control"] = VK_CONTROL, ["shift"] = VK_SHIFT, ["alt"] = VK_MENU, ["opt"] = VK_MENU,
            ["win"] = VK_LWIN, ["lctrl"] = 0xA2, ["rctrl"] = 0xA3, ["lshift"] = 0xA0, ["rshift"] = 0xA1,
            ["lalt"] = 0xA4, ["ralt"] = 0xA5, ["lwin"] = 0x5B, ["rwin"] = 0x5C,
        };
        for (int i = 1; i <= 24; i++) d[$"f{i}"] = (ushort)(0x70 + i - 1);
        for (char c = 'a'; c <= 'z'; c++) d[c.ToString()] = (ushort)char.ToUpperInvariant(c);
        for (char c = '0'; c <= '9'; c++) d[c.ToString()] = c;
        for (int i = 0; i <= 9; i++) d[$"num{i}"] = (ushort)(0x60 + i);
        return d;
    }

    /// Keys that need the extended-key flag in SendInput.
    public static bool IsExtended(ushort vk) => vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28
        or 0x2D or 0x2E or 0x5B or 0x5C or 0x5D or 0xA3 or 0xA5 or 0x6F or 0x90 or 0x2C
        or 0xAD or 0xAE or 0xAF or 0xB0 or 0xB1 or 0xB3;

    /// A named key or a raw virtual-key code ("0x1B", "27"); null for a single character the
    /// app must look up in the keyboard layout.
    public static ushort? Lookup(string name)
    {
        var n = name.Trim();
        if (Named.TryGetValue(n, out var vk)) return vk;
        if (n.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && n.Length > 2 &&
            ushort.TryParse(n[2..], System.Globalization.NumberStyles.HexNumber, null, out var hex) && hex is > 0 and < 256) return hex;
        if (n.Length > 1 && ushort.TryParse(n, out var dec) && dec is > 0 and < 256) return dec;
        if (n.Length == 1) return null;
        throw new ToolError($"unknown key '{name}': use a name (esc, return, tab, space, delete, forwarddelete, left/right/up/down, home, end, pageup, pagedown, f1-f24, a-z, 0-9, volumeup…), a character, or a virtual-key code like 0x1B");
    }

    /// "ctrl+shift+t" → (modifiers, key). Lets agents pass a whole shortcut as key.
    public static (List<Modifier> mods, string key) SplitCombo(string combo)
    {
        if (combo.Length <= 1 || !combo.Contains('+') || combo == "+") return (new(), combo);
        var parts = combo.Split('+');
        // "ctrl++" means ctrl and the plus key.
        if (combo.EndsWith("++")) parts = combo[..^2].Split('+').Append("+").ToArray();
        var key = parts[^1];
        return (parts[..^1].Where(p => p.Length > 0).Select(ParseModifier).ToList(), key);
    }
}
