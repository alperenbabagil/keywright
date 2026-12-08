// When Keywright locks itself: after a stretch with no tool calls, and at most a fixed time after
// the owner unlocked it, whichever comes first. Either limit can be off (0). Same as the Mac app.
namespace Keywright.Core;

public readonly record struct AutoLockLimits
{
    /// Minutes without a tool call before locking; 0 = never.
    public int IdleMinutes { get; }
    /// Hours after unlocking before locking, busy or not; 0 = never.
    public int MaxHours { get; }

    public AutoLockLimits(int idleMinutes, int maxHours) { IdleMinutes = Math.Max(0, idleMinutes); MaxHours = Math.Max(0, maxHours); }

    public static readonly AutoLockLimits Defaults = new(15, 4);
    public static readonly int[] IdleChoices = { 0, 5, 15, 30, 60, 120 };
    public static readonly int[] MaxChoices = { 0, 1, 2, 4, 8, 12 };

    /// Why to lock now, or null. A running call counts as activity; the hard limit applies regardless.
    public string? Reason(DateTime now, DateTime unlockedAt, DateTime lastActivity, bool busy)
    {
        if (MaxHours > 0 && (now - unlockedAt).TotalHours >= MaxHours) return $"unlocked for {MaxHours} h (the limit)";
        if (IdleMinutes > 0 && !busy && (now - lastActivity).TotalMinutes >= IdleMinutes) return $"no tool calls for {IdleMinutes} min";
        return null;
    }

    /// Seconds until the next automatic lock (ignoring future activity), or null when both are off.
    public double? Remaining(DateTime now, DateTime unlockedAt, DateTime lastActivity, bool busy)
    {
        var r = new List<double>();
        if (MaxHours > 0) r.Add(MaxHours * 3600.0 - (now - unlockedAt).TotalSeconds);
        if (IdleMinutes > 0 && !busy) r.Add(IdleMinutes * 60.0 - (now - lastActivity).TotalSeconds);
        return r.Count == 0 ? null : Math.Max(0, r.Min());
    }

    /// True when new keeps Keywright unlocked longer than old in some case: that needs the owner.
    public static bool Loosens(int old, int @new) => old != 0 && (@new == 0 || @new > old);
    public bool Loosens(AutoLockLimits to) => Loosens(IdleMinutes, to.IdleMinutes) || Loosens(MaxHours, to.MaxHours);

    public string Summary =>
        (IdleMinutes > 0 ? $"after {IdleMinutes} min idle" : "never when idle") + ", " +
        (MaxHours > 0 ? $"at most {MaxHours} h" : "no time cap");
}
