namespace Keywright.Core;

/// The process on the other end of a localhost connection. HostApp is the windowed app it runs
/// in (a terminal or IDE for a CLI agent), when one could be found among its ancestors.
public sealed record PeerProcess(int Pid, string Path, string? HostApp = null)
{
    public string Name => DisplayName(Path);
    public string Who => Name + (HostApp is { } h && !string.Equals(h, Name, StringComparison.OrdinalIgnoreCase) ? $" in {h}" : "");

    /// A readable program name: the file name without .exe. Tools that install versioned binaries
    /// (…\claude\versions\2.1.319.exe) get the nearest folder above that isn't a version, plus the
    /// version: "claude 2.1.319".
    public static string DisplayName(string path)
    {
        var parts = path.Split('\\', '/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return path;
        var last = parts[^1];
        if (last.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) last = last[..^4];
        if (last.Length == 0 || !char.IsDigit(last[0])) return last;
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "versions", "version", "bin", "libexec", "current" };
        foreach (var p in parts[..^1].Reverse())
            if (!skip.Contains(p) && p.Length > 0 && !char.IsDigit(p[0])) return $"{p} {last}";
        return last;
    }
}

/// Programs the owner approved (kept until quit or Forget) or refused (until the next lock).
/// Asks are serialized, so two sessions of one program show a single prompt.
public sealed class ProgramApprovals
{
    readonly HashSet<string> approved = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> refused = new(StringComparer.OrdinalIgnoreCase);
    readonly SemaphoreSlim one = new(1, 1);
    readonly object gate = new();
    /// Shows the prompt: true = approved, false = refused, null = no answer (locked meanwhile).
    readonly Func<PeerProcess, Task<bool?>> askOwner;

    public ProgramApprovals(Func<PeerProcess, Task<bool?>> askOwner) { this.askOwner = askOwner; }

    public static string Key(PeerProcess p) => p.Path + " in " + (p.HostApp ?? "?");

    public void LockReset() { lock (gate) refused.Clear(); }
    public void ForgetAll() { lock (gate) { approved.Clear(); refused.Clear(); } }

    bool? Decided(string key)
    {
        lock (gate)
        {
            if (approved.Contains(key)) return true;
            if (refused.Contains(key)) return false;
            return null;
        }
    }

    /// True = approved, false = refused, null = no answer (locked meanwhile or the prompt timed out):
    /// nothing is recorded, so the next call asks again.
    public async Task<bool?> AskAsync(PeerProcess? peer)
    {
        if (peer == null) return false;
        var key = Key(peer);
        if (Decided(key) is { } d) return d;
        await one.WaitAsync();
        try
        {
            if (Decided(key) is { } d2) return d2;
            var ok = await askOwner(peer);
            if (ok == null) return null;
            lock (gate) { if (ok.Value) approved.Add(key); else refused.Add(key); }
            return ok.Value;
        }
        finally { one.Release(); }
    }
}
