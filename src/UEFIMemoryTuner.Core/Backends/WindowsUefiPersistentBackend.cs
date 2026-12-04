using System.Diagnostics;
using System.Runtime.InteropServices;

namespace UEFIMemoryTuner.Core.Backends;

/// <summary>
/// Standard authenticated Windows Win32 UEFI variable backend.
/// Uses GetFirmwareEnvironmentVariableExW / SetFirmwareEnvironmentVariableExW only.
/// Never circumvents firmware write locks or OS security boundaries.
/// </summary>
public sealed class WindowsUefiPersistentBackend : IPersistentFirmwareBackend
{
    /// <summary>
    /// Unconditionally disabled in public alpha builds (not togglable by CLI args,
    /// MCP parameters, or environment variables). Only enabled in dedicated internal
    /// qualification builds compiled with INTERNAL_QUALIFICATION_BUILD.
    /// </summary>
#if INTERNAL_QUALIFICATION_BUILD
    public bool IsWriteCompiledEnabled => true;
#else
    public bool IsWriteCompiledEnabled => false;
#endif

    public WindowsUefiPersistentBackend()
    {
    }

    public UefiVariableReadResult ReadVariable(string name, string guid, int maxBufferSize = 4096)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return new UefiVariableReadResult(false, Array.Empty<byte>(), 0, -1, "UEFI Win32 API is only available on Windows.");
        }

        if (!EnableSeSystemEnvironmentPrivilege())
        {
            var err = Marshal.GetLastWin32Error();
            return new UefiVariableReadResult(false, Array.Empty<byte>(), 0, err,
                "SeSystemEnvironmentPrivilege could not be enabled (run from an elevated administrator console for UEFI variable reads).");
        }

        var buffer = new byte[maxBufferSize];
        var len = GetFirmwareEnvironmentVariableExW(name, guid, buffer, (uint)buffer.Length, out var attrs);
        var win32Err = Marshal.GetLastWin32Error();
        if (len == 0)
        {
            return new UefiVariableReadResult(false, Array.Empty<byte>(), 0, win32Err,
                $"GetFirmwareEnvironmentVariableExW failed with Win32 error {win32Err}.");
        }

        var exact = new byte[len];
        Array.Copy(buffer, exact, len);
        return new UefiVariableReadResult(true, exact, attrs, 0, null);
    }

    public UefiVariableWriteResult WriteVariable(string name, string guid, byte[] data, uint attributes)
    {
        if (!IsWriteCompiledEnabled)
        {
            return new UefiVariableWriteResult(false, 5,
                "COMPILED_WRITE_DISABLED_ALPHA: This v0.1.0-alpha.2 release is read-only/dry-run until the compiled EXE write/rollback path is separately hardware-qualified.");
        }

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return new UefiVariableWriteResult(false, -1, "UEFI Win32 API is only available on Windows.");
        }

        if (!EnableSeSystemEnvironmentPrivilege())
        {
            var err = Marshal.GetLastWin32Error();
            return new UefiVariableWriteResult(false, err, "SeSystemEnvironmentPrivilege could not be enabled.");
        }

        var ok = SetFirmwareEnvironmentVariableExW(name, guid, data, (uint)data.Length, attributes);
        var win32Err = Marshal.GetLastWin32Error();
        if (!ok)
        {
            return new UefiVariableWriteResult(false, win32Err,
                $"SetFirmwareEnvironmentVariableExW rejected/failed with Win32 error {win32Err}. Halting without bypass or retry.");
        }

        return new UefiVariableWriteResult(true, 0, null);
    }

    private static bool EnableSeSystemEnvironmentPrivilege()
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x0028, out var hToken)) return false;
        try
        {
            if (!LookupPrivilegeValueW(null, "SeSystemEnvironmentPrivilege", out var luid)) return false;
            var tp = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Privileges = new LUID_AND_ATTRIBUTES { Luid = luid, Attributes = 0x00000002 }
            };
            return AdjustTokenPrivileges(hToken, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) && Marshal.GetLastWin32Error() == 0;
        }
        finally
        {
            CloseHandle(hToken);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID_AND_ATTRIBUTES
    {
        public LUID Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID_AND_ATTRIBUTES Privileges;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges, ref TOKEN_PRIVILEGES newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFirmwareEnvironmentVariableExW(string lpName, string lpGuid, byte[] pBuffer, uint nSize, out uint pdwAttributes);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetFirmwareEnvironmentVariableExW(string lpName, string lpGuid, byte[] pValue, uint nSize, uint dwAttributes);
}
