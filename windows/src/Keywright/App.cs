// The tray app: lock state, unlock and approval prompts, auto-lock, the menu and the server.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Keywright.Core;
using WinFormsTimer = System.Windows.Forms.Timer;

namespace Keywright;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var single = new Mutex(true, @"Local\Keywright.Windows", out bool first);
        if (!first)
        {
            MessageBox.Show("Keywright is already running: look for its icon in the notification area (you may need to click ^ to see it).", "Keywright");
            return;
        }
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.ThreadException += (_, e) => Log.Write("UI error: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("fatal: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write("task error: " + e.Exception); e.SetObserved(); };
        var app = new App();
        app.Start();
        Application.Run(app);
        app.Shutdown();
    }
}

sealed class App : ApplicationContext
{
    public static App Shared { get; private set; } = null!;
    public static string Version { get; } = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0";
    public static string ServerAddress => $"http://127.0.0.1:{Settings.Port}/mcp";

    readonly HiddenWindow ui = new();
    readonly NotifyIcon tray = new();
    readonly WinFormsTimer timer = new() { Interval = 2000 };
    McpHttpHost? host;
    string token = "";
    bool unlocking;
    DateTime? unlockedAt;
    string? lockReason, serverError;
    readonly List<string> approvedClients = new();
    readonly ProgramApprovals approvals;
    Icon? iconUnlocked, iconLocked, iconPaused, iconBusy;

    public AutoLockLimits Limits { get; private set; }

    public App()
    {
        Shared = this;
        approvals = new ProgramApprovals(AskOwnerAsync);
    }

    // ---- UI thread helpers ----
    public static T OnUi<T>(Func<T> f) => Shared.ui.InvokeRequired ? (T)Shared.ui.Invoke(f) : f();
    static Task<T> OnUiAsync<T>(Func<Task<T>> f)
    {
        var tcs = new TaskCompletionSource<T>();
        Shared.ui.BeginInvoke(new Action(async () =>
        {
            try { tcs.SetResult(await f()); } catch (Exception e) { tcs.SetException(e); }
        }));
        return tcs.Task;
    }

    public void Start()
    {
        Settings.Load();
        Limits = Settings.StoredLimits();
        token = TokenStore.LoadOrCreate();
        _ = ui.Handle;   // create the window handle on this thread
        MakeIcons();
        tray.Icon = iconLocked;
        tray.Text = "Keywright";
        tray.Visible = true;
        tray.MouseUp += (_, e) => { if (e.Button == MouseButtons.Left) { if (Control.Locked) Unlock(); else ShowMenu(); } };
        tray.ContextMenuStrip = new ContextMenuStrip();
        // An empty ContextMenuStrip starts Opening with Cancel = true; the items are built here.
        tray.ContextMenuStrip.Opening += (_, e) => { BuildMenu(tray.ContextMenuStrip); e.Cancel = false; };
        Control.Changed += () => { try { ui.BeginInvoke(new Action(RefreshIcon)); } catch { } };
        ui.Hotkey += () => Control.SetPaused(!Control.Paused);
        if (!Native.RegisterHotKey(ui.Handle, 1, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_WIN | Native.MOD_NOREPEAT, 0x1B))
            Log.Write("pause hotkey Ctrl+Alt+Win+Esc is taken by another app");
        timer.Tick += (_, _) => CheckAutoLock();
        timer.Start();
        HumanInput.Shared.Start();
        Log.Write($"Keywright {Version} for Windows starting");
        StartServer();
        Unlock();
    }

    void StartServer()
    {
        var router = new McpRouter(new ToolHost(), TimeSpan.FromHours(6), locked: Control.Locked)
        {
            Approve = p => approvals.AskAsync(p),
        };
        var h = new McpHttpHost(router, Settings.Port, () => Volatile.Read(ref token), PeerFinder.Find)
        {
            OnRequest = (m, path, status) => { if (status >= 400) Log.Write($"http {m} {path} → {status}"); },
        };
        try
        {
            h.Start();
            host = h;
            serverError = null;
            Log.Write($"MCP server listening on {ServerAddress}");
        }
        catch (Exception e)
        {
            serverError = $"Could not listen on 127.0.0.1:{Settings.Port}: {e.Message}";
            Log.Write(serverError);
        }
    }

    public void Shutdown()
    {
        Lock();
        host?.Stop();
        tray.Visible = false;
        Log.Write("quit");
    }

    // ---- Lock ----

    public async void Unlock()
    {
        if (!Control.Locked || unlocking) return;
        unlocking = true;
        try
        {
            if (!await Auth.VerifyAsync(ui.Handle, $"unlock Keywright, which lets agents control this PC. It locks again {Limits.Summary}.")) { Log.Write("unlock refused"); return; }
            lockReason = null;
            unlockedAt = DateTime.UtcNow;
            Control.Touch();
            Control.SetLocked(false);
            if (host == null) StartServer();
            host?.SetLocked(false);
            Log.Write($"unlocked by the owner (auto-lock {Limits.Summary})");
            tray.ShowBalloonTip(2500, "Keywright unlocked", $"Agents you approve can control this PC. Locks {Limits.Summary}.", ToolTipIcon.Info);
        }
        finally { unlocking = false; RefreshIcon(); }
    }

    /// Refuses every call until the next unlock, stops a running one and forgets refusals.
    public void Lock(string? reason = null)
    {
        if (Control.Locked) return;
        Control.SetLocked(true);
        Driver.Shared.ReleaseAll();
        AudioRecording.DiscardAll("locked");
        FocusWatch.Shared.Stop();
        host?.SetLocked(true);
        approvals.LockReset();
        PromptWindow.CancelAll();
        unlockedAt = null;
        lockReason = reason;
        Log.Write("locked: tool calls refused" + (reason != null ? $" (auto-lock: {reason})" : ""));
        RefreshIcon();
    }

    void CheckAutoLock()
    {
        if (Control.Locked || unlockedAt is not DateTime at) { RefreshIcon(); return; }
        if (Limits.Reason(DateTime.UtcNow, at, Control.LastActivity, Control.Busy) is string why)
        {
            Lock(why);
            tray.ShowBalloonTip(3000, "Keywright locked", $"Locked itself: {why}.", ToolTipIcon.Info);
        }
        RefreshIcon();
    }

    string? LocksIn()
    {
        if (unlockedAt is not DateTime at) return null;
        var r = Limits.Remaining(DateTime.UtcNow, at, Control.LastActivity, Control.Busy);
        if (r == null) return null;
        var min = (int)Math.Ceiling(r.Value / 60);
        return min >= 60 ? $"locks in {min / 60} h {min % 60} min" : $"locks in {min} min";
    }

    // ---- Approval ----

    Task<bool?> AskOwnerAsync(PeerProcess peer) => OnUiAsync<bool?>(async () =>
    {
        if (Control.Locked) return null;
        Log.Write($"asking the owner to approve {peer.Who} (pid {peer.Pid}) {peer.Path}");
        var ok = await PromptWindow.AskAsync(
            $"Let {peer.Who} control this PC?",
            $"{peer.Who} wants to use Keywright to see the screen, click and type on this PC.\n\nProgram: {peer.Path}\n\nIf you allow it, it can do so now and in its later sessions, until you quit Keywright or choose Forget approved agents. Choose Allow and confirm with Windows Hello or your password.",
            $"let {peer.Who} control this PC through Keywright.",
            TimeSpan.FromMinutes(2));
        if (Control.Locked || ok == null) { Log.Write($"no answer for {peer.Who}"); return null; }
        if (ok.Value) { approvedClients.Add(peer.Who); Log.Write($"program approved: {peer.Who} (pid {peer.Pid}) {peer.Path}"); }
        else Log.Write($"program refused by the owner until the next lock: {peer.Who} (pid {peer.Pid}) {peer.Path}");
        return ok;
    });

    void ForgetApprovals()
    {
        approvedClients.Clear();
        approvals.ForgetAll();
        host?.Router.ForgetApprovals();
        Log.Write("approved agents forgotten");
    }

    // ---- Menu ----

    void ShowMenu()
    {
        // NotifyIcon only shows its context menu on right-click; this opens it on left-click too.
        var mi = typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic);
        mi?.Invoke(tray, null);
    }

    string ClaudeCommand => $"claude mcp add --transport http keywright {ServerAddress} --header \"Authorization: Bearer {token}\"";
    string JsonConfig => "{\n  \"mcpServers\": {\n    \"keywright\": {\n      \"type\": \"http\",\n      \"url\": \"" + ServerAddress + "\",\n      \"headers\": { \"Authorization\": \"Bearer " + token + "\" }\n    }\n  }\n}";

    void BuildMenu(ContextMenuStrip m)
    {
        m.Items.Clear();
        string state = Control.Locked ? "Locked: tool calls are refused" + (lockReason != null ? $" ({lockReason})" : "")
            : Control.Paused ? "Paused: tool calls fail with \"paused\""
            : (Control.Busy ? "Running a tool call…" : "Unlocked") + (LocksIn() is string li ? $" · {li}" : "");
        m.Items.Add(new ToolStripMenuItem($"Keywright {Version}") { Enabled = false });
        m.Items.Add(new ToolStripMenuItem(state) { Enabled = false });
        if (serverError != null) m.Items.Add(new ToolStripMenuItem(serverError) { Enabled = false });
        m.Items.Add(new ToolStripSeparator());
        if (Control.Locked) m.Items.Add("Unlock…", null, (_, _) => Unlock());
        else m.Items.Add("Lock now", null, (_, _) => Lock());
        m.Items.Add(new ToolStripMenuItem("Pause  (Ctrl+Alt+Win+Esc)", null, (_, _) => Control.SetPaused(!Control.Paused)) { Checked = Control.Paused });
        m.Items.Add(new ToolStripSeparator());

        var agents = new ToolStripMenuItem("Approved agents");
        if (approvedClients.Count == 0) agents.DropDownItems.Add(new ToolStripMenuItem("None yet") { Enabled = false });
        foreach (var c in approvedClients.Distinct()) agents.DropDownItems.Add(new ToolStripMenuItem(c) { Enabled = false });
        agents.DropDownItems.Add(new ToolStripSeparator());
        agents.DropDownItems.Add("Forget approved agents", null, (_, _) => ForgetApprovals());
        m.Items.Add(agents);

        var limits = new ToolStripMenuItem($"Auto-lock: {Limits.Summary}");
        var idle = new ToolStripMenuItem("When idle");
        foreach (var v in AutoLockLimits.IdleChoices)
            idle.DropDownItems.Add(new ToolStripMenuItem(v == 0 ? "Never" : $"After {v} min", null, (_, _) => SetLimits(new AutoLockLimits(v, Limits.MaxHours))) { Checked = Limits.IdleMinutes == v });
        var cap = new ToolStripMenuItem("At most");
        foreach (var v in AutoLockLimits.MaxChoices)
            cap.DropDownItems.Add(new ToolStripMenuItem(v == 0 ? "No limit" : $"{v} h after unlocking", null, (_, _) => SetLimits(new AutoLockLimits(Limits.IdleMinutes, v))) { Checked = Limits.MaxHours == v });
        limits.DropDownItems.Add(idle);
        limits.DropDownItems.Add(cap);
        m.Items.Add(limits);
        m.Items.Add(new ToolStripSeparator());

        m.Items.Add("Copy Claude Code command…", null, (_, _) => CopySecret(ClaudeCommand, "the Claude Code command"));
        m.Items.Add("Copy MCP JSON config…", null, (_, _) => CopySecret(JsonConfig, "the MCP config"));
        m.Items.Add("New token…", null, async (_, _) =>
        {
            if (!await Auth.VerifyAsync(ui.Handle, "make a new Keywright token. Agents set up with the old one stop working until you give them the new one.")) return;
            Volatile.Write(ref token, TokenStore.Regenerate());
            host?.DropConnections();
            Log.Write("token regenerated");
        });
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(new ToolStripMenuItem("Start at sign-in", null, (_, _) => Settings.LaunchAtLogin = !Settings.LaunchAtLogin) { Checked = Settings.LaunchAtLogin });
        m.Items.Add("Open log", null, (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Paths.LogFile) { UseShellExecute = true }));
        m.Items.Add("Quit Keywright", null, (_, _) => ExitThread());
    }

    async void CopySecret(string text, string what)
    {
        if (!await Auth.VerifyAsync(ui.Handle, $"copy {what}, which contains Keywright's token, to the clipboard.")) return;
        Clipboard.SetText(text);
        tray.ShowBalloonTip(2500, "Keywright", $"Copied {what}. Paste it where you set up your agent.", ToolTipIcon.Info);
        Log.Write($"copied {what}");
    }

    async void SetLimits(AutoLockLimits next)
    {
        if (Limits.Loosens(next) && !await Auth.VerifyAsync(ui.Handle, $"change auto-lock to {next.Summary}, which keeps Keywright unlocked longer.")) return;
        Limits = next;
        Settings.SaveLimits(next);
        Log.Write($"auto-lock set to {next.Summary}");
        CheckAutoLock();
    }

    // ---- Icon ----

    void MakeIcons()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("AppIcon.png")!;
        using var src = new Bitmap(s);
        int size = SystemInformation.SmallIconSize.Width * 2 > 32 ? 32 : 16;
        size = Math.Max(16, (int)Math.Round(16 * (ui.DeviceDpi / 96.0)));
        Bitmap Draw(Action<Graphics, int>? overlay, bool gray)
        {
            var b = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(b);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (gray)
            {
                var cm = new ColorMatrix(new[]
                {
                    new[] { .3f, .3f, .3f, 0, 0 }, new[] { .59f, .59f, .59f, 0, 0 }, new[] { .11f, .11f, .11f, 0, 0 },
                    new[] { 0, 0, 0, .55f, 0 }, new[] { 0, 0, 0, 0, 1f },
                });
                using var ia = new ImageAttributes();
                ia.SetColorMatrix(cm);
                g.DrawImage(src, new Rectangle(0, 0, size, size), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
            }
            else g.DrawImage(src, 0, 0, size, size);
            overlay?.Invoke(g, size);
            return b;
        }
        Icon ToIcon(Bitmap b) => Icon.FromHandle(b.GetHicon());
        iconUnlocked = ToIcon(Draw(null, false));
        iconLocked = ToIcon(Draw(null, true));
        iconPaused = ToIcon(Draw((g, n) =>
        {
            int bw = Math.Max(2, n / 6), h = n / 2, y = n - h - 1, x = n - 2 * bw - bw - 1;
            using var bg = new SolidBrush(Color.FromArgb(230, 20, 20, 20));
            g.FillRectangle(bg, x - 1, y - 1, bw * 3 + 2, h + 2);
            using var fg = new SolidBrush(Color.White);
            g.FillRectangle(fg, x, y, bw, h);
            g.FillRectangle(fg, x + 2 * bw, y, bw, h);
        }, false));
        iconBusy = ToIcon(Draw((g, n) =>
        {
            int d = Math.Max(5, n * 7 / 16);
            using var ring = new SolidBrush(Color.White);
            g.FillEllipse(ring, n - d - 1, n - d - 1, d + 1, d + 1);
            using var dot = new SolidBrush(Color.FromArgb(47, 158, 68));
            g.FillEllipse(dot, n - d, n - d, d - 1, d - 1);
        }, false));
    }

    void RefreshIcon()
    {
        var icon = Control.Locked ? iconLocked : Control.Paused ? iconPaused : Control.Busy ? iconBusy : iconUnlocked;
        if (tray.Icon != icon) tray.Icon = icon;
        var text = Control.Locked ? "Keywright: locked (click to unlock)" : Control.Paused ? "Keywright: paused" : "Keywright: unlocked" + (LocksIn() is string li ? $", {li}" : "");
        tray.Text = text.Length > 63 ? text[..63] : text;
    }
}

/// An invisible window: owns the prompts, receives the hotkey and runs UI-thread work.
sealed class HiddenWindow : Form
{
    public event Action? Hotkey;
    public HiddenWindow()
    {
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.None;
        Opacity = 0;
        Size = new Size(1, 1);
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-32000, -32000);
        Text = "Keywright";
    }
    protected override void SetVisibleCore(bool value) => base.SetVisibleCore(false);
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312 /* WM_HOTKEY */) Hotkey?.Invoke();
        base.WndProc(ref m);
    }
}
