using System.Diagnostics;
using System.Runtime.InteropServices;

namespace UEFIMemoryTuner.Core.Backends;

public sealed class SystemMemoryDiagnostics : IMemoryDiagnostics
{
    public const int MinIntegrityMb = 64;
    public const int MaxIntegrityMb = 2048;

    public IntegrityTestResult RunIntegrityTest(int maxSizeMb = 512, long? availablePhysicalMb = null)
    {
        var requested = maxSizeMb;
        var bounded = Math.Clamp(maxSizeMb, MinIntegrityMb, MaxIntegrityMb);
        if (availablePhysicalMb.HasValue)
        {
            var safeCap = (int)Math.Max(MinIntegrityMb, availablePhysicalMb.Value / 2);
            bounded = Math.Min(bounded, safeCap);
        }

        var sw = Stopwatch.StartNew();
        const int chunkMb = 64;
        var chunks = Math.Max(1, bounded / chunkMb);
        var perChunk = (long)chunkMb * 1024L * 1024L / 8L;
        var bufs = new ulong[chunks][];
        for (var c = 0; c < chunks; c++) bufs[c] = new ulong[perChunk];

        const ulong seed = 0x9E3779B97F4A7C15UL;
        long errors = 0;

        ulong x = seed;
        for (var c = 0; c < chunks; c++)
        {
            var b = bufs[c];
            for (long i = 0; i < perChunk; i++) { x ^= x >> 12; x ^= x << 25; x ^= x >> 27; b[i] = x * 0x2545F4914F6CDD1DUL; }
        }
        x = seed;
        for (var c = 0; c < chunks; c++)
        {
            var b = bufs[c];
            for (long i = 0; i < perChunk; i++)
            {
                x ^= x >> 12; x ^= x << 25; x ^= x >> 27;
                var exp = x * 0x2545F4914F6CDD1DUL;
                if (b[i] != exp) errors++;
                b[i] = ~exp;
            }
        }
        x = seed;
        for (var c = 0; c < chunks; c++)
        {
            var b = bufs[c];
            for (long i = 0; i < perChunk; i++)
            {
                x ^= x >> 12; x ^= x << 25; x ^= x >> 27;
                var exp = ~(x * 0x2545F4914F6CDD1DUL);
                if (b[i] != exp) errors++;
                b[i] = 0x5555555555555555UL ^ (ulong)(i + c * perChunk);
            }
        }
        for (var c = 0; c < chunks; c++)
        {
            var b = bufs[c];
            for (long i = 0; i < perChunk; i++)
            {
                var idx = (ulong)(i + c * perChunk);
                if (b[i] != (0x5555555555555555UL ^ idx)) errors++;
                b[i] = 0xAAAAAAAAAAAAAAAAUL ^ idx;
            }
        }
        for (var c = 0; c < chunks; c++)
        {
            var b = bufs[c];
            for (long i = 0; i < perChunk; i++)
            {
                var idx = (ulong)(i + c * perChunk);
                if (b[i] != (0xAAAAAAAAAAAAAAAAUL ^ idx)) errors++;
            }
        }

        sw.Stop();
        return new IntegrityTestResult(
            requested,
            chunks * chunkMb,
            4,
            errors,
            Math.Round(sw.Elapsed.TotalSeconds, 2),
            errors == 0,
            "Short user-mode integrity test covers allocated non-paged user buffers only (bounded <= 50% available RAM); does NOT prove long-term hardware stability.");
    }

    public BenchmarkResult RunBenchmark(int warmups = 2, int repetitions = 7)
    {
        var affinityNote = "Unpinned";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                var proc = Process.GetCurrentProcess();
                proc.ProcessorAffinity = (IntPtr)0x4;
                proc.PriorityClass = ProcessPriorityClass.High;
                affinityNote = "Pinned Core 2, High Priority";
            }
            catch
            {
                affinityNote = "Affinity/Priority unchanged (insufficient privilege)";
            }
        }

        const int latMb = 32;
        const int bwMb = 64;
        var n = (latMb * 1024 * 1024) / 4;
        var next = new int[n];
        for (var i = 0; i < n; i++) next[i] = i;
        var rng = new Random(42);
        for (var i = n - 1; i > 0; i--)
        {
            var j = rng.Next(i);
            (next[i], next[j]) = (next[j], next[i]);
        }

        var src = new byte[bwMb * 1024 * 1024];
        var dst = new byte[bwMb * 1024 * 1024];
        for (var i = 0; i < src.Length; i += 4096) src[i] = (byte)(i & 0xFF);

        const int steps = 20_000_000;
        var lats = new List<double>(repetitions);
        var bws = new List<double>(repetitions);
        var sink = 0;

        for (var r = 1 - warmups; r <= repetitions; r++)
        {
            var idx = 0;
            var sw = Stopwatch.StartNew();
            for (var s = 0; s < steps; s++) idx = next[idx];
            sw.Stop();
            sink ^= idx;
            var ns = (sw.Elapsed.TotalSeconds * 1e9) / steps;

            var sw2 = Stopwatch.StartNew();
            for (var k = 0; k < 8; k++) Buffer.BlockCopy(src, 0, dst, 0, src.Length);
            sw2.Stop();
            var gbps = (2.0 * 8.0 * src.Length / (1024.0 * 1024.0 * 1024.0)) / sw2.Elapsed.TotalSeconds;

            if (r > 0)
            {
                lats.Add(Math.Round(ns, 2));
                bws.Add(Math.Round(gbps, 2));
            }
        }

        _ = sink;
        return new BenchmarkResult(
            warmups,
            repetitions,
            latMb,
            bwMb,
            affinityNote,
            lats,
            bws,
            ComputeSummary(lats),
            ComputeSummary(bws));
    }

    public static BenchmarkSummary ComputeSummary(IReadOnlyList<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        var m = sorted.Length;
        var median = m % 2 == 1 ? sorted[m / 2] : (sorted[m / 2 - 1] + sorted[m / 2]) / 2.0;
        var mean = sorted.Average();
        var sd = m > 1 ? Math.Sqrt(sorted.Sum(v => (v - mean) * (v - mean)) / (m - 1)) : 0.0;
        var iqr = sorted[(3 * m) / 4] - sorted[m / 4];
        return new BenchmarkSummary(
            Math.Round(median, 2),
            Math.Round(mean, 2),
            Math.Round(sorted[0], 2),
            Math.Round(sorted[m - 1], 2),
            Math.Round(iqr, 2),
            Math.Round(sd, 2));
    }
}
