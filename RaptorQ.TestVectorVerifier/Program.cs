using System.Diagnostics;
using System.Globalization;
using RaptorQ;

// Checks the library against the RFC 6330 test vectors that Qualcomm published in 3GPP contribution
// S4-120717. Each vector file lists every encoding symbol of one source block of dickens.txt: the K
// source symbols as text, then R repair symbols as hexadecimal octets.
//
// Two things are checked for each file, using only the library's public API:
//
//   1. Encoding. Every symbol the encoder produces must equal the published one. Repair symbols
//      are compared octet for octet. Source symbols are printed in the file as text, with a '.'
//      for every octet that is not printable ASCII, so they are compared in that form.
//
//   2. Decoding. The decoder is given published symbols only, the repair symbols first, and must
//      reproduce the source block exactly.
//
// The process exits with 0 only if every check passes.

Console.WriteLine("RaptorQ test vector verifier");

try
{
    string directory = args.Length > 0 ? Path.GetFullPath(args[0]) : LocateTestDataDirectory();
    Directory.CreateDirectory(directory);
    Console.WriteLine($"Test data: {directory}");

    IReadOnlyList<string> vectorFiles = TestVectorFiles.EnsurePresent(directory);
    byte[] dickens = File.ReadAllBytes(Path.Combine(directory, TestVectorFiles.DickensFileName));
    Console.WriteLine();

    var totals = new Totals();
    var stopwatch = Stopwatch.StartNew();
    bool allPassed = true;
    foreach (string file in vectorFiles)
    {
        allPassed &= VerifyFile(file, dickens, totals);
    }

    Console.WriteLine();
    Console.WriteLine(FormattableString.Invariant($"Encoding: {totals.RepairMatched} of {totals.Repair} repair symbols identical, {totals.SourceMatched} of {totals.Source} source symbols identical as printed."));
    Console.WriteLine(FormattableString.Invariant($"Decoding: {totals.BlocksDecoded} of {vectorFiles.Count} source blocks recovered exactly from published symbols."));
    Console.WriteLine(FormattableString.Invariant($"Elapsed: {stopwatch.Elapsed.TotalSeconds:F3} s"));
    Console.WriteLine(allPassed ? "PASSED" : "FAILED");
    return allPassed ? 0 : 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 2;
}

static bool VerifyFile(string path, byte[] dickens, Totals totals)
{
    VectorFile vector = VectorFile.Parse(path);
    int k = vector.SourceSymbols;
    int t = vector.SymbolSize;
    Console.WriteLine(FormattableString.Invariant($"{Path.GetFileName(path)}: K={k}, T={t}, R={vector.RepairSymbols}"));

    if (vector.Symbols.Count != k + vector.RepairSymbols)
    {
        Console.WriteLine(FormattableString.Invariant($"  FAILED: the file lists {vector.Symbols.Count} symbols, its header says {k + vector.RepairSymbols}."));
        return false;
    }

    // The source block is the first K * T octets of dickens.txt, as one source block without
    // sub-blocks.
    ReadOnlyMemory<byte> block = dickens.AsMemory(0, k * t);
    var information = new ObjectTransmissionInformation(block.Length, t);
    var encoder = new RaptorQEncoder(block, information);

    bool passed = true;
    int sourceMatched = 0;
    int repairMatched = 0;
    byte[] symbol = new byte[t];

    for (int i = 0; i < vector.Symbols.Count; i++)
    {
        VectorSymbol published = vector.Symbols[i];
        if (published.Esi != i)
        {
            Console.WriteLine(FormattableString.Invariant($"  FAILED: line {published.LineNumber} has ESI {published.Esi}, expected {i}."));
            return false;
        }

        encoder.WriteSymbol(0, published.Esi, symbol);

        if (published.Esi < k)
        {
            if (AsPrinted(symbol) == published.Payload)
            {
                sourceMatched++;
            }
            else if (passed)
            {
                passed = false;
                Console.WriteLine(FormattableString.Invariant($"  FAILED: source symbol ESI {published.Esi} differs from line {published.LineNumber}."));
            }
        }
        else
        {
            byte[] expected = Convert.FromHexString(published.Payload.Replace(" ", string.Empty, StringComparison.Ordinal));
            if (symbol.AsSpan().SequenceEqual(expected))
            {
                repairMatched++;
            }
            else if (passed)
            {
                passed = false;
                Console.WriteLine(FormattableString.Invariant($"  FAILED: repair symbol ESI {published.Esi} differs from line {published.LineNumber}."));
                Console.WriteLine($"    published: {published.Payload}");
                Console.WriteLine($"    produced : {Convert.ToHexString(symbol).ToLowerInvariant()}");
            }
        }
    }

    totals.Source += k;
    totals.SourceMatched += sourceMatched;
    totals.Repair += vector.RepairSymbols;
    totals.RepairMatched += repairMatched;
    Console.WriteLine(FormattableString.Invariant($"  encoding: {repairMatched} of {vector.RepairSymbols} repair symbols identical, {sourceMatched} of {k} source symbols identical as printed"));

    // Decode from the published symbols. Repair symbols come from the file's hexadecimal octets.
    // Source symbols are printed lossily, so where the repair symbols alone are too few, source
    // symbols are taken from dickens.txt, which check 1 has just compared with the printed ones.
    var decoder = new RaptorQDecoder(information);
    int repairUsed = 0;
    int sourceUsed = 0;
    for (int i = k; i < vector.Symbols.Count && !decoder.IsComplete; i++)
    {
        byte[] published = Convert.FromHexString(vector.Symbols[i].Payload.Replace(" ", string.Empty, StringComparison.Ordinal));
        decoder.AddSymbol(0, vector.Symbols[i].Esi, published);
        repairUsed++;
    }

    for (int esi = k - 1; esi >= 0 && !decoder.IsComplete; esi--)
    {
        decoder.AddSymbol(0, esi, block.Span.Slice(esi * t, t));
        sourceUsed++;
    }

    bool decoded = decoder.IsComplete && decoder.ToArray().AsSpan().SequenceEqual(block.Span);
    if (decoded)
    {
        totals.BlocksDecoded++;
        Console.WriteLine(FormattableString.Invariant($"  decoding: source block recovered exactly from {repairUsed} published repair symbols and {sourceUsed} source symbols"));
    }
    else
    {
        passed = false;
        Console.WriteLine("  FAILED: the decoder did not reproduce the source block.");
    }

    return passed;
}

// The vector files print a source symbol as text, one character per octet, with '.' in place of
// every octet outside printable ASCII.
static string AsPrinted(ReadOnlySpan<byte> symbol)
{
    return string.Create(symbol.Length, symbol.ToArray(), static (chars, octets) =>
    {
        for (int i = 0; i < chars.Length; i++)
        {
            byte value = octets[i];
            chars[i] = value >= 0x20 && value <= 0x7E ? (char)value : '.';
        }
    });
}

// The test data is kept in the "testdata" folder next to the solution file. It is not part of
// the repository.
static string LocateTestDataDirectory()
{
    for (string? directory = AppContext.BaseDirectory; directory is not null; directory = Path.GetDirectoryName(directory))
    {
        if (File.Exists(Path.Combine(directory, "RaptorQ.slnx")))
        {
            return Path.Combine(directory, "testdata");
        }
    }

    return Path.Combine(Directory.GetCurrentDirectory(), "testdata");
}

internal sealed class Totals
{
    public int Source;
    public int SourceMatched;
    public int Repair;
    public int RepairMatched;
    public int BlocksDecoded;
}

internal readonly record struct VectorSymbol(int Esi, string Payload, int LineNumber);

internal sealed class VectorFile
{
    private VectorFile(int sourceSymbols, int symbolSize, int repairSymbols, List<VectorSymbol> symbols)
    {
        SourceSymbols = sourceSymbols;
        SymbolSize = symbolSize;
        RepairSymbols = repairSymbols;
        Symbols = symbols;
    }

    public int SourceSymbols { get; }

    public int SymbolSize { get; }

    public int RepairSymbols { get; }

    public List<VectorSymbol> Symbols { get; }

    // A vector file has three header lines,
    //
    //   Number of Source Symbols = 32
    //   Symbol size = 246
    //   Number of Repair Symbol = 96
    //
    // and then one line per symbol:
    //
    //   esi: 0031 |sym| |<payload>|
    //
    // The header is authoritative; the K, N and T in the file names are not always the same.
    public static VectorFile Parse(string path)
    {
        const string PayloadStart = "|sym| |";

        int? sourceSymbols = null;
        int? symbolSize = null;
        int? repairSymbols = null;
        var symbols = new List<VectorSymbol>();

        int lineNumber = 0;
        foreach (string line in File.ReadLines(path))
        {
            lineNumber++;
            if (line.StartsWith("Number of Source Symbols", StringComparison.Ordinal))
            {
                sourceSymbols = HeaderValue(line);
            }
            else if (line.StartsWith("Symbol size", StringComparison.Ordinal))
            {
                symbolSize = HeaderValue(line);
            }
            else if (line.StartsWith("Number of Repair Symbol", StringComparison.Ordinal))
            {
                repairSymbols = HeaderValue(line);
            }
            else if (line.StartsWith("esi:", StringComparison.Ordinal))
            {
                int start = line.IndexOf(PayloadStart, StringComparison.Ordinal);
                int end = line.LastIndexOf('|');
                if (start < 0 || end < start + PayloadStart.Length)
                {
                    throw new FormatException(FormattableString.Invariant($"{path}({lineNumber}): not a symbol line."));
                }

                int esi = int.Parse(line.AsSpan(4, start - 4), NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture);
                symbols.Add(new VectorSymbol(esi, line.Substring(start + PayloadStart.Length, end - start - PayloadStart.Length), lineNumber));
            }
        }

        if (sourceSymbols is null || symbolSize is null || repairSymbols is null)
        {
            throw new FormatException($"{path}: the header does not give K, T and R.");
        }

        return new VectorFile(sourceSymbols.Value, symbolSize.Value, repairSymbols.Value, symbols);
    }

    private static int HeaderValue(string line)
    {
        return int.Parse(line.AsSpan(line.IndexOf('=') + 1), NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture);
    }
}
