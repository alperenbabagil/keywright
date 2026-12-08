// The approval prompt. Windows won't let a background app bring a dialog to the front, so
// Keywright first shows this always-on-top window; clicking Allow (a real click, which gives
// Keywright the foreground) then opens the Windows Hello / password check in front of everything.
using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Keywright;

sealed class PromptWindow : Form
{
    readonly TaskCompletionSource<bool?> result = new();
    readonly string verifyReason;
    readonly Timer timeout = new();
    bool verifying;

    PromptWindow(string heading, string body, string verifyReason, TimeSpan wait)
    {
        this.verifyReason = verifyReason;
        Text = "Keywright";
        TopMost = true;
        ShowInTaskbar = true;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 10f);
        Padding = new Padding(16);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        layout.Controls.Add(new Label { Text = heading, Font = new Font("Segoe UI Semibold", 12f), AutoSize = true, MaximumSize = new Size(460, 0), Margin = new Padding(0, 0, 0, 8) });
        layout.Controls.Add(new Label { Text = body, AutoSize = true, MaximumSize = new Size(460, 0), Margin = new Padding(0, 0, 0, 16) });
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0) };
        var refuse = new Button { Text = "Refuse", AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
        var allow = new Button { Text = "Allow…", AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
        buttons.Controls.Add(refuse);
        buttons.Controls.Add(allow);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        // No default (Enter) button and no accept on Space-by-focus surprises: an agent typing
        // into the active window must not answer this by accident.
        refuse.Click += (_, _) => Finish(false);
        allow.Click += async (_, _) =>
        {
            if (verifying) return;
            verifying = true;
            allow.Enabled = refuse.Enabled = false;
            bool ok = await Auth.VerifyAsync(Handle, verifyReason);
            Finish(ok);
        };
        FormClosing += (_, e) => { if (!result.Task.IsCompleted) result.TrySetResult(false); };
        timeout.Interval = (int)wait.TotalMilliseconds;
        timeout.Tick += (_, _) => { if (!verifying) Finish(null); };
    }

    void Finish(bool? v)
    {
        timeout.Stop();
        result.TrySetResult(v);
        Close();
    }

    /// Shows the window and waits: true = verified, false = refused or failed, null = no answer in time.
    public static Task<bool?> AskAsync(string heading, string body, string verifyReason, TimeSpan wait)
    {
        var w = new PromptWindow(heading, body, verifyReason, wait);
        w.Show();
        w.Activate();
        System.Media.SystemSounds.Exclamation.Play();
        w.timeout.Start();
        return w.result.Task;
    }

    /// Closes any open prompt with no answer (Keywright locked).
    public static void CancelAll()
    {
        foreach (var f in Application.OpenForms) if (f is PromptWindow p) p.BeginInvoke(new Action(() => p.Finish(null)));
    }
}
