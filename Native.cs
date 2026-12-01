using System.Runtime.InteropServices;

// P/Invokes. Every signature takes only integers and pointers, so no marshalling code is generated and
// a call allocates nothing.
internal static unsafe partial class Native
{
    // --- ntdll -------------------------------------------------------------------------------
    public const int SystemProcessInformation = 5;
    public const int ProcessBasicInformation = 0;
    public const int ProcessCommandLineInformation = 60;
    public const int STATUS_INFO_LENGTH_MISMATCH = unchecked((int)0xC0000004);

    [LibraryImport("ntdll.dll")]
    public static partial int NtQuerySystemInformation(int infoClass, void* buffer, uint length, uint* returnLength);

    [LibraryImport("ntdll.dll")]
    public static partial int NtQueryInformationProcess(nint process, int infoClass, void* buffer, uint length, uint* returnLength);

    // --- kernel32 ----------------------------------------------------------------------------
    public const uint PROCESS_TERMINATE = 0x0001;
    public const uint PROCESS_VM_READ = 0x0010;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint SYNCHRONIZE = 0x00100000;

    public const uint IDLE_PRIORITY_CLASS = 0x00000040;
    public const uint PROCESS_MODE_BACKGROUND_BEGIN = 0x00100000;

    public const uint WAIT_OBJECT_0 = 0;
    public const int ERROR_INSUFFICIENT_BUFFER = 122;

    public const uint ATTACH_PARENT_PROCESS = unchecked((uint)-1);
    public const int STD_OUTPUT_HANDLE = -11;
    public const uint FILE_TYPE_DISK = 1;
    public const uint FILE_TYPE_PIPE = 3;

    public const nint CurrentProcess = -1;
    public const nint CurrentThread = -2;

    [StructLayout(LayoutKind.Sequential)]
    public struct STARTUPINFOW
    {
        public uint cb;
        public nint lpReserved, lpDesktop, lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public nint lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION
    {
        public nint hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint OpenProcess(uint desiredAccess, int inheritHandle, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int GetProcessTimes(nint process, long* creationTime, long* exitTime, long* kernelTime, long* userTime);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int ReadProcessMemory(nint process, nint baseAddress, void* buffer, nuint size, nuint* bytesRead);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int QueryFullProcessImageNameW(nint process, uint flags, char* exeName, uint* size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int TerminateProcess(nint process, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int SetPriorityClass(nint process, uint priorityClass);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int QueryThreadCycleTime(nint thread, ulong* cycleTime);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int AttachConsole(uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint GetStdHandle(int stdHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint GetFileType(nint file);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int CreateProcessW(char* applicationName, char* commandLine, void* processAttributes,
        void* threadAttributes, int inheritHandles, uint creationFlags, void* environment, char* currentDirectory,
        STARTUPINFOW* startupInfo, PROCESS_INFORMATION* processInformation);

    // --- advapi32 ----------------------------------------------------------------------------
    public const nint HKEY_LOCAL_MACHINE = unchecked((int)0x80000002);
    public const uint RRF_RT_REG_DWORD = 0x00000010;

    [LibraryImport("advapi32.dll")]
    public static partial int RegGetValueW(nint key, char* subKey, char* valueName, uint flags, uint* type, void* data, uint* dataSize);

    // --- Helpers -----------------------------------------------------------------------------

    /// <summary>
    /// A WinExe starts without a console. When it runs a one-shot command from a terminal, attach to that
    /// terminal so the output shows there; when stdout is already a file or a pipe, keep writing to that.
    /// Must run before anything touches <see cref="Console"/>.
    /// </summary>
    public static void AttachParentConsoleUnlessRedirected()
    {
        nint stdout = GetStdHandle(STD_OUTPUT_HANDLE);
        uint type = stdout is 0 or -1 ? 0 : GetFileType(stdout);
        if (type is FILE_TYPE_DISK or FILE_TYPE_PIPE) return;
        AttachConsole(ATTACH_PARENT_PROCESS);
    }

    /// <summary>The processor's rated clock in MHz (the registry's ~MHz), or 0 if unknown.</summary>
    public static uint ProcessorMhz()
    {
        uint mhz = 0, size = sizeof(uint);
        fixed (char* subKey = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0")
        fixed (char* value = "~MHz")
        {
            return RegGetValueW(HKEY_LOCAL_MACHINE, subKey, value, RRF_RT_REG_DWORD, null, &mhz, &size) == 0 ? mhz : 0;
        }
    }

    /// <summary>Starts <paramref name="commandLine"/> with no inherited handles and the given folder as its current
    /// directory, and closes the handles it returns. Throws on failure.</summary>
    public static void StartDetached(string application, string commandLine, string currentDirectory)
    {
        char[] mutableCommandLine = (commandLine + '\0').ToCharArray(); // CreateProcessW may write to it
        var startup = new STARTUPINFOW { cb = (uint)sizeof(STARTUPINFOW) };
        PROCESS_INFORMATION info;
        fixed (char* app = application)
        fixed (char* cmd = mutableCommandLine)
        fixed (char* dir = currentDirectory)
        {
            if (CreateProcessW(app, cmd, null, null, 0, 0, null, dir, &startup, &info) == 0)
                throw new InvalidOperationException($"could not start {application} (error {Marshal.GetLastPInvokeError()})");
        }
        CloseHandle(info.hThread);
        CloseHandle(info.hProcess);
    }
}
