using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace UEFIMemoryTuner.Core.Backends;

public sealed class SystemHostEnvironment : IHostEnvironment
{
    private readonly string? _overrideAuthDir;

    public SystemHostEnvironment(string? overrideAuthDir = null)
    {
        _overrideAuthDir = overrideAuthDir;
    }

    public string? GetMachineUniqueIdHash()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return null;
        }

        string? machineGuid = null;
        try
        {
            using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            machineGuid = key?.GetValue("MachineGuid")?.ToString()?.Trim();
        }
        catch
        {
            machineGuid = null;
        }

        string? smbiosUuid = RunPowerShellSingleLine("(Get-CimInstance Win32_ComputerSystemProduct).UUID");
        if (string.IsNullOrWhiteSpace(machineGuid) || string.IsNullOrWhiteSpace(smbiosUuid))
        {
            return null;
        }

        // Hash immediately in memory so raw machine UUID/MachineGuid are never stored or exported.
        var combined = Encoding.UTF8.GetBytes($"{machineGuid}|{smbiosUuid}");
        return Convert.ToHexString(SHA256.HashData(combined));
    }

    public string GetBootSessionId()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var bootIso = RunPowerShellSingleLine("(Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime().ToString('o')");
            if (!string.IsNullOrWhiteSpace(bootIso)) return bootIso;
        }
        return $"boot-{DateTimeOffset.UtcNow.AddMilliseconds(-Environment.TickCount64):yyyyMMddHHmm}";
    }

    public long? GetAvailablePhysicalMemoryMb()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return null;
        }

        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem))
        {
            return (long)(mem.ullAvailPhys / (1024UL * 1024UL));
        }
        return null;
    }

    public string GetProtectedAuthDirectory()
    {
        var dir = _overrideAuthDir ?? Path.Combine(
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
                : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "UEFIMemoryTuner",
            "auth");

        Directory.CreateDirectory(dir);
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                var info = new DirectoryInfo(dir);
                var sec = info.GetAccessControl();
                sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                sec.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
                sec.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
                info.SetAccessControl(sec);
            }
            catch
            {
                // Non-admin read-only callers will fail closed when attempting to read/mint auth keys.
            }
        }
        return dir;
    }

    private static string? RunPowerShellSingleLine(string command)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", command },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var outText = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit(10000);
            return proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(outText) ? outText : null;
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
