// The accessibility tree through UI Automation. A node's path is the list of child indexes (in
// the control view) from its window, so ax_press / ax_set_value / ax_focus can find it again.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Automation;
using Keywright.Core;

namespace Keywright;

static class Uia
{
    static readonly TreeWalker Walker = TreeWalker.ControlViewWalker;

    public static string Role(AutomationElement e)
    {
        var n = e.Current.ControlType.ProgrammaticName;
        return n.StartsWith("ControlType.") ? n["ControlType.".Length..] : n;
    }

    static string? Value(AutomationElement e)
    {
        try
        {
            if (e.TryGetCurrentPattern(ValuePattern.Pattern, out var v)) return ((ValuePattern)v).Current.Value;
            if (e.TryGetCurrentPattern(TogglePattern.Pattern, out var t)) return ((TogglePattern)t).Current.ToggleState.ToString();
            if (e.TryGetCurrentPattern(RangeValuePattern.Pattern, out var r)) return ((RangeValuePattern)r).Current.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var s)) return ((SelectionItemPattern)s).Current.IsSelected ? "selected" : null;
            if (e.TryGetCurrentPattern(TextPattern.Pattern, out var tp)) return ((TextPattern)tp).DocumentRange.GetText(2000);
        }
        catch (ElementNotAvailableException) { }
        return null;
    }

    static readonly (AutomationPattern p, string name)[] Actions =
    {
        (InvokePattern.Pattern, "invoke"), (TogglePattern.Pattern, "toggle"), (SelectionItemPattern.Pattern, "select"),
        (ExpandCollapsePattern.Pattern, "expandCollapse"), (ValuePattern.Pattern, "setValue"), (RangeValuePattern.Pattern, "setRange"),
        (ScrollItemPattern.Pattern, "scrollIntoView"),
    };

    public static Dictionary<string, object?> Node(AutomationElement e, List<int> path, bool withActions = false)
    {
        var c = e.Current;
        var r = c.BoundingRectangle;
        var o = new Dictionary<string, object?>
        {
            ["role"] = Role(e),
            ["title"] = c.Name,
            ["path"] = path.ToList(),
        };
        var v = Value(e);
        if (!string.IsNullOrEmpty(v)) o["value"] = v.Length > 500 ? v[..500] + "…" : v;
        if (!string.IsNullOrEmpty(c.AutomationId)) o["identifier"] = c.AutomationId;
        if (!string.IsNullOrEmpty(c.ClassName)) o["className"] = c.ClassName;
        if (!string.IsNullOrEmpty(c.HelpText)) o["description"] = c.HelpText;
        if (!c.IsEnabled) o["enabled"] = false;
        if (c.HasKeyboardFocus) o["focused"] = true;
        if (c.IsOffscreen) o["offscreen"] = true;
        if (!r.IsEmpty && !double.IsInfinity(r.X))
            o["frame"] = new Dictionary<string, object?> { ["x"] = (int)r.X, ["y"] = (int)r.Y, ["width"] = (int)r.Width, ["height"] = (int)r.Height };
        if (withActions)
            o["actions"] = Actions.Where(a => e.TryGetCurrentPattern(a.p, out _)).Select(a => a.name).ToList();
        return o;
    }

    static IEnumerable<AutomationElement> Children(AutomationElement e)
    {
        AutomationElement? c;
        try { c = Walker.GetFirstChild(e); } catch (ElementNotAvailableException) { yield break; }
        while (c != null)
        {
            yield return c;
            try { c = Walker.GetNextSibling(c); } catch (ElementNotAvailableException) { yield break; }
        }
    }

    public static AutomationElement Root(Win w) => AutomationElement.FromHandle(w.Hwnd);

    public static Dictionary<string, object?> Tree(AutomationElement root, int maxDepth, int maxNodes)
    {
        int count = 0;
        bool truncated = false;
        Dictionary<string, object?> Walk(AutomationElement e, List<int> path, int depth)
        {
            count++;
            var n = Node(e, path);
            if (depth < maxDepth)
            {
                var kids = new List<object?>();
                int i = 0;
                foreach (var c in Children(e))
                {
                    Control.CheckLocked();
                    if (count >= maxNodes) { truncated = true; break; }
                    kids.Add(Walk(c, path.Append(i).ToList(), depth + 1));
                    i++;
                }
                if (kids.Count > 0) n["children"] = kids;
            }
            else if (Walker.GetFirstChild(e) != null) n["childrenOmitted"] = true;
            return n;
        }
        var tree = Walk(root, new List<int>(), 0);
        return new() { ["tree"] = tree, ["nodes"] = count, ["truncated"] = truncated };
    }

    public static AutomationElement At(AutomationElement root, List<int> path)
    {
        var e = root;
        for (int k = 0; k < path.Count; k++)
        {
            var kids = Children(e).ToList();
            if (path[k] < 0 || path[k] >= kids.Count)
                throw new ToolError($"path {string.Join(",", path)} is stale: step {k} wants child {path[k]} of {kids.Count}. Run ax_find or ax_tree again.");
            e = kids[path[k]];
        }
        return e;
    }

    public sealed record Query(string? Role, string? Title, string? TitleContains, string? Identifier, string? Value, string? ClassName)
    {
        public static Query From(Args q) => new(q.Str("role"), q.Str("title"), q.Str("titleContains"), q.Str("identifier"), q.Str("value"), q.Str("className"));
        public bool Empty => Role == null && Title == null && TitleContains == null && Identifier == null && Value == null && ClassName == null;

        public bool Match(AutomationElement e)
        {
            var c = e.Current;
            if (Role != null && !string.Equals(Uia.Role(e), Role, StringComparison.OrdinalIgnoreCase)) return false;
            if (Title != null && c.Name != Title) return false;
            if (TitleContains != null && !(c.Name ?? "").Contains(TitleContains, StringComparison.OrdinalIgnoreCase)
                && !(c.HelpText ?? "").Contains(TitleContains, StringComparison.OrdinalIgnoreCase)) return false;
            if (Identifier != null && c.AutomationId != Identifier) return false;
            if (ClassName != null && c.ClassName != ClassName) return false;
            if (Value != null && Uia.Value(e) != Value) return false;
            return true;
        }
    }

    public static List<(AutomationElement e, List<int> path)> Find(AutomationElement root, Query q, int limit, int maxDepth = 40)
    {
        var found = new List<(AutomationElement, List<int>)>();
        var queue = new Queue<(AutomationElement e, List<int> path)>();
        queue.Enqueue((root, new List<int>()));
        int visited = 0;
        while (queue.Count > 0 && found.Count < limit && visited < 20000)
        {
            Control.CheckLocked();
            var (e, path) = queue.Dequeue();
            visited++;
            try { if (q.Match(e)) found.Add((e, path)); } catch (ElementNotAvailableException) { continue; }
            if (path.Count >= maxDepth) continue;
            int i = 0;
            foreach (var c in Children(e)) { queue.Enqueue((c, path.Append(i).ToList())); i++; }
        }
        return found;
    }

    /// The element named by path or query (first match).
    public static (AutomationElement e, List<int> path) Resolve(AutomationElement root, Args a)
    {
        if (a.Ints("path") is { } path) return (At(root, path), path);
        var q = a.Object("query") ?? throw new ToolError("give path (from ax_tree / ax_find) or query");
        var hits = Find(root, Query.From(q), 1);
        return hits.Count > 0 ? hits[0] : throw new ToolError("no element matches the query");
    }

    public static string Press(AutomationElement e)
    {
        if (e.TryGetCurrentPattern(InvokePattern.Pattern, out var i)) { ((InvokePattern)i).Invoke(); return "invoke"; }
        if (e.TryGetCurrentPattern(TogglePattern.Pattern, out var t)) { ((TogglePattern)t).Toggle(); return "toggle"; }
        if (e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var s)) { ((SelectionItemPattern)s).Select(); return "select"; }
        if (e.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var x))
        {
            var p = (ExpandCollapsePattern)x;
            if (p.Current.ExpandCollapseState == ExpandCollapseState.Expanded) p.Collapse(); else p.Expand();
            return "expandCollapse";
        }
        throw new ToolError($"{Role(e)} '{e.Current.Name}' has no press action (Invoke, Toggle, SelectionItem, ExpandCollapse): click its frame instead");
    }

    public static string SetValue(AutomationElement e, string value)
    {
        if (e.TryGetCurrentPattern(ValuePattern.Pattern, out var v) && !((ValuePattern)v).Current.IsReadOnly) { ((ValuePattern)v).SetValue(value); return "value"; }
        if (e.TryGetCurrentPattern(RangeValuePattern.Pattern, out var r) && double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d))
        { ((RangeValuePattern)r).SetValue(d); return "range"; }
        if (e.TryGetCurrentPattern(TogglePattern.Pattern, out var t))
        {
            var want = value.ToLowerInvariant() is "true" or "1" or "on" or "yes" ? ToggleState.On : ToggleState.Off;
            var p = (TogglePattern)t;
            for (int k = 0; k < 3 && p.Current.ToggleState != want; k++) p.Toggle();
            return "toggle";
        }
        throw new ToolError($"{Role(e)} '{e.Current.Name}' has no settable value");
    }
}
