// Menus and notification-area (tray) icons through UI Automation.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Keywright.Core;

namespace Keywright;

static class Menus
{
    /// "&File" / "File\tCtrl+N" → "File", so itemPath names match what people see.
    public static string Clean(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var s = name.Replace("&", "");
        int tab = s.IndexOf('\t');
        if (tab >= 0) s = s[..tab];
        return s.Trim().TrimEnd('.', '…').Trim();
    }

    static bool NameMatches(AutomationElement e, string want)
    {
        var have = Clean(e.Current.Name);
        var w = Clean(want);
        return string.Equals(have, w, StringComparison.OrdinalIgnoreCase);
    }

    static List<AutomationElement> FindAll(AutomationElement root, ControlType type) =>
        root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, type)).Cast<AutomationElement>().ToList();

    /// Open popup menus on the desktop (Win32 #32768 menus and modern ones), newest last.
    public static List<AutomationElement> OpenPopups(int? pid = null)
    {
        var cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Menu);
        var list = AutomationElement.RootElement.FindAll(TreeScope.Children, cond).Cast<AutomationElement>().ToList();
        // Some apps host their popup inside a top-level window (WPF, Chromium): look one level down too.
        foreach (var w in AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition).Cast<AutomationElement>())
        {
            try
            {
                if (pid != null && w.Current.ProcessId != pid) continue;
                var c = w.Current.ClassName;
                if (c is "#32768" or "Xaml_WindowedPopupClass" or "Popup" || c.Contains("Popup") || c.Contains("Menu"))
                    list.AddRange(w.FindAll(TreeScope.Subtree, cond).Cast<AutomationElement>());
            }
            catch (ElementNotAvailableException) { }
        }
        // Win32 popups (#32768) are top-level windows; UI Automation may also call them offscreen,
        // so they are found by class and kept whenever they have a place on screen.
        foreach (var w in Wins.List(true).Where(w => w.Class == "#32768" && (pid == null || w.Pid == pid)))
        {
            try { list.Add(AutomationElement.FromHandle(w.Hwnd)); } catch (ElementNotAvailableException) { }
        }
        return list.Distinct().Where(m => { try { var r = m.Current.BoundingRectangle; return !r.IsEmpty && r.Width > 0; } catch { return false; } }).ToList();
    }

    static List<AutomationElement> ItemsOf(AutomationElement menu) => FindAll(menu, ControlType.MenuItem);

    static AutomationElement? FindInPopups(string name, int? pid, int waitMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            foreach (var p in Enumerable.Reverse(OpenPopups(pid)))
            {
                var hit = ItemsOf(p).FirstOrDefault(i => NameMatches(i, name));
                if (hit != null) return hit;
            }
            if (sw.ElapsedMilliseconds >= waitMs) return null;
            Control.Sleep(80, checkPause: false);
        }
    }

    public static List<string> PopupItems(int? pid = null) =>
        OpenPopups(pid).SelectMany(ItemsOf).Select(i => Clean(i.Current.Name)).Where(n => n.Length > 0).Distinct().ToList();

    /// Opens or runs one item: submenus expand, leaves are invoked.
    static string Activate(AutomationElement item, bool last)
    {
        if (!item.Current.IsEnabled) throw new ToolError($"menu item '{Clean(item.Current.Name)}' is disabled");
        if (!last && item.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var x)) { ((ExpandCollapsePattern)x).Expand(); return "expand"; }
        if (item.TryGetCurrentPattern(InvokePattern.Pattern, out var i)) { ((InvokePattern)i).Invoke(); return "invoke"; }
        if (item.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var x2)) { ((ExpandCollapsePattern)x2).Expand(); return "expand"; }
        if (item.TryGetCurrentPattern(TogglePattern.Pattern, out var t)) { ((TogglePattern)t).Toggle(); return "toggle"; }
        throw new ToolError($"menu item '{Clean(item.Current.Name)}' can't be pressed");
    }

    /// Picks itemPath from the window's menu bar, or (popup: true) from the open popup menu.
    public static Dictionary<string, object?> Pick(Win? w, List<string> path, bool popup)
    {
        if (path.Count == 0) throw new ToolError("itemPath is empty");
        int? pid = w?.Pid;
        var steps = new List<object?>();
        for (int k = 0; k < path.Count; k++)
        {
            bool last = k == path.Count - 1;
            AutomationElement? item;
            if (k == 0 && !popup)
            {
                var root = AutomationElement.FromHandle(w!.Hwnd);
                var bar = FindAll(root, ControlType.MenuBar).FirstOrDefault(b => b.Current.AutomationId != "SystemMenuBar")
                    ?? throw new ToolError($"{w.Exe} '{w.Title}' has no menu bar that UI Automation can see. Try ax_find with role MenuItem, or keys (alt, then the underlined letter).");
                var items = ItemsOf(bar);
                item = items.FirstOrDefault(i => NameMatches(i, path[0]))
                    ?? throw new ToolError($"no '{path[0]}' in the menu bar: {string.Join(", ", items.Select(i => Clean(i.Current.Name)))}");
            }
            else
            {
                item = FindInPopups(path[k], k == 0 ? null : pid, 1500);
                if (item == null)
                {
                    var shown = PopupItems();
                    CloseMenus();
                    throw new ToolError($"no '{path[k]}' in the open menu" + (shown.Count > 0 ? $": {string.Join(", ", shown)}" : " (no menu is open)"));
                }
                try { pid ??= item.Current.ProcessId; } catch { }
            }
            var how = Activate(item, last);
            steps.Add(new Dictionary<string, object?> { ["item"] = Clean(item.Current.Name), ["action"] = how });
            if (!last) Control.Sleep(120, checkPause: false);
        }
        return new() { ["picked"] = path, ["steps"] = steps };
    }

    public static void CloseMenus()
    {
        // Esc to the menu owner closes a stuck popup.
        if (OpenPopups().Count > 0) Driver.Shared.Tap(0x1B);
    }

    // ---- Notification area ----

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string cls, string? title);

    public sealed record TrayIcon(AutomationElement E, string Name, string Area, int Index, System.Drawing.Rectangle Frame);

    static IEnumerable<AutomationElement> Buttons(AutomationElement root) =>
        root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)).Cast<AutomationElement>();

    static System.Drawing.Rectangle Rect(AutomationElement e)
    {
        var r = e.Current.BoundingRectangle;
        return r.IsEmpty || double.IsInfinity(r.X) ? System.Drawing.Rectangle.Empty : new((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height);
    }

    /// Icons in the notification area: area visible (taskbar) or overflow (behind the ^ button).
    public static List<TrayIcon> TrayIcons(bool openOverflow)
    {
        var list = new List<TrayIcon>();
        var tray = FindWindowW("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero) throw new ToolError("no taskbar (Shell_TrayWnd) found");
        var taskbar = AutomationElement.FromHandle(tray);
        var notify = taskbar.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, "TrayNotifyWnd")) ?? taskbar;
        int i = 0;
        foreach (var b in Buttons(notify))
        {
            var parent = TreeWalker.ControlViewWalker.GetParent(b);
            var pname = parent?.Current.Name ?? "";
            if (!pname.Contains("Notification", StringComparison.OrdinalIgnoreCase) && !pname.Contains("Promoted", StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(new TrayIcon(b, b.Current.Name, "visible", i++, Rect(b)));
        }
        var overflowWnd = FindWindowW("NotifyIconOverflowWindow", null);
        if (openOverflow && overflowWnd != IntPtr.Zero && !Native.IsWindowVisible(overflowWnd)) OpenOverflow(notify);
        if (overflowWnd != IntPtr.Zero && Native.IsWindowVisible(overflowWnd))
        {
            i = 0;
            foreach (var b in Buttons(AutomationElement.FromHandle(overflowWnd)))
                list.Add(new TrayIcon(b, b.Current.Name, "overflow", i++, Rect(b)));
        }
        return list;
    }

    static void OpenOverflow(AutomationElement notify)
    {
        var chevron = Buttons(notify).FirstOrDefault(b => b.Current.AutomationId == "1502" || (b.Current.Name ?? "").Contains("hidden icons", StringComparison.OrdinalIgnoreCase));
        if (chevron == null) return;
        if (chevron.TryGetCurrentPattern(InvokePattern.Pattern, out var p)) ((InvokePattern)p).Invoke();
        Control.Sleep(300, checkPause: false);
    }

    public static Dictionary<string, object?> Json(TrayIcon t) => new()
    {
        ["name"] = t.Name, ["area"] = t.Area, ["index"] = t.Index, ["frame"] = Displays.Rect(t.Frame),
        ["center"] = new Dictionary<string, object?> { ["x"] = t.Frame.X + t.Frame.Width / 2, ["y"] = t.Frame.Y + t.Frame.Height / 2 },
    };

    public static TrayIcon FindIcon(string name, int index)
    {
        var hits = TrayIcons(openOverflow: false).Where(t => t.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (hits.Count == 0) hits = TrayIcons(openOverflow: true).Where(t => t.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (hits.Count == 0) throw new ToolError($"no notification-area icon whose name contains '{name}' (see status_items)");
        if (index < 0 || index >= hits.Count) throw new ToolError($"{hits.Count} icon(s) match '{name}'; index {index} is out of range");
        return hits[index];
    }
}
