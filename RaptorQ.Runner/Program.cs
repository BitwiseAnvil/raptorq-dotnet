using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using RaptorQ;

try
{
    var options = RaptorQ.Runner.RunnerOptions.CreateDefaults();
    var engines = RaptorQ.Runner.RunnerEngine.CreateDefaults();

    if (!RaptorQ.Runner.PerfHarness.Execute(options, engines))
    {
        return 1;
    }

    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Runner failed: {ex.Message}");
    return 1;
}

namespace RaptorQ.Runner
{

    internal readonly record struct RunnerOptions(
        int PacketSize,
        int[] Sizes,
        int Runs,
        int Warmup,
        string CsvPath,
        bool PinThread,
        bool DisableSimd,
        bool GcNoRegion)
    {
        public static RunnerOptions CreateDefaults()
        {
            const int packetSize = 1280;
            int[] sizes =
            {
                64 * 1024,
                128 * 1024,
                256 * 1024,
                512 * 1024,
                1024 * 1024,
            };

            string artifactsDirectory = Path.Combine(AppContext.BaseDirectory, "artifacts");
            Directory.CreateDirectory(artifactsDirectory);

            string csvPath = Path.Combine(artifactsDirectory, $"runner-{DateTime.UtcNow:yyyyMMddHHmmss}.csv");

            return new RunnerOptions(
                packetSize,
                sizes,
                10,
                10,
                csvPath,
                true,
                false,
                true);
        }
    }

    internal readonly record struct RunnerEngine(string Version, IFountain Fountain, Action<bool> ConfigureSimd)
    {
        public static RunnerEngine[] CreateDefaults()
        {
            return
            [
                new RunnerEngine("V1", new RaptorQ_Version1(), static enabled => RaptorQ_Version1.SetSimdEnabled(enabled)),
                new RunnerEngine("V2", new RaptorQ_Version1(), static enabled => RaptorQ_Version1.SetSimdEnabled(enabled)),
                //new RunnerEngine("V2", new RaptorQ_Version2(), static enabled => RaptorQ_Version2.SetSimdEnabled(enabled)),
            ];
        }
    }

    internal static class PerfHarness
    {
        // NEW: include aggregate decode phases that match the requested semantics.
        private static readonly string[] PhaseOrder =
        {
            "Encode.Systematic",
            "Encode.Repair",
            "Decode.SourceOnlyTotal", // ingest K source + reconstruct (no solver)
            "Decode.RepairOnly",      // ingest repairs only (typically K′), includes solve inside Ingest

            // keep micro-phases for CSV/diagnostics (not used for the final matrix)
            "Decode.SystematicIngest",
            "Decode.RepairIngest",
            "Decode.Solve",
        };

        public static bool Execute(in RunnerOptions options, IReadOnlyList<RunnerEngine> engines)
        {
            if (options.Sizes.Length == 0)
            {
                Console.Error.WriteLine("No sizes were provided.");
                return false;
            }

            if (engines.Count == 0)
            {
                Console.Error.WriteLine("No engines were provided.");
                return false;
            }

            var layout = new FountainHeaderLayout(version: 1, includeObjectId: true, includeOtiId: true, includeSequence: true, fpiIsRfc32: true, otiInlineBytes: 8);
            int headerBytes = layout.FixedHeaderBytes;
            int symbolSize = options.PacketSize - headerBytes;
            if (symbolSize <= 0)
            {
                Console.Error.WriteLine($"Packet size {options.PacketSize} is too small for header ({headerBytes} bytes).");
                return false;
            }

            if (options.PinThread)
            {
                CpuAffinityHelper.TryPinCurrentThread();
            }

            CsvWriter? csvWriter = null;
            try
            {
                csvWriter = new CsvWriter(options.CsvPath);

                var scenarioSummaries = new List<ScenarioSummary>();
                uint objectIdSeed = 0x5A17B1D1u;
                foreach (RunnerEngine engine in engines)
                {
                    engine.ConfigureSimd(!options.DisableSimd);

                    foreach (int size in options.Sizes)
                    {
                        if (size <= 0)
                        {
                            Console.Error.WriteLine($"Skipping non-positive size {size}.");
                            continue;
                        }

                        uint objectId = unchecked(objectIdSeed++);
                        if (!RunScenario(engine.Version, engine.Fountain, layout, options, symbolSize, size, objectId, scenarioSummaries, csvWriter))
                        {
                            return false;
                        }
                    }
                }

                PrintMatrix(scenarioSummaries, options, symbolSize, engines);
                Console.WriteLine(FormattableString.Invariant($"CSV artifact : {options.CsvPath}"));
                return true;
            }
            finally
            {
                csvWriter?.Dispose();
            }
        }

        private static void PrintMatrix(IReadOnlyList<ScenarioSummary> summaries, in RunnerOptions options, int symbolSize, IReadOnlyList<RunnerEngine> engines)
        {
            if (summaries.Count == 0)
            {
                Console.WriteLine("No performance data collected.");
                return;
            }

            Console.WriteLine();
            Console.WriteLine(FormattableString.Invariant($"PacketSize: {options.PacketSize} bytes | SymbolSize: {symbolSize} bytes"));
            Console.WriteLine(FormattableString.Invariant($"Runs: {options.Runs} | Warmup: {options.Warmup}"));
            Console.WriteLine();

            int[] sizeColumns = summaries.Select(s => s.SizeKiB).Distinct().OrderBy(v => v).ToArray();
            string[] versionOrder = engines.Select(e => e.Version).ToArray();

            var summaryMap = new Dictionary<string, Dictionary<int, ScenarioSummary>>(StringComparer.Ordinal);
            foreach (ScenarioSummary summary in summaries)
            {
                if (!summaryMap.TryGetValue(summary.Version, out var perSize))
                {
                    perSize = new Dictionary<int, ScenarioSummary>();
                    summaryMap[summary.Version] = perSize;
                }

                perSize[summary.SizeKiB] = summary;
            }

            var rows = new (string Title, Func<ScenarioSummary, double> Selector)[]
            {
                ("Encode Source (Mbps)", s => s.EncodeSourceMbps),
                ("Decode Source (Mbps)", s => s.DecodeSourceMbps),
                ("Encode Repair (Mbps)", s => s.EncodeRepairMbps),
                ("Decode Repair (Mbps)", s => s.DecodeRepairMbps),
            };

            string[] headers = new string[sizeColumns.Length + 2];
            headers[0] = "Phase";
            headers[1] = "Version";
            for (int i = 0; i < sizeColumns.Length; i++)
            {
                headers[i + 2] = FormattableString.Invariant($"{sizeColumns[i]} KiB");
            }

            int[] widths = new int[headers.Length];
            for (int i = 0; i < headers.Length; i++)
            {
                widths[i] = headers[i].Length;
            }

            foreach (var row in rows)
            {
                widths[0] = Math.Max(widths[0], row.Title.Length);
                foreach (string version in versionOrder)
                {
                    widths[1] = Math.Max(widths[1], version.Length);
                    for (int i = 0; i < sizeColumns.Length; i++)
                    {
                        double value = GetPhaseValue(summaryMap, version, sizeColumns[i], row.Selector);
                        string cell = FormatResult(value);
                        widths[i + 2] = Math.Max(widths[i + 2], cell.Length);
                    }
                }
            }

            string headerLine = FormatCell(headers[0], widths[0], leftAlign: true) + " | " + FormatCell(headers[1], widths[1], leftAlign: true);
            for (int i = 0; i < sizeColumns.Length; i++)
            {
                headerLine += " | " + FormatCell(headers[i + 2], widths[i + 2], leftAlign: false);
            }

            Console.WriteLine(headerLine);
            string separator = new string('-', headerLine.Length);
            Console.WriteLine(separator);

            for (int r = 0; r < rows.Length; r++)
            {
                var row = rows[r];
                foreach (string version in versionOrder)
                {
                    string line = FormatCell(row.Title, widths[0], leftAlign: true) + " | " + FormatCell(version, widths[1], leftAlign: true);
                    for (int i = 0; i < sizeColumns.Length; i++)
                    {
                        double value = GetPhaseValue(summaryMap, version, sizeColumns[i], row.Selector);
                        string cell = FormatResult(value);
                        line += " | " + FormatCell(cell, widths[i + 2], leftAlign: false);
                    }

                    Console.WriteLine(line);
                }

                if (r < rows.Length - 1)
                {
                    Console.WriteLine(separator);
                }
            }

            Console.WriteLine();
        }

        private static double GetPhaseValue(Dictionary<string, Dictionary<int, ScenarioSummary>> map, string version, int sizeKiB, Func<ScenarioSummary, double> selector)
        {
            if (map.TryGetValue(version, out var perSize) && perSize.TryGetValue(sizeKiB, out var summary))
            {
                return selector(summary);
            }

            return 0;
        }

        private static string FormatCell(string text, int width, bool leftAlign)
        {
            if (text.Length >= width)
            {
                return text;
            }

            return leftAlign
                ? text + new string(' ', width - text.Length)
                : new string(' ', width - text.Length) + text;
        }

        private static string FormatResult(double value)
        {
            if (!double.IsFinite(value) || value <= 0)
            {
                return "--";
            }

            if (value >= 1000)
            {
                return value.ToString("F0", CultureInfo.InvariantCulture);
            }

            if (value >= 100)
            {
                return value.ToString("F1", CultureInfo.InvariantCulture);
            }

            return value.ToString("F2", CultureInfo.InvariantCulture);
        }

        private static bool RunScenario(
            string version,
            IFountain fountain,
            in FountainHeaderLayout layout,
            in RunnerOptions options,
            int symbolSize,
            int objectBytes,
            uint objectId,
            List<ScenarioSummary> summaries,
            CsvWriter? csv)

        {
            int sizeKiB = objectBytes / 1024;
            int sourceLength = objectBytes;
            int kSymbols = Math.Max(2, (sourceLength + symbolSize - 1) / symbolSize);

            // NEW: compute K′ for this K using the RFC 6330 table; use K′ repairs for repair-only scenarios
            RaptorQParameterSet psForK = new(kSymbols);
            int kPrime = psForK.KPrime;

            int repairCount = kPrime;
            int totalIterations = options.Warmup + options.Runs;

            var encoderOptions = new FountainOptions(
                maxObjectBytes: objectBytes,
                packetSize: options.PacketSize,
                headerLayout: layout,
                emitOtiInBand: true,
                otiRepeatCount: 1,
                deterministicSchedule: true,
                randomSeed: 0x1234UL,
                requireOtiOutOfBand: false);

            var decoderOptions = new FountainOptions(
                maxObjectBytes: objectBytes,
                packetSize: options.PacketSize,
                headerLayout: layout,
                emitOtiInBand: true,
                otiRepeatCount: 1,
                deterministicSchedule: true,
                randomSeed: 0x1234UL,
                requireOtiOutOfBand: false);


            byte[] srcBuffer = new byte[sourceLength];
            FillDeterministic(srcBuffer);

            var systematicPackets = new byte[(long)kSymbols * encoderOptions.PacketSize];
            var repairPackets = new byte[(long)repairCount * encoderOptions.PacketSize];

            long totalWorkingBytes = (long)srcBuffer.Length + systematicPackets.Length + repairPackets.Length + symbolSize;

            var phaseMap = new Dictionary<string, PhaseAccumulator>(PhaseOrder.Length, StringComparer.Ordinal)
            {
                ["Encode.Systematic"]        = new PhaseAccumulator("Encode.Systematic"),
                ["Encode.Repair"]            = new PhaseAccumulator("Encode.Repair"),
                ["Decode.SourceOnlyTotal"]   = new PhaseAccumulator("Decode.SourceOnlyTotal"),
                ["Decode.RepairOnly"]        = new PhaseAccumulator("Decode.RepairOnly"),
                ["Decode.SystematicIngest"]  = new PhaseAccumulator("Decode.SystematicIngest"),
                ["Decode.RepairIngest"]      = new PhaseAccumulator("Decode.RepairIngest"),
                ["Decode.Solve"]             = new PhaseAccumulator("Decode.Solve"),
            };

            Span<byte> systematicSpan = systematicPackets;
            Span<byte> repairSpan = repairPackets;

            for (int iteration = 0; iteration < totalIterations; iteration++)
            {
                bool isWarmup = iteration < options.Warmup;
                bool gcActive = false;
                try
                {
                    if (!isWarmup && options.GcNoRegion)
                    {
                        try
                        {
                            gcActive = GC.TryStartNoGCRegion(totalWorkingBytes);
                        }
                        catch (InvalidOperationException)
                        {
                            gcActive = false;
                        }
                        catch (ArgumentOutOfRangeException)
                        {
                            gcActive = false;
                        }
                    }

                    // --------- ENCODE ---------
                    IFountainEncoder encoder = fountain.RentEncoder(in encoderOptions);
                    FountainDescriptor descriptor;
                    try
                    {
                        descriptor = encoder.BeginObject(objectId, srcBuffer);

                        long encodeSysTicks = MeasureEncodePhase(encoder, systematicSpan, encoderOptions.PacketSize, kSymbols);
                        long encodeRepTicks = MeasureEncodePhase(encoder, repairSpan,     encoderOptions.PacketSize, repairCount);

                        if (!isWarmup)
                        {
                            phaseMap["Encode.Systematic"].AddSample(
                                kSymbols,
                                (long)kSymbols * symbolSize,
                                (long)kSymbols * encoderOptions.PacketSize,
                                encodeSysTicks);

                            phaseMap["Encode.Repair"].AddSample(
                                repairCount,
                                (long)repairCount * symbolSize,
                                (long)repairCount * encoderOptions.PacketSize,
                                encodeRepTicks);
                        }
                    }
                    finally
                    {
                        fountain.ReturnEncoder(encoder);
                    }

                    // --------- DECODE (Source-only): ingest K sources, then reconstruct directly ---------
                    {
                        IFountainDecoder decoder = fountain.RentDecoder(in decoderOptions);
                        try
                        {
                            decoder.BeginObject(objectId, descriptor);

                            int packetSize = encoderOptions.PacketSize;
                            int headerBytes = encoderOptions.HeaderLayout.FixedHeaderBytes;
                            Span<byte> sysPacketsSpan = systematicSpan[..(kSymbols * packetSize)];

                            // Ingest K source packets (no completion expected here)
                            long decodeSysTicks = MeasureDecodeIngest(decoder, sysPacketsSpan, packetSize, kSymbols, out _);

                            // Reconstruct object from source payloads only (no solver)
                            var reconstructed = new byte[objectBytes];
                            long reconStart = Stopwatch.GetTimestamp();
                            for (int i = 0; i < kSymbols; i++)
                            {
                                ReadOnlySpan<byte> payload = sysPacketsSpan.Slice(i * packetSize + headerBytes, symbolSize);
                                int dstOffset = i * symbolSize;
                                int copy = Math.Min(symbolSize, objectBytes - dstOffset);
                                if (copy <= 0) break;
                                payload[..copy].CopyTo(reconstructed.AsSpan(dstOffset, copy));
                            }
                            long reconEnd = Stopwatch.GetTimestamp();

                            if (!reconstructed.AsSpan().SequenceEqual(srcBuffer))
                            {
                                Console.Error.WriteLine(FormattableString.Invariant($"[{version}] Source-only reconstruction mismatch (size {sizeKiB} KiB)."));
                                return false;
                            }

                            if (!isWarmup)
                            {
                                // keep micro metric for ingest only
                                phaseMap["Decode.SystematicIngest"].AddSample(
                                    kSymbols,
                                    (long)kSymbols * symbolSize,
                                    (long)kSymbols * encoderOptions.PacketSize,
                                    decodeSysTicks);

                                // aggregate metric = ingest + reconstruction
                                long totalTicks = decodeSysTicks + (reconEnd - reconStart);
                                phaseMap["Decode.SourceOnlyTotal"].AddSample(
                                    kSymbols,
                                    (long)kSymbols * symbolSize,
                                    (long)kSymbols * encoderOptions.PacketSize,
                                    totalTicks);
                            }
                        }
                        finally
                        {
                            fountain.ReturnDecoder(decoder);
                        }
                    }

                    // --------- DECODE (Repair-only): ingest only repairs (typically K′), solve inside Ingest ---------
                    {
                        IFountainDecoder decoder = fountain.RentDecoder(in decoderOptions);
                        try
                        {
                            decoder.BeginObject(objectId, descriptor);

                            int packetSize = encoderOptions.PacketSize;
                            Span<byte> repPacketsSpan = repairSpan[..(repairCount * packetSize)];

                            int packetsUsed = 0;
                            long totalTicks = 0;
                            long startTicks = 0;

                            for (int i = 0; i < repairCount; i++)
                            {
                                ReadOnlySpan<byte> packet = repPacketsSpan.Slice(i * packetSize, packetSize);
                                long before = Stopwatch.GetTimestamp();
                                DecodeAccept accept = decoder.Ingest(packet, out _);
                                long after = Stopwatch.GetTimestamp();

                                if (i == 0)
                                {
                                    startTicks = before;
                                }

                                if (accept == DecodeAccept.Completed)
                                {
                                    packetsUsed = i + 1;
                                    totalTicks = after - startTicks;

                                    // Validate bytes
                                    ReadOnlySpan<byte> recovered = decoder.GetObjectSpan();
                                    if (!recovered.Slice(0, checked((int)descriptor.ObjectLength))
                                                 .SequenceEqual(srcBuffer.AsSpan(0, checked((int)descriptor.ObjectLength))))
                                    {
                                        Console.Error.WriteLine(FormattableString.Invariant($"[{version}] Repair-only decode bytes mismatch (size {sizeKiB} KiB)."));
                                        return false;
                                    }
                                    break;
                                }
                            }

                            if (packetsUsed == 0)
                            {
                                Console.Error.WriteLine(FormattableString.Invariant($"[{version}] Decoder did not complete (repairs only) for size {sizeKiB} KiB."));
                                return false;
                            }

                            if (!isWarmup)
                            {
                                // keep micro metric (note: includes the solve that occurs inside the final Ingest)
                                phaseMap["Decode.RepairIngest"].AddSample(
                                    packetsUsed,
                                    (long)packetsUsed * symbolSize,
                                    (long)packetsUsed * packetSize,
                                    totalTicks);

                                // aggregate metric for the table
                                phaseMap["Decode.RepairOnly"].AddSample(
                                    packetsUsed,
                                    (long)packetsUsed * symbolSize,
                                    (long)packetsUsed * packetSize,
                                    totalTicks);

                                // keep "Solve" micro phase for CSV parity (GetObjectSpan itself is trivial)
                                long solveStart = Stopwatch.GetTimestamp();
                                _ = decoder.GetObjectSpan();
                                long solveEnd = Stopwatch.GetTimestamp();
                                phaseMap["Decode.Solve"].AddSample(
                                    1,
                                    descriptor.ObjectLength,
                                    descriptor.ObjectLength,
                                    solveEnd - solveStart);
                            }
                        }
                        finally
                        {
                            fountain.ReturnDecoder(decoder);
                        }
                    }
                }
                finally
                {
                    if (gcActive)
                    {
                        try
                        {
                            GC.EndNoGCRegion();
                        }
                        catch (InvalidOperationException)
                        {
                            // Region ended early (GC triggered); ignore.
                        }
                    }
                }
            }

            var phaseResults = new Dictionary<string, ResultRow>(PhaseOrder.Length, StringComparer.Ordinal);
            foreach (string phase in PhaseOrder)
            {
                PhaseAccumulator accumulator = phaseMap[phase];
                ResultRow row = accumulator.BuildResult(version, sizeKiB, symbolSize);
                phaseResults[phase] = row;
                csv?.WriteRow(row);
            }

            double encodeSourceMbps = phaseResults["Encode.Systematic"].PayloadMbps;
            double encodeRepairMbps = phaseResults["Encode.Repair"].PayloadMbps;

            // NEW: decode summary metrics use the aggregate phases that match your definitions
            double decodeSourceMbps = phaseResults.TryGetValue("Decode.SourceOnlyTotal", out var srcTotal)
                ? srcTotal.PayloadMbps : 0;

            double decodeRepairMbps = phaseResults.TryGetValue("Decode.RepairOnly", out var repOnly)
                ? repOnly.PayloadMbps : 0;

            summaries.Add(new ScenarioSummary(version, sizeKiB, symbolSize, encodeSourceMbps, decodeSourceMbps, encodeRepairMbps, decodeRepairMbps));

            return true;
        }

        private static long MeasureEncodePhase(IFountainEncoder encoder, Span<byte> packetBuffer, int packetSize, int count)
        {
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < count; i++)
            {
                Span<byte> destination = packetBuffer.Slice(i * packetSize, packetSize);
                if (!encoder.TryWriteNextPacket(destination, out _))
                {
                    throw new InvalidOperationException("Encoder failed to emit packet.");
                }
            }

            long end = Stopwatch.GetTimestamp();
            return end - start;
        }

        private static long MeasureDecodeIngest(IFountainDecoder decoder, Span<byte> packets, int packetSize, int count, out int accepted)
        {
            long start = Stopwatch.GetTimestamp();
            accepted = 0;
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> packet = packets.Slice(i * packetSize, packetSize);
                DecodeAccept accept = decoder.Ingest(packet, out _);
                if (accept == DecodeAccept.Accepted || accept == DecodeAccept.Completed)
                {
                    accepted++;
                }
            }

            long end = Stopwatch.GetTimestamp();
            return end - start;
        }

        private static void FillDeterministic(Span<byte> buffer)
        {
            for (int i = 0; i < buffer.Length; i++)
            {
                buffer[i] = unchecked((byte)(i * 1315423911 + 0x5A));
            }
        }

        private sealed class CsvWriter : IDisposable
        {
            private readonly StreamWriter _writer;

            public CsvWriter(string path)
            {
                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                _writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
                {
                    AutoFlush = true
                };

                _writer.WriteLine("# RaptorQ Runner CSV");
                _writer.WriteLine(FormattableString.Invariant($"# Generated (UTC): {DateTime.UtcNow:O}"));
                _writer.WriteLine("Version,SizeKiB,SymbolSize,Phase,Packets,Bytes,Payload_Mbps,Packet_Mbps,Median_ns_per_packet");
            }

            public void WriteRow(in ResultRow row)
            {
                string line = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0},{1},{2},{3},{4:0.###},{5:0.###},{6:0.######},{7:0.######},{8:0.###}",
                    row.Version,
                    row.SizeKiB,
                    row.SymbolSize,
                    row.Phase,
                    row.Packets,
                    row.Bytes,
                    row.PayloadMbps,
                    row.PacketMbps,
                    row.NsPerPacket);
                _writer.WriteLine(line);
            }

            public void Dispose()
            {
                _writer.Dispose();
            }
        }

        private readonly record struct ResultRow(
            string Version,
            int SizeKiB,
            int SymbolSize,
            string Phase,
            double Packets,
            double Bytes,
            double PayloadMbps,
            double PacketMbps,
            double NsPerPacket);

        private readonly record struct ScenarioSummary(
            string Version,
            int SizeKiB,
            int SymbolSize,
            double EncodeSourceMbps,
            double DecodeSourceMbps,
            double EncodeRepairMbps,
            double DecodeRepairMbps);

        private sealed class PhaseAccumulator
        {
            private readonly List<double> _packets = new();
            private readonly List<double> _payloadBytes = new();
            private readonly List<double> _packetBytes = new();
            private readonly List<double> _payloadMbps = new();
            private readonly List<double> _packetMbps = new();
            private readonly List<double> _nsPerPacket = new();
            private readonly List<double> _elapsedSeconds = new();

            public PhaseAccumulator(string phase)
            {
                Phase = phase;
            }

            public string Phase { get; }

            public void AddSample(int packets, long payloadBytes, long packetBytes, long elapsedTicks)
            {
                if (elapsedTicks < 0)
                {
                    elapsedTicks = 0;
                }

                double elapsedSeconds = elapsedTicks / (double)Stopwatch.Frequency;
                if (elapsedSeconds <= 0)
                {
                    elapsedSeconds = 1.0 / Stopwatch.Frequency;
                }

                int originalPackets = packets;
                int safePackets = originalPackets <= 0 ? 1 : originalPackets;

                _packets.Add(originalPackets);
                _payloadBytes.Add(payloadBytes);
                _packetBytes.Add(packetBytes);
                _payloadMbps.Add(payloadBytes <= 0 ? 0 : (payloadBytes * 8.0) / elapsedSeconds / 1_000_000.0);
                _packetMbps.Add(packetBytes <= 0 ? 0 : (packetBytes * 8.0) / elapsedSeconds / 1_000_000.0);
                _nsPerPacket.Add((elapsedSeconds * 1_000_000_000.0) / safePackets);
                _elapsedSeconds.Add(elapsedSeconds);
            }

            public ResultRow BuildResult(string version, int sizeKiB, int symbolSize)
            {
                return new ResultRow(
                    version,
                    sizeKiB,
                    symbolSize,
                    Phase,
                    Median(_packets),
                    Median(_payloadBytes),
                    Median(_payloadMbps),
                    Median(_packetMbps),
                    Median(_nsPerPacket));
            }

            public double MedianElapsedSeconds => Median(_elapsedSeconds);

            private static double Median(List<double> values)
            {
                if (values.Count == 0)
                {
                    return 0;
                }

                double[] copy = values.ToArray();
                Array.Sort(copy);
                int mid = copy.Length / 2;
                if ((copy.Length & 1) == 1)
                {
                    return copy[mid];
                }

                return (copy[mid - 1] + copy[mid]) * 0.5;
            }
        }
    }

    internal static class CpuAffinityHelper
    {
        public static void TryPinCurrentThread()
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    IntPtr handle = GetCurrentThread();
                    UIntPtr mask = new UIntPtr(1);
                    SetThreadAffinityMask(handle, mask);
                    SetThreadPriority(handle, ThreadPriorityHighest);
                    ProcessPriorityClass priorityClass = ProcessPriorityClass.High;
                    SetPriorityClass(GetCurrentProcess(), priorityClass);
                }
                else if (OperatingSystem.IsLinux())
                {
                    Span<nuint> mask = stackalloc nuint[1];
                    mask[0] = 1;
                    sched_setaffinity(0, (nuint)Unsafe.SizeOf<nuint>(), ref mask[0]);
                }
                else
                {
                    Thread.CurrentThread.Priority = ThreadPriority.Highest;
                }
            }
            catch
            {
                // best effort; ignore failures
            }
        }

        private const int ThreadPriorityHighest = 2;

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentThread();

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern UIntPtr SetThreadAffinityMask(IntPtr hThread, UIntPtr dwThreadAffinityMask);

        [DllImport("kernel32.dll")]
        private static extern bool SetThreadPriority(IntPtr hThread, int nPriority);

        [DllImport("kernel32.dll")]
        private static extern bool SetPriorityClass(IntPtr hProcess, ProcessPriorityClass dwPriorityClass);

        [DllImport("libc", SetLastError = true)]
        private static extern int sched_setaffinity(int pid, nuint cpusetsize, ref nuint mask);

        private enum ProcessPriorityClass : uint
        {
            High = 0x00000080
        }
    }
}



