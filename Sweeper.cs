using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

/// <summary>What one sweep saw and did.</summary>
internal struct SweepStats
{
    public int Processes, Threads;
    public int Frozen;    // passed every check
    public int Killed;    // ended and confirmed gone
    public int LeftAlone; // matched the snapshot test, then failed a check through the handle (it ran, pid reused, ...)
    public int Errors;    // could not be checked or could not be ended
    public double WallMs;
    public ulong Cycles;  // CPU cycles the sweeping thread used
}

// One sweep: a single snapshot of every process and thread, parsed in place, then a careful look through a
// handle at the few processes the snapshot marks as candidates. The resident loop keeps one Sweeper for its
// whole life, so the snapshot buffer is reused and a failure on the same process is logged only once.
internal sealed unsafe class Sweeper : IDisposable
{
    // SYSTEM_PROCESS_INFORMATION (x64), as NtQuerySystemInformation(SystemProcessInformation) returns it.
    private const int ProcNextEntryOffset = 0x00;
    private const int ProcNumberOfThreads = 0x04;
    private const int ProcCreateTime = 0x20;
    private const int ProcUserTime = 0x28;
    private const int ProcKernelTime = 0x30;
    private const int ProcImageNameLength = 0x38; // UNICODE_STRING.Length, in bytes
    private const int ProcImageNameBuffer = 0x40;
    private const int ProcUniqueProcessId = 0x50;
    private const int ProcInheritedFromUniqueProcessId = 0x58;
    private const int ProcThreads = 0x100;        // the SYSTEM_THREAD_INFORMATION array follows the header

    // SYSTEM_THREAD_INFORMATION (x64).
    private const int ThreadSize = 0x50;
    private const int ThreadState = 0x44;
    private const int ThreadWaitReason = 0x48;
    private const int StateWaiting = 5;
    private const int WaitReasonSuspended = 5;

    // PROCESS_BASIC_INFORMATION (x64) and the x64 PEB.
    private const int BasicInfoSize = 0x30;
    private const int BasicInfoPebBaseAddress = 0x08;
    private const int PebLdr = 0x18;               // null until the loader has run in the process
    private const int PebProcessParameters = 0x20; // filled in by the creator, before the process ever runs

    private const uint CandidateAccess =
        Native.PROCESS_TERMINATE | Native.PROCESS_QUERY_LIMITED_INFORMATION | Native.PROCESS_VM_READ | Native.SYNCHRONIZE;
    private const int ERROR_INVALID_PARAMETER = 87; // OpenProcess on a pid that no longer exists
    private const uint KillExitCode = 1;
    private const uint KillWaitMs = 5000;

    private readonly bool _dryRun;
    private readonly Action<string>? _print; // one-shot mode: lines for the terminal
    private readonly bool _log;              // write kills and errors to the log file
    private readonly HashSet<(uint Pid, long Created)> _loggedFailures = new();
    private byte* _buffer;
    private int _bufferSize = 2 << 20;       // 2 MB to start; grows when the system has outgrown it
    private int[] _candidates = new int[16]; // byte offsets of candidate entries in the snapshot
    private char[]? _imageBuffer;

    public Sweeper(bool dryRun, Action<string>? print, bool log)
    {
        _dryRun = dryRun;
        _print = print;
        _log = log;
    }

    /// <summary>One sweep. Ends (or, in a dry run, lists) every frozen process at least <paramref name="minAge"/> old.
    /// Throws only when the snapshot itself fails; a problem with one process is reported and skipped.</summary>
    public SweepStats Sweep(TimeSpan minAge)
    {
        var stats = new SweepStats();
        long started = Stopwatch.GetTimestamp();
        ulong cyclesBefore = 0, cyclesAfter = 0;
        Native.QueryThreadCycleTime(Native.CurrentThread, &cyclesBefore);

        int used = TakeSnapshot();
        int count = FindCandidates(used, minAge.Ticks, ref stats);
        for (int i = 0; i < count; i++)
        {
            byte* entry = _buffer + _candidates[i];
            if (!ParentAlive(used, entry)) Examine(entry, ref stats);
        }

        Native.QueryThreadCycleTime(Native.CurrentThread, &cyclesAfter);
        stats.Cycles = cyclesAfter - cyclesBefore;
        stats.WallMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return stats;
    }

    // One NtQuerySystemInformation call into the reused buffer. Returns the number of bytes it filled.
    private int TakeSnapshot()
    {
        for (int attempt = 1; ; attempt++)
        {
            if (_buffer == null) _buffer = (byte*)NativeMemory.Alloc((nuint)_bufferSize);
            uint returned = 0;
            int status = Native.NtQuerySystemInformation(Native.SystemProcessInformation, _buffer, (uint)_bufferSize, &returned);
            if (status >= 0) return (int)returned;
            if (status != Native.STATUS_INFO_LENGTH_MISMATCH || attempt == 8)
                throw new InvalidOperationException($"NtQuerySystemInformation(SystemProcessInformation) failed with status 0x{status:X8}");

            // Too small: grow to the size the system asked for plus 25% for processes started in between.
            long grown = returned + (long)returned / 4;
            if (grown <= _bufferSize) grown = (long)_bufferSize * 2;
            if (grown > int.MaxValue) throw new InvalidOperationException("the process snapshot does not fit in 2 GB");
            NativeMemory.Free(_buffer);
            _buffer = null;
            _bufferSize = (int)grown;
        }
    }

    // First pass over the snapshot: every test that needs only the process's own entry. Cheapest tests first;
    // the thread walk runs only for the rare process that used no CPU time at all.
    private int FindCandidates(int used, long minAgeTicks, ref SweepStats stats)
    {
        long now = DateTime.UtcNow.ToFileTimeUtc();
        ulong self = (ulong)Environment.ProcessId;
        int count = 0, offset = 0;
        while (true)
        {
            byte* entry = _buffer + offset;
            uint threads = *(uint*)(entry + ProcNumberOfThreads);
            ulong pid = *(ulong*)(entry + ProcUniqueProcessId);
            stats.Processes++;
            stats.Threads += (int)threads;

            if (pid > 4 && pid != self && threads > 0
                && *(long*)(entry + ProcUserTime) + *(long*)(entry + ProcKernelTime) == 0
                && now - *(long*)(entry + ProcCreateTime) >= minAgeTicks
                && offset + ProcThreads + (long)threads * ThreadSize <= used
                && AllThreadsSuspended(entry, threads))
            {
                if (count == _candidates.Length) Array.Resize(ref _candidates, count * 2);
                _candidates[count++] = offset;
            }

            uint next = *(uint*)(entry + ProcNextEntryOffset);
            if (next == 0 || offset + (long)next >= used) return count;
            offset += (int)next;
        }
    }

    private static bool AllThreadsSuspended(byte* entry, uint threads)
    {
        byte* thread = entry + ProcThreads;
        for (uint i = 0; i < threads; i++, thread += ThreadSize)
        {
            if (*(int*)(thread + ThreadState) != StateWaiting || *(int*)(thread + ThreadWaitReason) != WaitReasonSuspended)
                return false;
        }
        return true;
    }

    // The parent is alive only if its pid is in the snapshot and that process is no newer than the child: a newer
    // process with the same pid is a stranger that reused the number after the real parent died.
    private bool ParentAlive(int used, byte* child)
    {
        ulong parentPid = *(ulong*)(child + ProcInheritedFromUniqueProcessId);
        long childCreated = *(long*)(child + ProcCreateTime);
        int offset = 0;
        while (true)
        {
            byte* entry = _buffer + offset;
            if (*(ulong*)(entry + ProcUniqueProcessId) == parentPid)
                return *(long*)(entry + ProcCreateTime) <= childCreated;
            uint next = *(uint*)(entry + ProcNextEntryOffset);
            if (next == 0 || offset + (long)next >= used) return false;
            offset += (int)next;
        }
    }

    // Second look, through one handle: still the same process, and never ran. Zero CPU time in the snapshot is not
    // proof of that, because CPU time is charged per clock tick; the PEB is: its Ldr stays null until the loader has
    // run in the process. Any check that fails or cannot be made leaves the process alone.
    private void Examine(byte* entry, ref SweepStats stats)
    {
        uint pid = (uint)*(ulong*)(entry + ProcUniqueProcessId);
        long created = *(long*)(entry + ProcCreateTime);
        uint parentPid = (uint)*(ulong*)(entry + ProcInheritedFromUniqueProcessId);

        nint process = Native.OpenProcess(CandidateAccess, 0, pid);
        if (process == 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == ERROR_INVALID_PARAMETER) stats.LeftAlone++; // gone since the snapshot
            else Fail(ref stats, entry, pid, created, $"cannot open it (error {error})");
            return;
        }
        try
        {
            long creation, exit, kernel, user;
            if (Native.GetProcessTimes(process, &creation, &exit, &kernel, &user) == 0)
            {
                Fail(ref stats, entry, pid, created, $"cannot read its times (error {Marshal.GetLastPInvokeError()})");
                return;
            }
            if (creation != created)
            {
                stats.LeftAlone++; // the pid now belongs to a newer process
                return;
            }

            byte* basic = stackalloc byte[BasicInfoSize];
            uint length;
            int status = Native.NtQueryInformationProcess(process, Native.ProcessBasicInformation, basic, BasicInfoSize, &length);
            if (status < 0)
            {
                Fail(ref stats, entry, pid, created, $"cannot query it (status 0x{status:X8})");
                return;
            }
            nint peb = *(nint*)(basic + BasicInfoPebBaseAddress);
            if (peb == 0)
            {
                stats.LeftAlone++; // no PEB: a minimal or pico process, never a CreateProcess child
                return;
            }

            // One read from Ldr through ProcessParameters.
            const int PebFieldCount = (PebProcessParameters - PebLdr) / 8 + 1;
            nint* pebFields = stackalloc nint[PebFieldCount];
            nuint read;
            if (Native.ReadProcessMemory(process, peb + PebLdr, pebFields, (nuint)(PebFieldCount * sizeof(nint)), &read) == 0
                || read != (nuint)(PebFieldCount * sizeof(nint)))
            {
                Fail(ref stats, entry, pid, created, $"cannot read its PEB (error {Marshal.GetLastPInvokeError()})");
                return;
            }
            if (pebFields[0] != 0 || pebFields[PebFieldCount - 1] == 0)
            {
                stats.LeftAlone++; // the loader has run, so it ran; or not a PEB that CreateProcess filled in
                return;
            }

            string? image = ImagePath(process);
            string? commandLine = CommandLine(process);
            if (image is null || commandLine is null)
            {
                Fail(ref stats, entry, pid, created, "cannot read its image path or command line");
                return;
            }

            string what = $"pid {pid} ({ImageName(entry)}), created {FormatTime(created)}, parent pid {parentPid} gone; " +
                          $"image {Clean(image)}; command line: {Clean(commandLine)}";
            stats.Frozen++;
            if (_dryRun)
            {
                _print?.Invoke("would kill " + what);
                return;
            }
            if (Native.TerminateProcess(process, KillExitCode) == 0)
            {
                Fail(ref stats, entry, pid, created, $"TerminateProcess failed (error {Marshal.GetLastPInvokeError()})");
                return;
            }
            if (Native.WaitForSingleObject(process, KillWaitMs) != Native.WAIT_OBJECT_0)
            {
                Fail(ref stats, entry, pid, created, $"still present {KillWaitMs / 1000} s after TerminateProcess");
                return;
            }
            stats.Killed++;
            _print?.Invoke("killed " + what);
            if (_log) Log.Write("killed " + what);
        }
        finally
        {
            Native.CloseHandle(process);
        }
    }

    private void Fail(ref SweepStats stats, byte* entry, uint pid, long created, string problem)
    {
        stats.Errors++;
        string line = $"error: pid {pid} ({ImageName(entry)}), created {FormatTime(created)}: {problem}";
        _print?.Invoke(line);
        if (_log && _loggedFailures.Add((pid, created))) Log.Write(line);
    }

    private static string ImageName(byte* entry)
    {
        int bytes = *(ushort*)(entry + ProcImageNameLength);
        char* text = *(char**)(entry + ProcImageNameBuffer);
        return text == null ? "?" : new string(text, 0, bytes / 2);
    }

    private string? ImagePath(nint process)
    {
        _imageBuffer ??= new char[1024];
        while (true)
        {
            uint size = (uint)_imageBuffer.Length;
            fixed (char* name = _imageBuffer)
            {
                if (Native.QueryFullProcessImageNameW(process, 0, name, &size) != 0) return new string(name, 0, (int)size);
            }
            if (Marshal.GetLastPInvokeError() != Native.ERROR_INSUFFICIENT_BUFFER || _imageBuffer.Length >= 32768) return null;
            _imageBuffer = new char[32768];
        }
    }

    // NtQueryInformationProcess(ProcessCommandLineInformation) returns a UNICODE_STRING followed by its text.
    private static string? CommandLine(nint process)
    {
        uint needed = 0;
        Native.NtQueryInformationProcess(process, Native.ProcessCommandLineInformation, null, 0, &needed);
        if (needed < 16 || needed > 1 << 20) return null;
        void* buffer = NativeMemory.Alloc(needed);
        try
        {
            if (Native.NtQueryInformationProcess(process, Native.ProcessCommandLineInformation, buffer, needed, &needed) < 0) return null;
            int bytes = *(ushort*)buffer;
            char* text = *(char**)((byte*)buffer + 8);
            return text == null ? "" : new string(text, 0, bytes / 2);
        }
        finally
        {
            NativeMemory.Free(buffer);
        }
    }

    public static string FormatTime(long fileTime) =>
        DateTime.FromFileTime(fileTime).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    // One event per log line, whatever a command line holds.
    private static string Clean(string text)
    {
        if (!text.AsSpan().ContainsAnyInRange('\0', '\x1f')) return text;
        char[] chars = text.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (chars[i] < ' ') chars[i] = ' ';
        return new string(chars);
    }

    public void Dispose()
    {
        if (_buffer != null)
        {
            NativeMemory.Free(_buffer);
            _buffer = null;
        }
    }
}
