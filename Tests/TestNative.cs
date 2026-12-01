// Win32 helpers for the test scripts in this folder, compiled at run time with Add-Type (pwsh 7).
// Not part of the app.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

public static class TestNative
{
    const uint CREATE_SUSPENDED = 0x00000004, CREATE_NO_WINDOW = 0x08000000;
    const uint PROCESS_TERMINATE = 0x0001, PROCESS_VM_READ = 0x0010, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    const uint SYNCHRONIZE = 0x00100000;
    const uint WAIT_OBJECT_0 = 0, WAIT_TIMEOUT = 0x102;
    const int STATUS_INFO_LENGTH_MISMATCH = unchecked((int)0xC0000004);

    [StructLayout(LayoutKind.Sequential)]
    struct STARTUPINFOW
    {
        public int cb;
        public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessW(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags,
        IntPtr env, string cwd, ref STARTUPINFOW si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetProcessTimes(IntPtr h, out long c, out long e, out long k, out long u);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool QueryProcessCycleTime(IntPtr h, out ulong cycles);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadProcessMemory(IntPtr h, IntPtr a, byte[] b, IntPtr size, out IntPtr read);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateProcess(IntPtr h, uint code);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint ResumeThread(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeProcess(IntPtr h, out uint code);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObjectW(IntPtr sa, string name);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool QueryInformationJobObject(IntPtr job, int cls, byte[] info, int length, out int returned);
    [DllImport("ntdll.dll")] static extern int NtSuspendProcess(IntPtr h);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr h, int cls, byte[] b, int length, out int returned);
    [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int cls, IntPtr b, int length, out int returned);

    // ---------------------------------------------------------------------------------------------------------

    public class Started { public int Pid; public long Created; public IntPtr Process; public IntPtr Thread; }

    /// <summary>
    /// Starts a test process: no inherited handles, no window, and %SystemRoot%\Temp as its current directory.
    /// A frozen child keeps every handle it inherited and its folder in use, so it must hold nothing of ours.
    /// The caller owns the returned handles (see <see cref="Close"/>).
    /// </summary>
    public static Started Start(string application, string commandLine, bool suspended)
    {
        var si = new STARTUPINFOW { cb = Marshal.SizeOf(typeof(STARTUPINFOW)) };
        PROCESS_INFORMATION pi;
        string cwd = Path.Combine(Environment.GetEnvironmentVariable("SystemRoot"), "Temp");
        uint flags = CREATE_NO_WINDOW | (suspended ? CREATE_SUSPENDED : 0);
        if (!CreateProcessW(application, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false, flags,
                IntPtr.Zero, cwd, ref si, out pi))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessW " + application);
        long c, e, k, u;
        GetProcessTimes(pi.hProcess, out c, out e, out k, out u);
        return new Started { Pid = pi.dwProcessId, Created = c, Process = pi.hProcess, Thread = pi.hThread };
    }

    public static void Close(Started s)
    {
        if (s.Thread != IntPtr.Zero) { CloseHandle(s.Thread); s.Thread = IntPtr.Zero; }
        if (s.Process != IntPtr.Zero) { CloseHandle(s.Process); s.Process = IntPtr.Zero; }
    }

    public static bool WaitExit(Started s, int milliseconds) { return WaitForSingleObject(s.Process, (uint)milliseconds) == WAIT_OBJECT_0; }

    public static void SuspendProcess(IntPtr process)
    {
        int status = NtSuspendProcess(process);
        if (status < 0) throw new InvalidOperationException("NtSuspendProcess failed: 0x" + status.ToString("X8"));
    }

    // ---------------------------------------------------------------------------------------------------------

    /// <summary>What the report needs about one process, read through one handle.</summary>
    public class Facts
    {
        public int Pid; public bool Open; public string Error = "";
        public long Created; public long CpuTime100ns; public ulong CycleTime;
        public long PebAddress; public long Ldr; public long ProcessParameters; public int ParentPid;
    }

    public static Facts Read(int pid)
    {
        var f = new Facts { Pid = pid };
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ, false, pid);
        if (h == IntPtr.Zero) { f.Error = "OpenProcess error " + Marshal.GetLastWin32Error(); return f; }
        try
        {
            f.Open = true;
            long c, e, k, u;
            if (GetProcessTimes(h, out c, out e, out k, out u)) { f.Created = c; f.CpuTime100ns = k + u; }
            ulong cycles;
            if (QueryProcessCycleTime(h, out cycles)) f.CycleTime = cycles;
            var basic = new byte[48];
            int returned;
            int status = NtQueryInformationProcess(h, 0, basic, basic.Length, out returned);
            if (status < 0) { f.Error = "NtQueryInformationProcess 0x" + status.ToString("X8"); return f; }
            f.PebAddress = BitConverter.ToInt64(basic, 0x08);
            f.ParentPid = (int)BitConverter.ToInt64(basic, 0x28);
            var peb = new byte[16];
            IntPtr read;
            if (f.PebAddress == 0 || !ReadProcessMemory(h, new IntPtr(f.PebAddress + 0x18), peb, new IntPtr(16), out read))
            { f.Error = "PEB unreadable, error " + Marshal.GetLastWin32Error(); return f; }
            f.Ldr = BitConverter.ToInt64(peb, 0);
            f.ProcessParameters = BitConverter.ToInt64(peb, 8);
        }
        finally { CloseHandle(h); }
        return f;
    }

    /// <summary>True while the process with this pid and creation time is still running.</summary>
    public static bool IsAlive(int pid, long created)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            long c, e, k, u;
            return GetProcessTimes(h, out c, out e, out k, out u) && c == created && WaitForSingleObject(h, 0) == WAIT_TIMEOUT;
        }
        finally { CloseHandle(h); }
    }

    /// <summary>Ends a test process, but only if the pid still belongs to the process with this creation time.
    /// Returns true when that process is gone afterwards.</summary>
    public static bool Kill(int pid, long created)
    {
        IntPtr h = OpenProcess(PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, false, pid);
        if (h == IntPtr.Zero) return true; // gone
        try
        {
            long c, e, k, u;
            if (!GetProcessTimes(h, out c, out e, out k, out u) || c != created) return true; // the pid was reused
            if (WaitForSingleObject(h, 0) == WAIT_OBJECT_0) return true;                       // already exited
            TerminateProcess(h, 1);
            return WaitForSingleObject(h, 5000) == WAIT_OBJECT_0;
        }
        finally { CloseHandle(h); }
    }

    // ---------------------------------------------------------------------------------------------------------

    /// <summary>One process as NtQuerySystemInformation(SystemProcessInformation) shows it (same offsets as the app).</summary>
    public class Entry
    {
        public int Pid, ParentPid, Threads; public long Created, CpuTime100ns; public bool AllSuspended; public string Name;
        public string ThreadStates = "";
    }

    public static Dictionary<int, Entry> Snapshot()
    {
        int size = 4 << 20;
        while (true)
        {
            IntPtr b = Marshal.AllocHGlobal(size);
            try
            {
                int returned;
                int status = NtQuerySystemInformation(5, b, size, out returned);
                if (status == STATUS_INFO_LENGTH_MISMATCH) { size = returned + returned / 4; continue; }
                if (status < 0) throw new InvalidOperationException("NtQuerySystemInformation 0x" + status.ToString("X8"));
                var d = new Dictionary<int, Entry>();
                int off = 0;
                while (true)
                {
                    IntPtr p = IntPtr.Add(b, off);
                    var x = new Entry();
                    int next = Marshal.ReadInt32(p, 0);
                    x.Threads = Marshal.ReadInt32(p, 4);
                    x.Created = Marshal.ReadInt64(p, 0x20);
                    x.CpuTime100ns = Marshal.ReadInt64(p, 0x28) + Marshal.ReadInt64(p, 0x30);
                    int nameBytes = (ushort)Marshal.ReadInt16(p, 0x38);
                    IntPtr name = Marshal.ReadIntPtr(p, 0x40);
                    x.Name = name == IntPtr.Zero ? "?" : Marshal.PtrToStringUni(name, nameBytes / 2);
                    x.Pid = (int)Marshal.ReadInt64(p, 0x50);
                    x.ParentPid = (int)Marshal.ReadInt64(p, 0x58);
                    bool all = x.Threads > 0;
                    var states = new StringBuilder();
                    for (int t = 0; t < x.Threads; t++)
                    {
                        IntPtr tp = IntPtr.Add(p, 0x100 + t * 0x50);
                        int state = Marshal.ReadInt32(tp, 0x44), wait = Marshal.ReadInt32(tp, 0x48);
                        if (state != 5 || wait != 5) all = false;
                        if (t < 8) states.Append(state).Append('/').Append(wait).Append(' ');
                    }
                    x.AllSuspended = all;
                    x.ThreadStates = states.ToString().Trim();
                    d[x.Pid] = x;
                    if (next == 0) break;
                    off += next;
                }
                return d;
            }
            finally { Marshal.FreeHGlobal(b); }
        }
    }

    /// <summary>True when the parent named by the snapshot is in the snapshot and no newer than the child.</summary>
    public static bool ParentAlive(Dictionary<int, Entry> snapshot, int pid)
    {
        Entry child, parent;
        if (!snapshot.TryGetValue(pid, out child)) return false;
        return snapshot.TryGetValue(child.ParentPid, out parent) && parent.Created <= child.Created;
    }

    /// <summary>Processes whose parent is (pid, created): created by it, not by an earlier owner of the pid.</summary>
    public static List<Entry> ChildrenOf(Dictionary<int, Entry> snapshot, int pid, long created)
    {
        var list = new List<Entry>();
        foreach (var e in snapshot.Values)
            if (e.ParentPid == pid && e.Created >= created && e.Pid != pid) list.Add(e);
        return list;
    }

    // ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Runs a command in a new job and returns { exit code, the job's PeakProcessMemoryUsed }: the highest
    /// committed private memory the process reached, read after it has exited.
    /// </summary>
    public static long[] RunInJob(string application, string commandLine, int timeoutMs)
    {
        IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObjectW");
        try
        {
            Started s = Start(application, commandLine, true);
            try
            {
                if (!AssignProcessToJobObject(job, s.Process))
                {
                    int error = Marshal.GetLastWin32Error();
                    TerminateProcess(s.Process, 1);
                    throw new Win32Exception(error, "AssignProcessToJobObject");
                }
                ResumeThread(s.Thread);
                if (WaitForSingleObject(s.Process, (uint)timeoutMs) != WAIT_OBJECT_0)
                {
                    TerminateProcess(s.Process, 1);
                    throw new TimeoutException(application + " did not finish in " + timeoutMs + " ms");
                }
                uint code;
                GetExitCodeProcess(s.Process, out code);
                var info = new byte[144]; // JOBOBJECT_EXTENDED_LIMIT_INFORMATION (x64)
                int returned;
                if (!QueryInformationJobObject(job, 9, info, info.Length, out returned))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "QueryInformationJobObject");
                return new long[] { code, BitConverter.ToInt64(info, 128) };
            }
            finally { Close(s); }
        }
        finally { CloseHandle(job); }
    }
}
