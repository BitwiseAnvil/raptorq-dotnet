using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using RaptorQ;

namespace RaptorQ.Runner;

internal static class Program
{
    private const string DefaultSizes = "64k,128k,256k,512k,1024k";
    private const int DefaultPacketSize = 1280;
    private const int DefaultRuns = 5;
    private const int DefaultWarmup = 1;

    public static int Main(string[] args)
    {
        if (!RunnerOptions.TryParse(args, out RunnerOptions options))
        {
            return 1;
        }

        return PerfHarness.Execute(options) ? 0 : 1;
    }

    internal readonly record struct RunnerOptions(
        RaptorQ_Version1.PerfMode Mode,
        int PacketSize,
        int[] Sizes,
        int Runs,
        int Warmup,
        string? CsvPath,
        bool PinThread,
        bool DisableSimd,
        bool GcNoRegion)
    {
        public static bool TryParse(string[] args, out RunnerOptions options)
        {
            options = default;

            if (args.Length == 1 && IsHelp(args[0]))
            {
                PrintUsage();
                return false;
            }

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (IsHelp(arg))
                {
                    PrintUsage();
                    return false;
                }

                if (!arg.StartsWith("--", StringComparison.Ordinal))
                {
                    Console.Error.WriteLine($"Unrecognized argument '{arg}'.");
                    PrintUsage();
                    return false;
                }

                string key;
                string value;
                int equalsIndex = arg.IndexOf('=');
                if (equalsIndex > 0)
                {
                    key = arg.Substring(2, equalsIndex - 2);
                    value = arg[(equalsIndex + 1)..];
                }
                else
                {
                    key = arg[2..];
                    if (i + 1 >= args.Length)
                    {
                        Console.Error.WriteLine($"Argument '--{key}' requires a value.");
                        PrintUsage();
                        return false;
                    }

                    value = args[++i];
                }

                values[key] = value;
            }

            var envMode = Environment.GetEnvironmentVariable("RAPTORQ_PERF_MODE");
            RaptorQ_Version1.PerfMode mode = RaptorQ_Version1.PerfMode.A_Baseline;
            if (!string.IsNullOrEmpty(envMode) && !TryParseMode(envMode, out mode))
            {
                Console.Error.WriteLine($"Environment variable RAPTORQ_PERF_MODE='{envMode}' is invalid. Expected 'A' or 'B'.");
                return false;
            }

            if (values.TryGetValue("mode", out string? modeValue))
            {
                if (!TryParseMode(modeValue, out mode))
                {
                    Console.Error.WriteLine($"Invalid --mode '{modeValue}'. Expected 'A' or 'B'.");
                    return false;
                }
            }

            int packetSize = DefaultPacketSize;
            if (values.TryGetValue("packet-size", out string? packetSizeValue))
            {
                if (!int.TryParse(packetSizeValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out packetSize) || packetSize <= 0)
                {
                    Console.Error.WriteLine($"Invalid --packet-size '{packetSizeValue}'.");
                    return false;
                }
            }

            string sizesRaw = values.TryGetValue("sizes", out string? sizesValue) ? sizesValue : DefaultSizes;
            if (!TryParseSizes(sizesRaw, out int[]? sizes))
            {
                Console.Error.WriteLine($"Invalid --sizes '{sizesRaw}'.");
                return false;
            }

            int runs = DefaultRuns;
            if (values.TryGetValue("runs", out string? runsValue))
            {
                if (!int.TryParse(runsValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out runs) || runs <= 0)
                {
                    Console.Error.WriteLine($"Invalid --runs '{runsValue}'. Must be > 0.");
                    return false;
                }
            }

            int warmup = DefaultWarmup;
            if (values.TryGetValue("warmup", out string? warmupValue))
            {
                if (!int.TryParse(warmupValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out warmup) || warmup < 0)
                {
                    Console.Error.WriteLine($"Invalid --warmup '{warmupValue}'. Must be >= 0.");
                    return false;
                }
            }

            string? csvPath = null;
            if (values.TryGetValue("csv", out string? csvValue))
            {
                csvPath = csvValue;
            }

            if (!TryParseBoolean(values, "pin", defaultValue: false, out bool pinThread) ||
                !TryParseBoolean(values, "disable-simd", defaultValue: false, out bool disableSimd) ||
                !TryParseBoolean(values, "gc-no-region", defaultValue: false, out bool gcNoRegion))
            {
                return false;
            }

            options = new RunnerOptions(mode, packetSize, sizes!, runs, warmup, csvPath, pinThread, disableSimd, gcNoRegion);
            return true;
        }

        private static bool IsHelp(string argument)
        {
            return string.Equals(argument, "--help", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(argument, "-h", StringComparison.OrdinalIgnoreCase);
        }

        private static void PrintUsage()
        {
            Console.WriteLine("RaptorQ.Runner usage:");
            Console.WriteLine("  --mode A|B                 Select perf mode (default A or RAPTORQ_PERF_MODE).");
            Console.WriteLine("  --packet-size N            Packet size in bytes (default 1280).");
            Console.WriteLine("  --sizes LIST               Comma-separated sizes (64k,128k,256k,512k,1024k).");
            Console.WriteLine("  --runs N                   Number of measured runs (default 5).");
            Console.WriteLine("  --warmup N                 Warmup iterations excluded from stats (default 1).");
            Console.WriteLine("  --csv PATH                 Optional CSV output file.");
            Console.WriteLine("  --pin true|false           Pin current thread to single core (default false).");
            Console.WriteLine("  --disable-simd true|false  Disable SIMD pipeline (default false).");
            Console.WriteLine("  --gc-no-region true|false  Use GC.TryStartNoGCRegion during runs (default false).");
        }

        private static bool TryParseMode(string value, out RaptorQ_Version1.PerfMode mode)
        {
            if (string.Equals(value, "A", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "Baseline", StringComparison.OrdinalIgnoreCase))
            {
                mode = RaptorQ_Version1.PerfMode.A_Baseline;
                return true;
            }

            if (string.Equals(value, "B", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "Optimized", StringComparison.OrdinalIgnoreCase))
            {
                mode = RaptorQ_Version1.PerfMode.B_Optimized;
                return true;
            }

            mode = RaptorQ_Version1.PerfMode.A_Baseline;
            return false;
        }

        private static bool TryParseSizes(string value, out int[]? sizes)
        {
            var segments = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length == 0)
            {
                sizes = Array.Empty<int>();
                return false;
            }

            var result = new int[segments.Length];
            for (int i = 0; i < segments.Length; i++)
            {
                if (!TryParseSizeToken(segments[i], out int bytes))
                {
                    sizes = null;
                    return false;
                }

                result[i] = bytes;
            }

            sizes = result;
            return true;
        }

        private static bool TryParseSizeToken(string token, out int bytes)
        {
            bytes = 0;
            if (string.IsNullOrWhiteSpace(token))
            {
                return false;
            }

            token = token.Trim();
            int multiplier = 1;
            char suffix = token[^1];
            if (!char.IsDigit(suffix))
            {
                switch (char.ToLowerInvariant(suffix))
                {
                    case 'k':
                        multiplier = 1024;
                        token = token[..^1];
                        break;
                    case 'm':
                        multiplier = 1024 * 1024;
                        token = token[..^1];
                        break;
                    default:
                        return false;
                }
            }

            if (!int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int magnitude) || magnitude <= 0)
            {
                return false;
            }

            long value = (long)magnitude * multiplier;
            if (value > int.MaxValue)
            {
                return false;
            }

            bytes = (int)value;
            return true;
        }

        private static bool TryParseBoolean(Dictionary<string, string> values, string key, bool defaultValue, out bool result)
        {
            if (!values.TryGetValue(key, out string? raw))
            {
                result = defaultValue;
                return true;
            }

            if (bool.TryParse(raw, out bool parsed))
            {
                result = parsed;
                return true;
            }

            Console.Error.WriteLine($"Invalid boolean value '{raw}' for '--{key}'. Expected true or false.");
            result = default;
            return false;
        }
    }
}

internal static class PerfHarness
{
    private static readonly string[] PhaseOrder =
    {
        "Encode.Systematic",
        "Encode.Repair",
        "Decode.SystematicIngest",
        "Decode.RepairIngest",
        "Decode.Solve"
    };

    private static string ModeToken(RaptorQ_Version1.PerfMode mode) => mode == RaptorQ_Version1.PerfMode.B_Optimized ? "B" : "A";

    public static bool Execute(in Program.RunnerOptions options)
    {
        if (options.Sizes.Length == 0)
        {
            Console.Error.WriteLine("No sizes were provided.");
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

        RaptorQ_Version1.SetSimdEnabled(!options.DisableSimd);
        RaptorQ_Version1.SetPerfMode(options.Mode);

        if (options.PinThread)
        {
            CpuAffinityHelper.TryPinCurrentThread();
        }

        var fountain = new RaptorQ_Version1();
        var encoderOptions = new FountainEncoderOptions(options.PacketSize, layout, emitOtiInBand: true, otiRepeatCount: 1, deterministicSchedule: true, randomSeed: 0x1234UL);
        var decoderOptions = new FountainDecoderOptions(options.PacketSize, layout, requireOtiOutOfBand: false);

        CsvWriter? csvWriter = null;
        try
        {
            if (options.CsvPath is string csvPath)
            {
                csvWriter = new CsvWriter(csvPath);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to open CSV '{options.CsvPath}': {ex.Message}");
            return false;
        }

        var scenarioSummaries = new List<ScenarioSummary>();

        uint objectIdSeed = 0x5A17B1D1u;
        foreach (int size in options.Sizes)
        {
            if (size <= 0)
            {
                Console.Error.WriteLine($"Skipping non-positive size {size}.");
                continue;
            }

            uint objectId = unchecked(objectIdSeed++);
            if (!RunScenario(fountain, encoderOptions, decoderOptions, options, symbolSize, size, objectId, scenarioSummaries, csvWriter))
            {
                csvWriter?.Dispose();
                return false;
            }
        }

        PrintMatrix(scenarioSummaries, options, symbolSize);

        csvWriter?.Dispose();
        return true;
    }

    private static void PrintMatrix(IReadOnlyList<ScenarioSummary> summaries, in Program.RunnerOptions options, int symbolSize)
    {
        if (summaries.Count == 0)
        {
            Console.WriteLine("No performance data collected.");
            return;
        }

        var ordered = summaries.OrderBy(s => s.SizeKiB).ToArray();
        string[] headers = new string[ordered.Length + 1];
        headers[0] = "Phase";
        for (int i = 0; i < ordered.Length; i++)
        {
            headers[i + 1] = $"{ordered[i].SizeKiB} KiB";
        }

        var rows = new (string Title, Func<ScenarioSummary, double> Selector)[]
        {
            ("Encode Source (Mbps)", s => s.EncodeSourceMbps),
            ("Decode Source (Mbps)", s => s.DecodeSourceMbps),
            ("Encode Repair (Mbps)", s => s.EncodeRepairMbps),
            ("Decode Repair (Mbps)", s => s.DecodeRepairMbps),
        };

        int[] widths = new int[headers.Length];
        for (int i = 0; i < headers.Length; i++)
        {
            widths[i] = headers[i].Length;
        }

        foreach (var row in rows)
        {
            widths[0] = Math.Max(widths[0], row.Title.Length);
            for (int i = 0; i < ordered.Length; i++)
            {
                string cell = FormatResult(row.Selector(ordered[i]));
                widths[i + 1] = Math.Max(widths[i + 1], cell.Length);
            }
        }

        Console.WriteLine();
        Console.WriteLine($"Mode: {ModeToken(options.Mode)} | PacketSize: {options.PacketSize} bytes | SymbolSize: {symbolSize} bytes");
        Console.WriteLine($"Runs: {options.Runs} | Warmup: {options.Warmup}");
        Console.WriteLine();

        string headerLine = FormatCell(headers[0], widths[0], leftAlign: true);
        for (int i = 1; i < headers.Length; i++)
        {
            headerLine += " | " + FormatCell(headers[i], widths[i], leftAlign: false);
        }
        Console.WriteLine(headerLine);
        Console.WriteLine(new string('-', headerLine.Length));

        foreach (var row in rows)
        {
            string line = FormatCell(row.Title, widths[0], leftAlign: true);
            for (int i = 0; i < ordered.Length; i++)
            {
                string cell = FormatResult(row.Selector(ordered[i]));
                line += " | " + FormatCell(cell, widths[i + 1], leftAlign: false);
            }

            Console.WriteLine(line);
        }

        Console.WriteLine();
    }

    private static string FormatCell(string text, int width, bool leftAlign)
    {
        if (text.Length >= width)
        {
            return text;
        }

        return leftAlign ? text.PadRight(width) : text.PadLeft(width);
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
    private static bool RunScenario(RaptorQ_Version1 fountain, in FountainEncoderOptions encoderOptions, in FountainDecoderOptions decoderOptions, in Program.RunnerOptions options, int symbolSize, int objectBytes, uint objectId, List<ScenarioSummary> summaries, CsvWriter? csv)
    {
        int sizeKiB = objectBytes / 1024;
        int maxObjectBytes = objectBytes;
        int sourceLength = objectBytes;
        int kSymbols = Math.Max(2, (sourceLength + symbolSize - 1) / symbolSize);
        int repairCount = kSymbols;
        int totalIterations = options.Warmup + options.Runs;

        var srcBuffer = new byte[sourceLength];
        FillDeterministic(srcBuffer);

        var systematicPackets = new byte[(long)kSymbols * encoderOptions.PacketSize];
        var repairPackets = new byte[(long)repairCount * encoderOptions.PacketSize];

        long totalWorkingBytes = (long)srcBuffer.Length + systematicPackets.Length + repairPackets.Length + (long)symbolSize;

        var phaseMap = new Dictionary<string, PhaseAccumulator>(PhaseOrder.Length, StringComparer.Ordinal)
        {
            ["Encode.Systematic"] = new PhaseAccumulator("Encode.Systematic"),
            ["Encode.Repair"] = new PhaseAccumulator("Encode.Repair"),
            ["Decode.SystematicIngest"] = new PhaseAccumulator("Decode.SystematicIngest"),
            ["Decode.RepairIngest"] = new PhaseAccumulator("Decode.RepairIngest"),
            ["Decode.Solve"] = new PhaseAccumulator("Decode.Solve"),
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
                    gcActive = GC.TryStartNoGCRegion(totalWorkingBytes);
                }

                var encoder = (RaptorQ_Version1.FountainEncoderV1)fountain.RentEncoder(maxObjectBytes, encoderOptions);
                FountainDescriptor descriptor;
                try
                {
                    descriptor = encoder.BeginObject(objectId, srcBuffer);

                    long encodeSysTicks = MeasureEncodePhase(encoder, systematicSpan, encoderOptions.PacketSize, kSymbols);
                    long encodeRepTicks = MeasureEncodePhase(encoder, repairSpan, encoderOptions.PacketSize, repairCount);

                    if (!isWarmup)
                    {
                        phaseMap["Encode.Systematic"].AddSample(kSymbols, (long)kSymbols * symbolSize, (long)kSymbols * encoderOptions.PacketSize, encodeSysTicks);
                        phaseMap["Encode.Repair"].AddSample(repairCount, (long)repairCount * symbolSize, (long)repairCount * encoderOptions.PacketSize, encodeRepTicks);
                    }
                }
                finally
                {
                    fountain.ReturnEncoder(encoder);
                }

                var decoder = (RaptorQ_Version1.FountainDecoderV1)fountain.RentDecoder(maxObjectBytes, decoderOptions);
                try
                {
                    decoder.BeginObject(objectId, descriptor);
                    int packetSize = encoderOptions.PacketSize;
                    Span<byte> sysPacketsSpan = systematicSpan[..(kSymbols * packetSize)];
                    Span<byte> repPacketsSpan = repairSpan[..(repairCount * packetSize)];

                    long decodeSysTicks = MeasureDecodeIngest(decoder, sysPacketsSpan, packetSize, kSymbols, out _);

                    int repairPacketsUsed = 0;
                    long decodeRepairTicks = 0;
                    bool completed = decoder.IsComplete;
                    long solveTicks = 0;
                    if (completed)
                    {
                        long solveStart = Stopwatch.GetTimestamp();
                        ReadOnlySpan<byte> recovered = decoder.GetObjectSpan();
                        long solveEnd = Stopwatch.GetTimestamp();
                        solveTicks = solveEnd - solveStart;

                        if (!recovered.Slice(0, checked((int)descriptor.ObjectLength)).SequenceEqual(srcBuffer.AsSpan(0, checked((int)descriptor.ObjectLength))))
                        {
                            Console.Error.WriteLine($"Decoded bytes mismatch (mode {options.Mode}, size {sizeKiB} KiB).");
                            return false;
                        }
                    }
                    else if (repairCount > 0)
                    {
                        long startTicks = Stopwatch.GetTimestamp();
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
                                repairPacketsUsed = i + 1;
                                decodeRepairTicks = after - startTicks;
                                completed = true;
                                long solveStart = Stopwatch.GetTimestamp();
                                ReadOnlySpan<byte> recovered = decoder.GetObjectSpan();
                                long solveEnd = Stopwatch.GetTimestamp();
                                solveTicks = solveEnd - solveStart;

                                if (!recovered.Slice(0, checked((int)descriptor.ObjectLength)).SequenceEqual(srcBuffer.AsSpan(0, checked((int)descriptor.ObjectLength))))
                                {
                                    Console.Error.WriteLine($"Decoded bytes mismatch (mode {options.Mode}, size {sizeKiB} KiB).");
                                    return false;
                                }

                                break;
                            }
                        }
                    }

                    if (!completed)
                    {
                        Console.Error.WriteLine($"Decoder did not complete for size {sizeKiB} KiB (mode {options.Mode}).");
                        return false;
                    }

                    if (!isWarmup)
                    {
                        phaseMap["Decode.SystematicIngest"].AddSample(kSymbols, (long)kSymbols * symbolSize, (long)kSymbols * encoderOptions.PacketSize, decodeSysTicks);
                        phaseMap["Decode.RepairIngest"].AddSample(repairPacketsUsed, (long)repairPacketsUsed * symbolSize, (long)repairPacketsUsed * encoderOptions.PacketSize, decodeRepairTicks);
                        phaseMap["Decode.Solve"].AddSample(1, descriptor.ObjectLength, descriptor.ObjectLength, solveTicks);
                    }
                }
                finally
                {
                    fountain.ReturnDecoder(decoder);
                }
            }
            finally
            {
                if (gcActive)
                {
                    GC.EndNoGCRegion();
                }
            }
        }

        var phaseResults = new Dictionary<string, ResultRow>(PhaseOrder.Length, StringComparer.Ordinal);
        foreach (string phase in PhaseOrder)
        {
            PhaseAccumulator accumulator = phaseMap[phase];
            ResultRow row = accumulator.BuildResult(ModeToken(options.Mode), sizeKiB, symbolSize);
            phaseResults[phase] = row;
            csv?.WriteRow(row);
        }

        double encodeSourceMbps = phaseResults["Encode.Systematic"].PayloadMbps;
        double encodeRepairMbps = phaseResults["Encode.Repair"].PayloadMbps;

        double decodeSourceBytes = phaseResults["Decode.SystematicIngest"].Bytes;
        double decodeSourceSeconds = phaseMap["Decode.SystematicIngest"].MedianElapsedSeconds;
        double decodeSourceMbps = decodeSourceBytes <= 0 || decodeSourceSeconds <= 0
            ? 0
            : (decodeSourceBytes * 8.0) / (decodeSourceSeconds * 1_000_000.0);

        double decodeRepairBytes = phaseResults["Decode.RepairIngest"].Bytes;
        double decodeRepairSeconds = phaseMap["Decode.RepairIngest"].MedianElapsedSeconds + phaseMap["Decode.Solve"].MedianElapsedSeconds;
        double decodeRepairMbps = decodeRepairBytes <= 0 || decodeRepairSeconds <= 0
            ? 0
            : (decodeRepairBytes * 8.0) / (decodeRepairSeconds * 1_000_000.0);

        summaries.Add(new ScenarioSummary(sizeKiB, symbolSize, encodeSourceMbps, decodeSourceMbps, encodeRepairMbps, decodeRepairMbps));

        return true;
    }

    private static long MeasureEncodePhase(RaptorQ_Version1.FountainEncoderV1 encoder, Span<byte> packetBuffer, int packetSize, int count)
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

    private static long MeasureDecodeIngest(RaptorQ_Version1.FountainDecoderV1 decoder, Span<byte> packets, int packetSize, int count, out int accepted)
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
            _writer = new StreamWriter(File.Open(path, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                AutoFlush = true
            };
            _writer.WriteLine("Mode,SizeKiB,SymbolSize,Phase,Packets,Bytes,Payload_Mbps,Packet_Mbps,Median_ns_per_packet");
        }

        public void WriteRow(in ResultRow row)
        {
            string line = string.Format(
                CultureInfo.InvariantCulture,
                "{0},{1},{2},{3},{4:0.###},{5:0.###},{6:0.######},{7:0.######},{8:0.###}",
                row.Mode,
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
        string Mode,
        int SizeKiB,
        int SymbolSize,
        string Phase,
        double Packets,
        double Bytes,
        double PayloadMbps,
        double PacketMbps,
        double NsPerPacket);

    private readonly record struct ScenarioSummary(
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

        public ResultRow BuildResult(string mode, int sizeKiB, int symbolSize)
        {
            return new ResultRow(
                mode,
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
