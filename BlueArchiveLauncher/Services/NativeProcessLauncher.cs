using System.Collections;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace BlueArchiveLauncher.Services;

/// <summary>
/// Launches a child process at Medium Integrity (non-elevated) from an elevated launcher
/// by duplicating the desktop shell (explorer.exe) primary token via CreateProcessWithTokenW.
/// This prevents leaking elevated tokens or inheritable pipe/WebView2 handles into BlueArchive.exe.
/// </summary>
public static class NativeProcessLauncher
{
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_DUPLICATE = 0x0002;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
    private const uint TOKEN_ADJUST_DEFAULT = 0x0080;
    private const uint TOKEN_ADJUST_SESSIONID = 0x0100;
    private const uint MAXIMUM_ALLOWED = 0x02000000;

    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;

    private const uint LOGON_WITH_PROFILE = 0x00000001;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(
        IntPtr hExistingToken,
        uint dwDesiredAccess,
        IntPtr lpTokenAttributes,
        int impersonationLevel,
        int tokenType,
        out IntPtr phNewToken);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessWithTokenW(
        IntPtr hToken,
        uint dwLogonFlags,
        string? lpApplicationName,
        StringBuilder? lpCommandLine,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public static byte[] BuildUnicodeEnvironmentBlock(
        IDictionary<string, string?> overrides,
        IEnumerable<string> removeKeys)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string k && entry.Value is string v && !string.IsNullOrEmpty(k))
                merged[k] = v;
        }

        foreach (var rem in removeKeys)
            merged.Remove(rem);

        foreach (var kv in overrides)
        {
            if (kv.Value == null)
                merged.Remove(kv.Key);
            else
                merged[kv.Key] = kv.Value;
        }

        var sb = new StringBuilder();
        foreach (var kv in merged.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        }
        sb.Append('\0');
        return Encoding.Unicode.GetBytes(sb.ToString());
    }

    public static (Process? Process, bool DeElevated, string Detail) LaunchGameClean(
        string exePath,
        string arguments,
        string workingDirectory,
        IDictionary<string, string?> envOverrides,
        IEnumerable<string> removeEnvKeys)
    {
        var (proc, detail) = TryLaunchViaShellToken(exePath, arguments, workingDirectory, envOverrides, removeEnvKeys);
        if (proc != null)
            return (proc, true, detail);

        // Fallback: standard Process.Start if explorer shell token is unavailable
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = workingDirectory,
            Arguments = arguments,
            UseShellExecute = false
        };
        foreach (var rem in removeEnvKeys)
            psi.Environment.Remove(rem);
        foreach (var kv in envOverrides)
        {
            if (kv.Value == null)
                psi.Environment.Remove(kv.Key);
            else
                psi.Environment[kv.Key] = kv.Value;
        }

        var fallback = Process.Start(psi);
        return (fallback, false, $"De-elevated launch fallback ({detail})");
    }

    private static (Process? Process, string Detail) TryLaunchViaShellToken(
        string exePath,
        string arguments,
        string workingDirectory,
        IDictionary<string, string?> envOverrides,
        IEnumerable<string> removeEnvKeys)
    {
        var shellHwnd = GetShellWindow();
        if (shellHwnd == IntPtr.Zero)
            return (null, "GetShellWindow returned null");

        _ = GetWindowThreadProcessId(shellHwnd, out var shellPid);
        if (shellPid == 0)
            return (null, "GetWindowThreadProcessId returned 0");

        var shellProc = IntPtr.Zero;
        var shellToken = IntPtr.Zero;
        var primaryToken = IntPtr.Zero;
        var envPtr = IntPtr.Zero;
        var pi = new PROCESS_INFORMATION();

        try
        {
            shellProc = OpenProcess(PROCESS_QUERY_INFORMATION, false, shellPid);
            if (shellProc == IntPtr.Zero)
                shellProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, shellPid);
            if (shellProc == IntPtr.Zero)
                return (null, $"OpenProcess(explorer PID={shellPid}) failed Win32={Marshal.GetLastWin32Error()}");

            if (!OpenProcessToken(shellProc, TOKEN_DUPLICATE | TOKEN_QUERY, out shellToken))
                return (null, $"OpenProcessToken failed Win32={Marshal.GetLastWin32Error()}");

            const uint dupAccess = TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID;
            if (!DuplicateTokenEx(shellToken, dupAccess, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primaryToken))
            {
                if (!DuplicateTokenEx(shellToken, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primaryToken))
                    return (null, $"DuplicateTokenEx failed Win32={Marshal.GetLastWin32Error()}");
            }

            var envBytes = BuildUnicodeEnvironmentBlock(envOverrides, removeEnvKeys);
            envPtr = Marshal.AllocHGlobal(envBytes.Length);
            Marshal.Copy(envBytes, 0, envPtr, envBytes.Length);

            var si = new STARTUPINFOW
            {
                cb = Marshal.SizeOf<STARTUPINFOW>(),
                lpDesktop = @"winsta0\default"
            };
            var cmdLine = new StringBuilder($"\"{exePath}\" {arguments}");

            var ok = CreateProcessWithTokenW(
                primaryToken,
                LOGON_WITH_PROFILE,
                exePath,
                cmdLine,
                CREATE_UNICODE_ENVIRONMENT,
                envPtr,
                workingDirectory,
                ref si,
                out pi);

            if (!ok)
                return (null, $"CreateProcessWithTokenW failed Win32={Marshal.GetLastWin32Error()}");

            var managed = Process.GetProcessById(pi.dwProcessId);
            return (managed, $"CreateProcessWithTokenW OK (PID={pi.dwProcessId}, Medium Integrity via explorer PID={shellPid})");
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
        finally
        {
            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
            if (envPtr != IntPtr.Zero) Marshal.FreeHGlobal(envPtr);
            if (primaryToken != IntPtr.Zero) CloseHandle(primaryToken);
            if (shellToken != IntPtr.Zero) CloseHandle(shellToken);
            if (shellProc != IntPtr.Zero) CloseHandle(shellProc);
        }
    }
}
