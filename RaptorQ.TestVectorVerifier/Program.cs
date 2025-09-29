using RaptorQ;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

Console.WriteLine("RaptorQ TestVectorVerfer");

try
{
    var app = new TestVectorVerifierApp();
    return app.Run();
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
}

internal sealed class TestVectorVerifierApp
{
    private const string InstructionsFileName = "TestVector_Instructions.txt";
    private const string DickensFileName = "dickens.txt";
    private const uint ObjectId = 0x54565431; // 'TVT1'
    private const int ProgressInterval = 512;

    private static readonly Regex VectorNameRegex = new(@"TestVector_[A-Za-z0-9_]+\.txt", RegexOptions.CultureInvariant);
    private static readonly Regex HexPayloadRegex = new(@"^[0-9a-fA-F]{2}(?:\s+[0-9a-fA-F]{2})*$", RegexOptions.CultureInvariant);

    private readonly string _docsDirectory;
    private readonly string _instructionsPath;
    private readonly string _instructionsText;
    private readonly byte[] _objectBytes;
    private readonly IReadOnlyList<string> _vectorFiles;
    private readonly RaptorQ_Version1 _fountain = new();
    private readonly FountainHeaderLayout _layout = new(version: 1, includeObjectId: true, includeOtiId: true, includeSequence: true, fpiIsRfc32: true, otiInlineBytes: 8);

    public TestVectorVerifierApp()
    {
        _docsDirectory = LocateDocsDirectory();
        _instructionsPath = Path.Combine(_docsDirectory, InstructionsFileName);
        if (!File.Exists(_instructionsPath))
        {
            throw new FileNotFoundException(FormattableString.Invariant($"Missing '{InstructionsFileName}' in '{_docsDirectory}'."), _instructionsPath);
        }

        _instructionsText = File.ReadAllText(_instructionsPath);

        string dickensPath = Path.Combine(_docsDirectory, DickensFileName);
        if (!File.Exists(dickensPath))
        {
            throw new FileNotFoundException(FormattableString.Invariant($"Missing '{DickensFileName}' in '{_docsDirectory}'."), dickensPath);
        }

        _objectBytes = File.ReadAllBytes(dickensPath);

        _vectorFiles = DiscoverVectorFiles(_docsDirectory, _instructionsText);
        if (_vectorFiles.Count == 0)
        {
            throw new InvalidOperationException("No TestVector_*.txt files found for verification.");
        }
    }

    public int Run()
    {
        Console.WriteLine("RaptorQ Test Vector Verifier");
        Console.WriteLine(FormattableString.Invariant($"Docs Directory : {_docsDirectory}"));
        Console.WriteLine(FormattableString.Invariant($"Instructions   : {_instructionsPath}"));
        Console.WriteLine(FormattableString.Invariant($"Vector Files   : {_vectorFiles.Count}"));
        Console.WriteLine(FormattableString.Invariant($"dickens.txt    : {_objectBytes.Length} bytes"));
        Console.WriteLine();

        var overall = Stopwatch.StartNew();
        long totalSymbols = 0;
        bool anyFailures = false;

        for (int index = 0; index < _vectorFiles.Count; index++)
        {
            bool ok = VerifyVectorFile(_vectorFiles[index], index + 1, ref totalSymbols);
            if (!ok)
            {
                anyFailures = true;
            }
        }

        overall.Stop();
        Console.WriteLine();
        if (!anyFailures)
        {
            Console.WriteLine(FormattableString.Invariant($"All vectors verified: files={_vectorFiles.Count}, symbols={totalSymbols}, elapsed={overall.Elapsed.TotalSeconds:F3}s."));
            return 0;
        }

        Console.Error.WriteLine(FormattableString.Invariant($"Verification failed: files={_vectorFiles.Count}, symbols-checked={totalSymbols}, elapsed={overall.Elapsed.TotalSeconds:F3}s."));
        return 1;
    }

    private bool VerifyVectorFile(string path, int fileIndex, ref long totalSymbols)
    {
        string fileName = Path.GetFileName(path);
        Console.WriteLine(FormattableString.Invariant($"[{fileIndex}/{_vectorFiles.Count}] {fileName}"));

        var parsed = ParseVectorFile(path);
        var header = parsed.Header;
        var entries = parsed.Entries;

        int expectedSymbols = header.SourceSymbolCount + header.RepairSymbolCount;
        Console.WriteLine(FormattableString.Invariant($"  Header -> K={header.SourceSymbolCount}, T={header.SymbolSize}, R={header.RepairSymbolCount}, lines={entries.Count}"));

        var caseStopwatch = Stopwatch.StartNew();
        bool success = true;

        void Fail(string message)
        {
            if (success)
            {
                Console.Error.WriteLine(FormattableString.Invariant($"  Error: {message}"));
            }
            success = false;
        }

        if (entries.Count != expectedSymbols)
        {
            Fail(FormattableString.Invariant($"Expected {expectedSymbols} symbol lines but found {entries.Count} in {path}."));
        }

        int objectLength = checked(header.SourceSymbolCount * header.SymbolSize);
        if (objectLength > _objectBytes.Length)
        {
            Fail(FormattableString.Invariant($"Requested object length {objectLength} exceeds dickens.txt size {_objectBytes.Length}."));
        }

        var objectSpan = new ReadOnlySpan<byte>(_objectBytes, 0, objectLength);

        int packetSize = _layout.FixedHeaderBytes + header.SymbolSize;
        var options = new FountainOptions(objectLength, packetSize, _layout, emitOtiInBand: true, otiRepeatCount: 4, deterministicSchedule: true, randomSeed: 0x1234UL, requireOtiOutOfBand: false);

        IFountainEncoder? encoder = null;

        try
        {
            if (success)
            {
                encoder = _fountain.RentEncoder(in options);
                var descriptor = encoder.BeginObject(ObjectId, objectSpan);

                if (descriptor.SymbolSize != (ushort)header.SymbolSize)
                {
                    Fail(FormattableString.Invariant($"Descriptor symbol size {descriptor.SymbolSize} != header T {header.SymbolSize} (file {path})."));
                }

                if (descriptor.ObjectLength != (uint)objectLength)
                {
                    Fail(FormattableString.Invariant($"Descriptor F {descriptor.ObjectLength} != expected {objectLength} (file {path})."));
                }

                if (descriptor.SourceBlocks != 1)
                {
                    Fail(FormattableString.Invariant($"Descriptor Z {descriptor.SourceBlocks} != 1 (file {path})."));
                }

                var packetBuffer = new byte[packetSize];
                var expectedBuffer = new byte[header.SymbolSize];

                uint expectedSequence = 0;
                int expectedEsi = 0;

                for (int i = 0; success && i < entries.Count; i++)
                {
                    var entry = entries[i];

                    if (entry.Esi != expectedEsi)
                    {
                        Fail(FormattableString.Invariant($"ESI out of order at {path}:{entry.LineNumber}: expected {expectedEsi}, found {entry.Esi}."));
                        break;
                    }

                    if (!encoder.TryWriteNextPacket(packetBuffer, out FountainPacketInfo info))
                    {
                        Fail(FormattableString.Invariant($"Encoder failed to produce packet for ESI {entry.Esi} (file {path})."));
                        break;
                    }

                    if (info.ObjectId != ObjectId)
                    {
                        Fail(FormattableString.Invariant($"ObjectId mismatch for ESI {entry.Esi}: header 0x{info.ObjectId:X8}, expected 0x{ObjectId:X8} (file {path})."));
                        break;
                    }

                    if (info.Esi != (uint)entry.Esi)
                    {
                        Fail(FormattableString.Invariant($"Encoder reported ESI {info.Esi}, expected {entry.Esi} (file {path})."));
                        break;
                    }

                    if (info.Sequence != expectedSequence)
                    {
                        Fail(FormattableString.Invariant($"Sequence mismatch for ESI {entry.Esi}: expected {expectedSequence}, actual {info.Sequence} (file {path})."));
                        break;
                    }

                    if (info.SourceBlockNumber != 0)
                    {
                        Fail(FormattableString.Invariant($"Source block number was {info.SourceBlockNumber} for ESI {entry.Esi} (file {path})."));
                        break;
                    }

                    var disallowedFlags = info.Flags & ~(FountainHeaderFlags.Systematic | FountainHeaderFlags.OtiInBand);
                    if (disallowedFlags != FountainHeaderFlags.None)
                    {
                        Fail(FormattableString.Invariant($"Unexpected flags {disallowedFlags} for ESI {entry.Esi} (file {path})."));
                        break;
                    }

                    bool expectedSystematic = entry.Esi < header.SourceSymbolCount;
                    bool actualSystematic = (info.Flags & FountainHeaderFlags.Systematic) != 0;
                    if (expectedSystematic != actualSystematic)
                    {
                        Fail(FormattableString.Invariant($"Systematic flag mismatch for ESI {entry.Esi} (file {path})."));
                        break;
                    }

                    bool expectedOtiFlag = options.EmitOtiInBand && _layout.OtiInlineBytes >= 8 && i < options.OtiRepeatCount;
                    bool actualOtiFlag = (info.Flags & FountainHeaderFlags.OtiInBand) != 0;
                    if (expectedOtiFlag != actualOtiFlag)
                    {
                        Fail(FormattableString.Invariant($"OTI flag mismatch for ESI {entry.Esi} (file {path})."));
                        break;
                    }

                    if (!entry.IsHex && entry.Esi >= header.SourceSymbolCount)
                    {
                        Fail(FormattableString.Invariant($"Repair symbol {entry.Esi} in {path}:{entry.LineNumber} should be hex payload."));
                        break;
                    }

                    string? headerError;
                    if (!ValidateHeader(packetBuffer.AsSpan(0, _layout.FixedHeaderBytes), info, descriptor, expectedEsi, expectedSequence, expectedOtiFlag, out headerError))
                    {
                        Fail(FormattableString.Invariant($"{headerError} (file {path}, ESI {entry.Esi})."));
                        break;
                    }

                    ReadOnlySpan<byte> expectedPayload;
                    if (entry.IsHex)
                    {
                        if (!TryParseHexPayload(entry.Payload, expectedBuffer.AsSpan(), out string? hexError))
                        {
                            Fail(FormattableString.Invariant($"Hex payload parse failure for ESI {entry.Esi} at {path}:{entry.LineNumber}: {hexError}"));
                            break;
                        }

                        expectedPayload = expectedBuffer;
                    }
                    else
                    {
                        int offset = checked(entry.Esi * header.SymbolSize);
                        expectedPayload = objectSpan.Slice(offset, header.SymbolSize);
                    }

                    ReadOnlySpan<byte> actualPayload = packetBuffer.AsSpan(_layout.FixedHeaderBytes, header.SymbolSize);
                    if (!expectedPayload.SequenceEqual(actualPayload))
                    {
                        int mismatchOffset = FindMismatch(expectedPayload, actualPayload);
                        byte expectedByte = mismatchOffset < expectedPayload.Length ? expectedPayload[mismatchOffset] : (byte)0;
                        byte actualByte = mismatchOffset < actualPayload.Length ? actualPayload[mismatchOffset] : (byte)0;
                    Console.Error.WriteLine(FormattableString.Invariant($"    Expected payload: {ToHexString(expectedPayload)}"));
                    Console.Error.WriteLine(FormattableString.Invariant($"    Actual payload  : {ToHexString(actualPayload)}"));
                    DumpMismatchDebug(encoder, descriptor, entry.Esi, header.SymbolSize, expectedPayload, actualPayload);
                    Fail(FormattableString.Invariant($"Payload mismatch at ESI {entry.Esi}, byte {mismatchOffset}: expected 0x{expectedByte:X2}, actual 0x{actualByte:X2} (file {path})."));
                    break;
                }

                    expectedSequence++;
                    expectedEsi++;
                    totalSymbols++;

                    if (((i + 1) % ProgressInterval) == 0 || i + 1 == entries.Count)
                    {
                        Console.WriteLine(FormattableString.Invariant($"    Progress: {i + 1}/{entries.Count} symbols verified."));
                    }
                }
            }
        }
        finally
        {
            if (encoder is not null)
            {
                _fountain.ReturnEncoder(encoder);
            }
        }

        caseStopwatch.Stop();
        if (success)
        {
            Console.WriteLine(FormattableString.Invariant($"  OK ({entries.Count} symbols, {caseStopwatch.Elapsed.TotalSeconds:F3}s)"));
            return true;
        }

        Console.Error.WriteLine(FormattableString.Invariant($"  FAILED (elapsed {caseStopwatch.Elapsed.TotalSeconds:F3}s)"));
        return false;
    }

    private static string LocateDocsDirectory()
    {
        static string? Probe(string start, string name)
        {
            string? current = Path.GetFullPath(start);
            for (int depth = 0; depth < 8 && current is not null; depth++)
            {
                string candidate = Path.Combine(current, name);
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

                current = Path.GetDirectoryName(current);
            }

            return null;
        }

        string?[] roots =
        {
            AppContext.BaseDirectory,
            Directory.GetCurrentDirectory()
        };

        foreach (string? root in roots)
        {
            if (string.IsNullOrEmpty(root))
            {
                continue;
            }

            string? docs = Probe(root, "Docs") ?? Probe(root, "Doc");
            if (docs is not null)
            {
                return docs;
            }
        }

        throw new InvalidOperationException("Unable to locate Docs/ directory relative to the executable.");
    }

    private static IReadOnlyList<string> DiscoverVectorFiles(string docsDirectory, string instructionsText)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in VectorNameRegex.Matches(instructionsText))
        {
            string name = match.Value;
            if (!string.Equals(name, InstructionsFileName, StringComparison.OrdinalIgnoreCase))
            {
                names.Add(name);
            }
        }

        if (names.Count == 0)
        {
            foreach (string file in Directory.EnumerateFiles(docsDirectory, "TestVector_*.txt", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileName(file);
                if (!string.Equals(name, InstructionsFileName, StringComparison.OrdinalIgnoreCase))
                {
                    names.Add(name);
                }
            }
        }

        if (names.Count == 0)
        {
            return Array.Empty<string>();
        }

        var list = new List<string>(names.Count);
        foreach (string name in names)
        {
            string path = Path.Combine(docsDirectory, name);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException(FormattableString.Invariant($"Instruction references '{name}', but it was not found."), path);
            }

            list.Add(path);
        }

        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    private static (VectorHeader Header, List<VectorSymbolEntry> Entries) ParseVectorFile(string path)
    {
        int? sourceSymbols = null;
        int? symbolSize = null;
        int? repairSymbols = null;
        var entries = new List<VectorSymbolEntry>();

        int lineNumber = 0;
        foreach (string rawLine in File.ReadLines(path))
        {
            lineNumber++;
            string line = rawLine.TrimEnd();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            if (line.StartsWith("Number of Source Symbols", StringComparison.OrdinalIgnoreCase))
            {
                sourceSymbols = ParseHeaderValue(line, path, lineNumber);
                continue;
            }

            if (line.StartsWith("Symbol size", StringComparison.OrdinalIgnoreCase))
            {
                symbolSize = ParseHeaderValue(line, path, lineNumber);
                continue;
            }

            if (line.StartsWith("Number of Repair Symbol", StringComparison.OrdinalIgnoreCase))
            {
                repairSymbols = ParseHeaderValue(line, path, lineNumber);
                continue;
            }

            if (line.StartsWith("esi:", StringComparison.OrdinalIgnoreCase))
            {
                entries.Add(ParseSymbolEntry(line, path, lineNumber));
            }
        }

        if (sourceSymbols is null || symbolSize is null || repairSymbols is null)
        {
            throw new InvalidOperationException(FormattableString.Invariant($"Vector '{path}' is missing header fields (K/T/R)."));
        }

        return (new VectorHeader(sourceSymbols.Value, symbolSize.Value, repairSymbols.Value), entries);
    }

    private static int ParseHeaderValue(string line, string path, int lineNumber)
    {
        int equalsIndex = line.IndexOf('=');
        if (equalsIndex < 0)
        {
            throw new InvalidOperationException(FormattableString.Invariant($"Malformed header line in {path}:{lineNumber}."));
        }

        string valueText = line[(equalsIndex + 1)..].Trim();
        if (!int.TryParse(valueText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < 0)
        {
            throw new InvalidOperationException(FormattableString.Invariant($"Invalid numeric value '{valueText}' in {path}:{lineNumber}."));
        }

        return value;
    }

    private static VectorSymbolEntry ParseSymbolEntry(string line, string path, int lineNumber)
    {
        const string marker = "|sym|";
        int markerIndex = line.IndexOf(marker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            throw new InvalidOperationException(FormattableString.Invariant($"Malformed symbol line in {path}:{lineNumber}."));
        }

        string esiSegment = line[..markerIndex];
        int colonIndex = esiSegment.IndexOf(':');
        if (colonIndex < 0)
        {
            throw new InvalidOperationException(FormattableString.Invariant($"Missing ':' in ESI portion of {path}:{lineNumber}."));
        }

        string esiText = esiSegment[(colonIndex + 1)..].Trim();
        if (!int.TryParse(esiText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int esi) || esi < 0)
        {
            throw new InvalidOperationException(FormattableString.Invariant($"Invalid ESI '{esiText}' in {path}:{lineNumber}."));
        }

        int payloadSearchStart = markerIndex + marker.Length;
        int firstPipe = line.IndexOf('|', payloadSearchStart);
        if (firstPipe < 0)
        {
            throw new InvalidOperationException(FormattableString.Invariant($"Missing payload delimiter in {path}:{lineNumber}."));
        }

        int secondPipe = line.IndexOf('|', firstPipe + 1);
        if (secondPipe < 0)
        {
            throw new InvalidOperationException(FormattableString.Invariant($"Missing payload terminator in {path}:{lineNumber}."));
        }

        string payload = line[(firstPipe + 1)..secondPipe];
        string trimmed = payload.Trim();
        bool isHex = trimmed.Length > 0 && HexPayloadRegex.IsMatch(trimmed);

        return new VectorSymbolEntry(lineNumber, esi, payload, isHex);
    }

    private bool ValidateHeader(ReadOnlySpan<byte> header, FountainPacketInfo info, FountainDescriptor descriptor, int expectedEsi, uint expectedSequence, bool includeOti, out string? error)
    {
        int offset = 0;

        byte version = header[offset++];
        if (version != _layout.Version)
        {
            error = FormattableString.Invariant($"Version mismatch: header={version}, expected={_layout.Version}.");
            return false;
        }

        byte headerFlags = header[offset++];
        if (headerFlags != (byte)info.Flags)
        {
            error = FormattableString.Invariant($"Flag mismatch: header=0x{headerFlags:X2}, info=0x{(byte)info.Flags:X2}.");
            return false;
        }

        if (_layout.IncludeObjectId)
        {
            uint objectId = ReadUInt32(header.Slice(offset, 4));
            if (objectId != info.ObjectId)
            {
                error = FormattableString.Invariant($"ObjectId mismatch: header=0x{objectId:X8}, info=0x{info.ObjectId:X8}.");
                return false;
            }
            offset += 4;
        }

        if (_layout.IncludeOtiId)
        {
            uint otiId = ReadUInt32(header.Slice(offset, 4));
            if (otiId != descriptor.OtiId)
            {
                error = FormattableString.Invariant($"OTI ID mismatch: header=0x{otiId:X8}, descriptor=0x{descriptor.OtiId:X8}.");
                return false;
            }
            offset += 4;
        }

        if (_layout.IncludeSequence)
        {
            uint sequence = ReadUInt32(header.Slice(offset, 4));
            if (sequence != info.Sequence || sequence != expectedSequence)
            {
                error = FormattableString.Invariant($"Sequence mismatch: header={sequence}, expected={expectedSequence}.");
                return false;
            }
            offset += 4;
        }
        else if (info.Sequence != expectedSequence)
        {
            error = FormattableString.Invariant($"Sequence mismatch: info={info.Sequence}, expected={expectedSequence}.");
            return false;
        }

        if (_layout.FpiIsRfc32)
        {
            (byte sbn, int esi) = DecodeFecPayloadId(header.Slice(offset, 4));
            if (sbn != info.SourceBlockNumber)
            {
                error = FormattableString.Invariant($"Source block mismatch: header={sbn}, info={info.SourceBlockNumber}.");
                return false;
            }
            if (esi != expectedEsi)
            {
                error = FormattableString.Invariant($"ESI mismatch in header: header={esi}, expected={expectedEsi}.");
                return false;
            }
            offset += 4;
        }

        if (_layout.OtiInlineBytes > 0)
        {
            var otiSpan = header.Slice(offset, _layout.OtiInlineBytes);
            if (includeOti)
            {
                uint f = ReadUInt32(otiSpan[..4]);
                ushort t = ReadUInt16(otiSpan.Slice(4, 2));
                byte z = otiSpan[6];
                byte al = otiSpan[7];

                if (f != descriptor.ObjectLength || t != descriptor.SymbolSize || z != descriptor.SourceBlocks || al != descriptor.Alignment)
                {
                    error = "Inline OTI value mismatch.";
                    return false;
                }

                for (int i = 8; i < otiSpan.Length; i++)
                {
                    if (otiSpan[i] != 0)
                    {
                        error = "Inline OTI reserved bytes must be zero.";
                        return false;
                    }
                }
            }
            else
            {
                for (int i = 0; i < otiSpan.Length; i++)
                {
                    if (otiSpan[i] != 0)
                    {
                        error = "Inline OTI segment must be zero when OtiInBand flag is clear.";
                        return false;
                    }
                }
            }
        }

        error = null;
        return true;
    }

    private static bool TryParseHexPayload(string payload, Span<byte> destination, out string? error)
    {
        ReadOnlySpan<char> span = payload.AsSpan().Trim();
        int index = 0;
        int count = 0;

        while (index < span.Length)
        {
            while (index < span.Length && char.IsWhiteSpace(span[index]))
            {
                index++;
            }

            if (index >= span.Length)
            {
                break;
            }

            if (count >= destination.Length)
            {
                error = FormattableString.Invariant($"Hex payload contains more than {destination.Length} bytes.");
                return false;
            }

            if (index + 2 > span.Length)
            {
                error = "Incomplete hex byte at end of payload.";
                return false;
            }

            if (!byte.TryParse(span.Slice(index, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte value))
            {
                error = FormattableString.Invariant($"Invalid hex pair '{span.Slice(index, 2).ToString()}' at offset {index}.");
                return false;
            }

            destination[count++] = value;
            index += 2;
        }

        if (count != destination.Length)
        {
            error = FormattableString.Invariant($"Hex payload contained {count} bytes (expected {destination.Length}).");
            return false;
        }

        error = null;
        return true;
    }

    private static int FindMismatch(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
    {
        int count = Math.Min(expected.Length, actual.Length);
        for (int i = 0; i < count; i++)
        {
            if (expected[i] != actual[i])
            {
                return i;
            }
        }

        return count;
    }

    private static string ToHexString(ReadOnlySpan<byte> span)
    {
        if (span.IsEmpty)
        {
            return string.Empty;
        }

        char[] buffer = new char[span.Length * 3 - 1];
        int index = 0;
        for (int i = 0; i < span.Length; i++)
        {
            if (i > 0)
            {
                buffer[index++] = ' ';
            }

            byte value = span[i];
            buffer[index++] = GetHexNibble(value >> 4);
            buffer[index++] = GetHexNibble(value & 0xF);
        }

        return new string(buffer);
    }

    private static void DumpMismatchDebug(
        IFountainEncoder encoder,
        in FountainDescriptor descriptor,
        int encodingSymbolId,
        int symbolSize,
        ReadOnlySpan<byte> expected,
        ReadOnlySpan<byte> actual)
    {
        try
        {
            Type encoderType = encoder.GetType();
            BindingFlags instanceFlags = BindingFlags.Instance | BindingFlags.NonPublic;
            BindingFlags staticFlags = BindingFlags.Static | BindingFlags.NonPublic;

            object? parameterSet = encoderType.GetField("_ps", instanceFlags)?.GetValue(encoder);
            byte[]? intermediate = encoderType.GetField("_intermediate", instanceFlags)?.GetValue(encoder) as byte[];

            if (parameterSet is null || intermediate is null)
            {
                Console.Error.WriteLine("    [debug] Unable to read encoder internals (parameter set or intermediate symbols null).");
                return;
            }

            Type v1Type = typeof(RaptorQ.RaptorQ_Version1);
            MethodInfo? translateMethod = v1Type.GetMethod("TranslateEncodingSymbolId", staticFlags);
            MethodInfo? tupleMethod = v1Type.GetMethod("TupleGeneratorCreate", staticFlags);

            if (translateMethod is null || tupleMethod is null)
            {
                Console.Error.WriteLine("    [debug] Unable to locate translation/tuple helpers via reflection.");
                return;
            }

            object[] translateArgs = new object[] { parameterSet, encodingSymbolId };
            int internalId = (int)translateMethod.Invoke(null, translateArgs)!;

            object[] tupleArgs = new object[] { parameterSet, (uint)internalId };
            object tuple = tupleMethod.Invoke(null, tupleArgs)!;
            Type tupleType = tuple.GetType();

            int degree = (int)tupleType.GetProperty("Degree", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(tuple)!;
            int a = (int)tupleType.GetProperty("A", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(tuple)!;
            int b = (int)tupleType.GetProperty("B", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(tuple)!;
            int extendedDegree = (int)tupleType.GetProperty("ExtendedDegree", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(tuple)!;
            int extendedA = (int)tupleType.GetProperty("ExtendedA", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(tuple)!;
            int extendedB = (int)tupleType.GetProperty("ExtendedB", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(tuple)!;

            Type parameterType = parameterSet.GetType();
            int w = (int)parameterType.GetProperty("W", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(parameterSet)!;
            int p = (int)parameterType.GetProperty("P", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(parameterSet)!;
            int p1 = (int)parameterType.GetProperty("P1", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(parameterSet)!;
            int k = (int)parameterType.GetProperty("K", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(parameterSet)!;
            int kPrime = (int)parameterType.GetProperty("KPrime", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(parameterSet)!;

            var ltIndices = new List<int>();
            if (degree > 0)
            {
                int current = b;
                ltIndices.Add(current);
                for (int j = 1; j < degree; j++)
                {
                    current += a;
                    if (current >= w)
                    {
                        current -= w;
                    }
                    ltIndices.Add(current);
                }
            }

            var piIndices = new List<int>();
            if (extendedDegree > 0 && p > 0)
            {
                int current = extendedB;
                while (current >= p)
                {
                    current = (current + extendedA) % p1;
                }
                piIndices.Add(current);

                for (int j = 1; j < extendedDegree; j++)
                {
                    current = (current + extendedA) % p1;
                    while (current >= p)
                    {
                        current = (current + extendedA) % p1;
                    }
                    piIndices.Add(current);
                }
            }

            Span<byte> recomputed = symbolSize <= 512 ? stackalloc byte[symbolSize] : new byte[symbolSize];
            recomputed.Clear();

            if (ltIndices.Count > 0)
            {
                ReadOnlySpan<byte> first = new ReadOnlySpan<byte>(intermediate, ltIndices[0] * symbolSize, symbolSize);
                first.CopyTo(recomputed);
                for (int i = 1; i < ltIndices.Count; i++)
                {
                    var span = new ReadOnlySpan<byte>(intermediate, ltIndices[i] * symbolSize, symbolSize);
                    for (int j = 0; j < symbolSize; j++)
                    {
                        recomputed[j] ^= span[j];
                    }
                }
            }

            foreach (int idx in piIndices)
            {
                var span = new ReadOnlySpan<byte>(intermediate, (w + idx) * symbolSize, symbolSize);
                for (int j = 0; j < symbolSize; j++)
                {
                    recomputed[j] ^= span[j];
                }
            }

            var delta = new byte[symbolSize];
            for (int i = 0; i < symbolSize; i++)
            {
                byte expectedByte = i < expected.Length ? expected[i] : (byte)0;
                byte actualByte = i < actual.Length ? actual[i] : (byte)0;
                delta[i] = (byte)(expectedByte ^ actualByte);
            }

            Console.Error.WriteLine(FormattableString.Invariant($"    [debug] K={k} K'={kPrime} W={w} P={p} P1={p1} internalId={internalId}"));
            Console.Error.WriteLine(FormattableString.Invariant($"    [debug] tuple: d={degree}, a={a}, b={b}, d1={extendedDegree}, a1={extendedA}, b1={extendedB}"));
            Console.Error.WriteLine(FormattableString.Invariant($"    [debug] LT indices : {string.Join(", ", ltIndices)}"));
            foreach (int idx in ltIndices)
            {
                var span = new ReadOnlySpan<byte>(intermediate, idx * symbolSize, symbolSize);
                Console.Error.WriteLine(FormattableString.Invariant($"      [debug] LT[{idx}] = {ToHexString(span)}"));
            }
            Console.Error.WriteLine(FormattableString.Invariant($"    [debug] PI indices : {string.Join(", ", piIndices)}"));
            foreach (int idx in piIndices)
            {
                var span = new ReadOnlySpan<byte>(intermediate, (w + idx) * symbolSize, symbolSize);
                Console.Error.WriteLine(FormattableString.Invariant($"      [debug] PI[{idx}] = {ToHexString(span)}"));
            }
            Console.Error.WriteLine(FormattableString.Invariant($"    [debug] recomposed : {ToHexString(recomputed)}"));
            Console.Error.WriteLine(FormattableString.Invariant($"    [debug] delta      : {ToHexString(delta)}"));
            foreach (int idx in piIndices)
            {
                var span = new ReadOnlySpan<byte>(intermediate, (w + idx) * symbolSize, symbolSize);
                bool cancels = true;
                for (int i = 0; i < symbolSize; i++)
                {
                    if ((span[i] ^ delta[i]) != 0)
                    {
                        cancels = false;
                        break;
                    }
                }
                Console.Error.WriteLine(FormattableString.Invariant($"      [debug] delta ⊕ PI[{idx}] == 0 ? {cancels}"));
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(FormattableString.Invariant($"    [debug] Reflection debug failed: {ex.Message}"));
        }
    }

    private static char GetHexNibble(int value)
    {
        value &= 0xF;
        return (char)(value < 10 ? ('0' + value) : ('A' + (value - 10)));
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> span) => BinaryPrimitives.ReadUInt32BigEndian(span);
    private static ushort ReadUInt16(ReadOnlySpan<byte> span) => BinaryPrimitives.ReadUInt16BigEndian(span);

    private static (byte Sbn, int Esi) DecodeFecPayloadId(ReadOnlySpan<byte> span)
    {
        if (span.Length < 4)
        {
            throw new ArgumentException("FEC Payload ID span must be 4 bytes.", nameof(span));
        }

        byte sbn = span[0];
        int esi = (span[1] << 16) | (span[2] << 8) | span[3];
        return (sbn, esi);
    }

    private readonly record struct VectorHeader(int SourceSymbolCount, int SymbolSize, int RepairSymbolCount);
    private readonly record struct VectorSymbolEntry(int LineNumber, int Esi, string Payload, bool IsHex);
}