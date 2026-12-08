// Displays and screen capture. Coordinates are physical pixels on the virtual desktop (origin at
// the top-left of the primary display, y down); Keywright is per-monitor DPI aware, so they are
// the same numbers click, list_windows and ax_tree use.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Keywright.Core;
using WinScreen = System.Windows.Forms.Screen;

namespace Keywright;

static class Displays
{
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr hmon, int type, out uint x, out uint y);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(Native.POINT p, uint flags);

    static double Scale(Rectangle b)
    {
        var mon = MonitorFromPoint(new Native.POINT { X = b.X + b.Width / 2, Y = b.Y + b.Height / 2 }, 2);
        return GetDpiForMonitor(mon, 0, out var dx, out _) == 0 ? dx / 96.0 : 1.0;
    }

    public static List<Dictionary<string, object?>> All()
    {
        var screens = WinScreen.AllScreens;
        return screens.Select((s, i) => new Dictionary<string, object?>
        {
            ["id"] = i,
            ["name"] = s.DeviceName,
            ["bounds"] = Rect(s.Bounds),
            ["workArea"] = Rect(s.WorkingArea),
            ["scale"] = Scale(s.Bounds),
            ["isMain"] = s.Primary,
            ["neighbours"] = Neighbours(s, screens),
        }).ToList();
    }

    static List<Dictionary<string, object?>> Neighbours(WinScreen s, WinScreen[] all)
    {
        var list = new List<Dictionary<string, object?>>();
        var b = s.Bounds;
        for (int j = 0; j < all.Length; j++)
        {
            var o = all[j].Bounds;
            if (o == b) continue;
            void Add(string edge, int from, int to) { if (to > from) list.Add(new() { ["edge"] = edge, ["display"] = j, ["from"] = from, ["to"] = to }); }
            if (o.Left == b.Right) Add("right", Math.Max(b.Top, o.Top), Math.Min(b.Bottom, o.Bottom));
            if (o.Right == b.Left) Add("left", Math.Max(b.Top, o.Top), Math.Min(b.Bottom, o.Bottom));
            if (o.Top == b.Bottom) Add("bottom", Math.Max(b.Left, o.Left), Math.Min(b.Right, o.Right));
            if (o.Bottom == b.Top) Add("top", Math.Max(b.Left, o.Left), Math.Min(b.Right, o.Right));
        }
        return list;
    }

    public static Dictionary<string, object?> Rect(Rectangle r) => new() { ["x"] = r.X, ["y"] = r.Y, ["width"] = r.Width, ["height"] = r.Height };

    public static Rectangle Bounds(int? display)
    {
        var all = WinScreen.AllScreens;
        if (display == null) return WinScreen.PrimaryScreen!.Bounds;
        if (display < 0 || display >= all.Length) throw new ToolError($"no display {display}: there are {all.Length} (see displays)");
        return all[display.Value].Bounds;
    }

    public static int IndexAt(int x, int y)
    {
        var all = WinScreen.AllScreens;
        for (int i = 0; i < all.Length; i++) if (all[i].Bounds.Contains(x, y)) return i;
        return -1;
    }

    public static Dictionary<string, object?> CursorJson()
    {
        var (x, y) = Driver.Cursor();
        return new() { ["x"] = x, ["y"] = y, ["display"] = IndexAt(x, y) };
    }
}

static class Capture
{
    public static Bitmap Grab(Rectangle r)
    {
        if (r.Width <= 0 || r.Height <= 0) throw new ToolError("empty rect");
        var bmp = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(r.Location, Point.Empty, r.Size, CopyPixelOperation.SourceCopy);
        return bmp;
    }

    /// A window's own pixels, even when covered (PrintWindow with full content).
    public static Bitmap GrabWindow(IntPtr hwnd, out Rectangle bounds)
    {
        if (!Native.IsWindow(hwnd)) throw new ToolError($"no window {hwnd} (see list_windows)");
        bounds = Wins.Bounds(hwnd);
        Native.GetWindowRect(hwnd, out var wr);
        var full = new Bitmap(Math.Max(1, wr.Right - wr.Left), Math.Max(1, wr.Bottom - wr.Top), PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(full))
        {
            var hdc = g.GetHdc();
            try { Native.PrintWindow(hwnd, hdc, Native.PW_RENDERFULLCONTENT); } finally { g.ReleaseHdc(hdc); }
        }
        // Trim the invisible resize borders so the image matches the visible frame.
        var crop = new Rectangle(bounds.X - wr.Left, bounds.Y - wr.Top, bounds.Width, bounds.Height);
        crop.Intersect(new Rectangle(0, 0, full.Width, full.Height));
        if (crop.Width <= 0 || crop.Height <= 0 || crop.Size == full.Size) return full;
        var cut = full.Clone(crop, full.PixelFormat);
        full.Dispose();
        return cut;
    }

    public static Bitmap Scaled(Bitmap src, double scale)
    {
        if (Math.Abs(scale - 1) < 0.001) return src;
        int w = Math.Max(1, (int)Math.Round(src.Width * scale)), h = Math.Max(1, (int)Math.Round(src.Height * scale));
        var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(src, 0, 0, w, h);
        src.Dispose();
        return dst;
    }

    public static (string base64, string path, long bytes) SavePng(Bitmap bmp, string prefix)
    {
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        var bytes = ms.ToArray();
        var path = Path.Combine(Paths.Captures, $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
        File.WriteAllBytes(path, bytes);
        Prune();
        return (Convert.ToBase64String(bytes), path, bytes.LongLength);
    }

    /// Keeps the captures folder from growing without end: the newest 200 files stay.
    static void Prune()
    {
        try
        {
            foreach (var f in new DirectoryInfo(Paths.Captures).GetFiles().OrderByDescending(f => f.CreationTimeUtc).Skip(200)) f.Delete();
        }
        catch { }
    }

    /// A small fingerprint of a region: 64×36 grayscale samples.
    public static byte[] Fingerprint(Rectangle r)
    {
        using var b = Grab(r);
        using var small = new Bitmap(64, 36);
        using (var g = Graphics.FromImage(small)) { g.InterpolationMode = InterpolationMode.Bilinear; g.DrawImage(b, 0, 0, 64, 36); }
        var fp = new byte[64 * 36];
        for (int y = 0; y < 36; y++)
            for (int x = 0; x < 64; x++)
            {
                var c = small.GetPixel(x, y);
                fp[y * 64 + x] = (byte)((c.R * 3 + c.G * 6 + c.B) / 10);
            }
        return fp;
    }

    public static double Difference(byte[] a, byte[] b)
    {
        int changed = 0;
        for (int i = 0; i < a.Length; i++) if (Math.Abs(a[i] - b[i]) > 8) changed++;
        return (double)changed / a.Length;
    }
}
