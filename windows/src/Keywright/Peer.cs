// Which local process holds the client end of a TCP connection to our port, and which windowed
// app it runs in (its terminal or IDE).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Keywright.Core;

namespace Keywright;

static class PeerFinder
{
    static int Port(uint raw) => (int)(((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF));

    public static PeerProcess? Find(int clientPort, int serverPort)
    {
        int size = 0;
        Native.GetExtendedTcpTable(IntPtr.Zero, ref size, false, Native.AF_INET, Native.TCP_TABLE_OWNER_PID_ALL, 0);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            size += 4096;
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                var r = Native.GetExtendedTcpTable(buf, ref size, false, Native.AF_INET, Native.TCP_TABLE_OWNER_PID_ALL, 0);
                if (r == 122) continue;   // ERROR_INSUFFICIENT_BUFFER: the table grew
                if (r != 0) return null;
                int n = Marshal.ReadInt32(buf);
                int rowSize = Marshal.SizeOf<Native.MIB_TCPROW_OWNER_PID>();
                for (int i = 0; i < n; i++)
                {
                    var row = Marshal.PtrToStructure<Native.MIB_TCPROW_OWNER_PID>(buf + 4 + i * rowSize);
                    if (Port(row.localPort) == clientPort && Port(row.remotePort) == serverPort && (row.localAddr & 0xFF) == 127)
                    {
                        // A process Keywright can't open (another user's, or elevated) has no readable
                        // path: name it from the process list and tie any approval to that one process.
                        var path = Native.ProcessPath(row.owningPid);
                        if (path == null)
                        {
                            var exe = Snapshot().TryGetValue(row.owningPid, out var e) ? e.exe : "unknown";
                            return new PeerProcess(row.owningPid, $"{exe} (pid {row.owningPid}, path not readable)", HostApp(row.owningPid));
                        }
                        return new PeerProcess(row.owningPid, path, HostApp(row.owningPid));
                    }
                }
                return null;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        return null;
    }

    /// pid → (parent pid, exe name) for every process.
    public static Dictionary<int, (int parent, string exe)> Snapshot()
    {
        var d = new Dictionary<int, (int, string)>();
        var snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPPROCESS, 0);
        if (snap == (IntPtr)(-1)) return d;
        try
        {
            var e = new Native.PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<Native.PROCESSENTRY32W>() };
            if (Native.Process32FirstW(snap, ref e))
                do { d[e.th32ProcessID] = (e.th32ParentProcessID, e.szExeFile); } while (Native.Process32NextW(snap, ref e));
        }
        finally { Native.CloseHandle(snap); }
        return d;
    }

    static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "powershell.exe", "pwsh.exe", "bash.exe", "sh.exe", "zsh.exe", "node.exe", "conhost.exe",
        "OpenConsole.exe", "wsl.exe", "wslhost.exe", "python.exe", "py.exe", "explorer.exe", "svchost.exe", "services.exe",
    };

    /// The first ancestor that is a windowed app and not a shell, e.g. "Windows Terminal" or "Visual Studio Code".
    public static string? HostApp(int pid)
    {
        var all = Snapshot();
        var seen = new HashSet<int>();
        int cur = pid;
        for (int depth = 0; depth < 12 && all.TryGetValue(cur, out var info) && seen.Add(cur); depth++)
        {
            int parent = info.parent;
            if (parent <= 4 || !all.TryGetValue(parent, out var p)) break;
            if (!Shells.Contains(p.exe)) return Describe(parent, p.exe);
            cur = parent;
        }
        return null;
    }

    public static string Describe(int pid, string exe)
    {
        try
        {
            var path = Native.ProcessPath(pid);
            if (path != null)
            {
                var d = FileVersionInfo.GetVersionInfo(path).FileDescription;
                if (!string.IsNullOrWhiteSpace(d)) return d.Trim();
            }
        }
        catch { }
        return Path.GetFileNameWithoutExtension(exe);
    }
}
