// Log, settings, token store and the shared lock/pause state.
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Keywright.Core;
using Microsoft.Win32;

namespace Keywright;

static class Paths
{
    public static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Keywright");
    public static readonly string Logs = Path.Combine(Data, "Logs");
    public static readonly string Captures = Path.Combine(Data, "Captures");
    public static readonly string Media = Path.Combine(Data, "Media");
    public static string LogFile => Path.Combine(Logs, "keywright.log");
    static Paths() { Directory.CreateDirectory(Logs); Directory.CreateDirectory(Captures); Directory.CreateDirectory(Media); }
}

static class Log
{
    static readonly object gate = new();
    public static void Write(string line)
    {
        lock (gate)
        {
            try
            {
                var f = Paths.LogFile;
                if (File.Exists(f) && new FileInfo(f).Length > 5 * 1024 * 1024) File.Move(f, f + ".1", overwrite: true);
                File.AppendAllText(f, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}{Environment.NewLine}");
            }
            catch { }
        }
    }
}

/// Settings that affect safety, read once at launch (HKCU\Software\Kuarasoft\Keywright). An agent
/// can write the registry, so a change made while Keywright runs does nothing until a restart,
/// and the auto-lock limits are only loosened from the tray menu with the owner's verification.
static class Settings
{
    const string KeyPath = @"Software\Kuarasoft\Keywright";
    public static int Port { get; private set; } = 47615;
    public static int HumanQuietMs { get; private set; }
    public static string[]? RefuseKeysTo { get; private set; }

    public static void Load()
    {
        using var k = Registry.CurrentUser.OpenSubKey(KeyPath);
        if (k == null) return;
        if (k.GetValue("port") is int p && p > 0 && p < 65536) Port = p;
        if (k.GetValue("humanQuietMs") is int q && q >= 0) HumanQuietMs = q;
        if (k.GetValue("refuseKeysTo") is string[] r) RefuseKeysTo = r;
    }

    public static AutoLockLimits StoredLimits()
    {
        using var k = Registry.CurrentUser.OpenSubKey(KeyPath);
        var d = AutoLockLimits.Defaults;
        return new AutoLockLimits(k?.GetValue("autoLockIdleMinutes") as int? ?? d.IdleMinutes, k?.GetValue("autoLockMaxHours") as int? ?? d.MaxHours);
    }

    public static void SaveLimits(AutoLockLimits l)
    {
        using var k = Registry.CurrentUser.CreateSubKey(KeyPath);
        k.SetValue("autoLockIdleMinutes", l.IdleMinutes, RegistryValueKind.DWord);
        k.SetValue("autoLockMaxHours", l.MaxHours, RegistryValueKind.DWord);
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public static bool LaunchAtLogin
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue("Keywright") is string; }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue("Keywright", $"\"{Environment.ProcessPath}\"");
            else k.DeleteValue("Keywright", false);
        }
    }
}

/// The bearer token, encrypted with DPAPI for this Windows user. Note: any program running as
/// this user can decrypt it too; the token keeps out other users, other machines and web pages,
/// while the lock and per-program approval keep out local programs.
static class TokenStore
{
    static string File_ => Path.Combine(Paths.Data, "token.bin");
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Keywright MCP token v1");

    public static string LoadOrCreate()
    {
        try
        {
            if (File.Exists(File_))
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(File_), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception e) { Log.Write("token unreadable, making a new one: " + e.Message); }
        return Regenerate();
    }

    public static string Regenerate()
    {
        var t = BearerToken.Generate();
        File.WriteAllBytes(File_, ProtectedData.Protect(Encoding.UTF8.GetBytes(t), Entropy, DataProtectionScope.CurrentUser));
        return t;
    }
}

sealed class LockedError : Exception { public LockedError() : base(CallRefusal.Locked) { } }

/// Lock, pause and activity state shared by the tools and the tray.
static class Control
{
    static volatile bool locked = true, paused;
    static CancellationTokenSource cts = new();
    static long lastActivityTicks = DateTime.UtcNow.Ticks;
    static int busy;
    public static event Action? Changed;

    public static bool Locked => locked;
    public static bool Paused => paused;
    public static bool Busy => Volatile.Read(ref busy) > 0;
    public static DateTime LastActivity => new(Interlocked.Read(ref lastActivityTicks), DateTimeKind.Utc);
    /// Cancelled the moment Keywright locks, so a running call stops at its next check.
    public static CancellationToken Token => cts.Token;

    public static void SetLocked(bool l)
    {
        if (l == locked) return;
        locked = l;
        if (l) cts.Cancel(); else { cts.Dispose(); cts = new CancellationTokenSource(); }
        Changed?.Invoke();
    }

    public static void SetPaused(bool p)
    {
        paused = p;
        Log.Write(p ? "paused" : "resumed");
        if (p) { AudioRecording.DiscardAll("paused"); Driver.Shared.ReleaseAll(); }
        Changed?.Invoke();
    }
    public static void Touch() => Interlocked.Exchange(ref lastActivityTicks, DateTime.UtcNow.Ticks);
    public static void Begin() { Interlocked.Increment(ref busy); Touch(); Changed?.Invoke(); }
    public static void End() { Interlocked.Decrement(ref busy); Touch(); Changed?.Invoke(); }

    public static void CheckLocked() { if (locked) throw new LockedError(); }
    public static void CheckPaused()
    {
        if (paused) throw new ToolError("Keywright is paused by the person at the PC (Ctrl+Alt+Win+Esc or the tray menu): nothing was posted. Ask them to resume, then retry.");
    }

    /// Sleeps in small steps, stopping at once on lock (or pause when checkPause).
    public static void Sleep(double ms, bool checkPause = true)
    {
        var end = DateTime.UtcNow.AddMilliseconds(Math.Max(0, ms));
        while (true)
        {
            CheckLocked();
            if (checkPause) CheckPaused();
            var left = (end - DateTime.UtcNow).TotalMilliseconds;
            if (left <= 0) return;
            Token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(Math.Min(left, 50)));
        }
    }
}
