using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace UEFIMemoryTuner.Core.Backends;

public sealed class WindowsHardwareDetector : IHardwareDetector
{
    public HardwareIdentity Detect()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return new HardwareIdentity(
                "NON_WINDOWS_HOST",
                "Unknown",
                "Unknown",
                "Unknown",
                RuntimeInformation.OSDescription,
                "Unknown",
                Array.Empty<DimmInfo>());
        }

        const string ps = """
            $cs = Get-CimInstance Win32_ComputerSystem
            $bb = Get-CimInstance Win32_BaseBoard
            $bios = Get-CimInstance Win32_BIOS
            $cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
            $dimms = @(Get-CimInstance Win32_PhysicalMemory | ForEach-Object {
                @{
                    Slot = [string]$_.DeviceLocator
                    PartNumber = ([string]$_.PartNumber).Trim()
                    CapacityGb = [int][math]::Round($_.Capacity / 1GB)
                    RatedSpeedMt = [int]$_.Speed
                    ConfiguredSpeedMt = [int]$_.ConfiguredClockSpeed
                    ConfiguredVoltageMv = [int]$_.ConfiguredVoltage
                }
            })
            @{
                SystemModel = ([string]$cs.Model).Trim()
                BaseboardManufacturer = ([string]$bb.Manufacturer).Trim()
                BaseboardProduct = ([string]$bb.Product).Trim()
                BiosVersion = ([string]$bios.SMBIOSBIOSVersion).Trim()
                CpuName = ([string]$cpu.Name).Trim()
                ChipsetHint = "Intel B460/CometLake (SMBIOS)"
                Dimms = $dimms
            } | ConvertTo-Json -Depth 4 -Compress
            """;

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", ps },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch PowerShell CIM probe.");
        var stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(15000);

        if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return new HardwareIdentity("UNKNOWN", "Unknown", "Unknown", "Unknown", "Unknown", "Unknown", Array.Empty<DimmInfo>());
        }

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        var dimms = new List<DimmInfo>();
        if (root.TryGetProperty("Dimms", out var dimmsEl))
        {
            if (dimmsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in dimmsEl.EnumerateArray()) dimms.Add(ParseDimm(d));
            }
            else if (dimmsEl.ValueKind == JsonValueKind.Object)
            {
                dimms.Add(ParseDimm(dimmsEl));
            }
        }

        return new HardwareIdentity(
            GetStr(root, "SystemModel"),
            GetStr(root, "BaseboardManufacturer"),
            GetStr(root, "BaseboardProduct"),
            GetStr(root, "BiosVersion"),
            GetStr(root, "CpuName"),
            GetStr(root, "ChipsetHint"),
            dimms);
    }

    private static DimmInfo ParseDimm(JsonElement d) => new(
        GetStr(d, "Slot"),
        GetStr(d, "PartNumber"),
        d.TryGetProperty("CapacityGb", out var c) ? c.GetInt32() : 0,
        d.TryGetProperty("RatedSpeedMt", out var r) ? r.GetInt32() : 0,
        d.TryGetProperty("ConfiguredSpeedMt", out var cs) ? cs.GetInt32() : 0,
        d.TryGetProperty("ConfiguredVoltageMv", out var v) ? v.GetInt32() : 0);

    private static string GetStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) ? v.GetString() ?? "Unknown" : "Unknown";
}
