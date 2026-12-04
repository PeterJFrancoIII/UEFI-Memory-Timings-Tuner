using System.Buffers.Binary;
using UEFIMemoryTuner.Core;
using UEFIMemoryTuner.Core.Backends;

namespace UEFIMemoryTuner.Tests;

internal sealed class MockHardwareDetector : IHardwareDetector
{
    public HardwareIdentity Identity { get; set; } = SupportedLegionIdentity();
    public HardwareIdentity Detect() => Identity;

    public static HardwareIdentity SupportedLegionIdentity() => new(
        "90NC00JBUS", "LENOVO", "3717", "O4NKT1EA", "Intel Core i5-10400", "Intel B460",
        [
            new DimmInfo("ChannelA-DIMM0", "M378A1K43DB2-CVF", 8, 2933, 2666, 1200),
            new DimmInfo("ChannelB-DIMM0", "M378A1K43DB2-CVF", 8, 2933, 2666, 1200)
        ]);
}

internal sealed class MockHostEnvironment : IHostEnvironment
{
    public string? MachineUniqueIdHash { get; set; } = "MACHINE_A_SHA256_HEX_UNIQUE_ID";
    public string BootSessionId { get; set; } = "boot-001";
    public long? AvailablePhysicalMemoryMb { get; set; } = 6000;
    public string ProtectedAuthDirectory { get; }

    public MockHostEnvironment(string authDir)
    {
        ProtectedAuthDirectory = authDir;
        Directory.CreateDirectory(authDir);
    }

    public string? GetMachineUniqueIdHash() => MachineUniqueIdHash;
    public string GetBootSessionId() => BootSessionId;
    public long? GetAvailablePhysicalMemoryMb() => AvailablePhysicalMemoryMb;
    public string GetProtectedAuthDirectory() => ProtectedAuthDirectory;
}

internal sealed class MockPersistentBackend : IPersistentFirmwareBackend
{
    public bool IsWriteCompiledEnabled { get; set; } = true;
    public byte[] Buffer { get; set; } = CreateDefaultSaSetup();
    public uint Attributes { get; set; } = 0x7;
    public bool DenyWrites { get; set; }
    public bool CorruptReadbackAfterWrite { get; set; }
    public bool FailReadbackAfterWrite { get; set; }
    public int WriteCallCount { get; private set; }
    public Action? OnBeforeWrite { get; set; }

    public UefiVariableReadResult ReadVariable(string name, string guid, int maxBufferSize = 4096)
        => new(true, (byte[])Buffer.Clone(), Attributes, 0, null);

    public UefiVariableWriteResult WriteVariable(string name, string guid, byte[] data, uint attributes)
    {
        WriteCallCount++;
        OnBeforeWrite?.Invoke();
        if (!IsWriteCompiledEnabled) return new(false, 5, "COMPILED_WRITE_DISABLED_ALPHA");
        if (DenyWrites) return new(false, 5, "ERROR_ACCESS_DENIED (firmware rejected write)");
        Buffer = (byte[])data.Clone();
        if (CorruptReadbackAfterWrite) Buffer[0x010] ^= 0x01;
        return new(true, 0, null);
    }

    public UefiVariableReadResult ReadVariableWithPostWriteFault(string name, string guid)
        => FailReadbackAfterWrite
            ? new(false, Array.Empty<byte>(), 0, 5, "Simulated immediate readback I/O failure")
            : ReadVariable(name, guid);

    public static byte[] CreateDefaultSaSetup()
    {
        var b = new byte[540];
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0x003, 2), 1200);
        b[0x00E] = 10;   // 2666 MT/s
        b[0x010] = 19;   // tCL
        b[0x011] = 18;   // tCWL
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0x012, 2), 28);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0x014, 2), 43);
        b[0x016] = 19;   // tRCD/tRP
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0x017, 2), 10400);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0x019, 2), 467);
        b[0x01C] = 7; b[0x01D] = 4; b[0x01E] = 10; b[0x01F] = 20; b[0x021] = 10; b[0x022] = 4; b[0x023] = 2;
        b[0x024] = 19;   // firmware-populated tCLDefault mirror
        b[0x134] = 0;    // Default profile
        b[0x1D0] = 1;    // Exit On Failure (MRC)
        b[0x204] = 0;    // Realtime Memory Timing
        return b;
    }
}

internal sealed class FailReadbackWrapperBackend : IPersistentFirmwareBackend
{
    private readonly MockPersistentBackend _inner;
    private bool _wrote;
    public FailReadbackWrapperBackend(MockPersistentBackend inner) => _inner = inner;
    public bool IsWriteCompiledEnabled => _inner.IsWriteCompiledEnabled;

    public UefiVariableReadResult ReadVariable(string name, string guid, int maxBufferSize = 4096)
        => (_wrote && _inner.FailReadbackAfterWrite)
            ? new(false, Array.Empty<byte>(), 0, 5, "Simulated immediate readback failure after write")
            : _inner.ReadVariable(name, guid, maxBufferSize);

    public UefiVariableWriteResult WriteVariable(string name, string guid, byte[] data, uint attributes)
    {
        var r = _inner.WriteVariable(name, guid, data, attributes);
        if (r.Success) _wrote = true;
        return r;
    }
}

internal sealed class MockDiagnostics : IMemoryDiagnostics
{
    public IntegrityTestResult RunIntegrityTest(int maxSizeMb = 512, long? availablePhysicalMb = null) =>
        new(maxSizeMb, Math.Min(maxSizeMb, (int)((availablePhysicalMb ?? 6000) / 2)), 4, 0, 0.5, true, "Mock integrity pass.");

    public BenchmarkResult RunBenchmark(int warmups = 2, int repetitions = 7) =>
        new(warmups, repetitions, 32, 64, "Mock",
            [60.1, 60.2, 60.0], [24.1, 24.4, 24.5],
            new(60.1, 60.1, 60.0, 60.2, 0.2, 0.1),
            new(24.4, 24.33, 24.1, 24.5, 0.4, 0.21));
}
