using RaptorQ;

// Cross-check against another implementation: the Rust `raptorq` crate by Christopher Berner.
//
//   dotnet run --project RaptorQ.Interop -c Release -- export interop/data
//   cargo run --release --manifest-path interop/rust/Cargo.toml -- interop/data
//   dotnet run --project RaptorQ.Interop -c Release -- import interop/data
//
// "export" writes, for each case below, the object, its transmission information and every packet
// this library produces. The Rust program encodes the same object with the Rust crate and compares
// every packet, decodes the object from this library's repair packets alone, and writes its own
// repair packets. "import" then decodes each object from the Rust repair packets alone.

if (args.Length != 2 || (args[0] != "export" && args[0] != "import"))
{
    Console.Error.WriteLine("Usage: RaptorQ.Interop export|import <directory>");
    return 2;
}

string mode = args[0];
string dir = args[1];

// F, T, Z, N, Al, repair symbols per block
(long F, int T, int Z, int N, int Al, int R)[] cases =
{
    (1, 4, 1, 1, 1, 30),                 // K = 1
    (9 * 16, 16, 1, 1, 4, 30),           // K = 9, below the smallest row of Table 2
    (10 * 16, 16, 1, 1, 4, 30),          // K = 10
    (11 * 16 - 5, 16, 1, 1, 4, 30),      // K = 11, padded
    (101 * 64, 64, 1, 1, 4, 150),
    (1000 * 64 - 17, 64, 1, 1, 4, 1100),
    (5000 * 32, 32, 1, 1, 4, 5200),
    (8192 * 32, 32, 1, 1, 4, 8300),      // the size of the largest Qualcomm vector
    (30000 * 8, 8, 1, 1, 4, 30100),
    (49978 * 8, 8, 1, 1, 4, 50100),      // the last row the old table had
    (50000 * 8, 8, 1, 1, 4, 50600),      // needs a row the old table lacked
    (56403 * 8, 8, 1, 1, 4, 56500),      // the largest block the RFC allows
    (100_000, 64, 3, 1, 4, 600),         // several source blocks
    (100_001, 64, 7, 1, 4, 300),         // blocks of two sizes, padded
    (300 * 4, 4, 255, 1, 1, 20),         // 255 blocks
    (100_000, 64, 1, 4, 4, 1700),        // sub-blocks
    (99_999, 60, 5, 7, 2, 400),          // blocks and sub-blocks of two sizes each
    (200_000, 1280, 1, 1, 4, 200),
    (56403L * 3 * 16 + 5, 16, 4, 1, 4, 43000), // four large blocks
};

if (mode == "export")
{
    Directory.CreateDirectory(dir);
    File.WriteAllText(Path.Combine(dir, "cases.txt"), cases.Length.ToString());
    for (int i = 0; i < cases.Length; i++)
    {
        var c = cases[i];
        byte[] data = new byte[c.F];
        new Random(1000 + i).NextBytes(data);
        var info = new ObjectTransmissionInformation(c.F, c.T, c.Z, c.N, c.Al);
        var encoder = new RaptorQEncoder(data, info);
        using var all = new MemoryStream();
        using var repair = new MemoryStream();
        byte[] packet = new byte[4 + c.T];
        for (int sbn = 0; sbn < encoder.SourceBlockCount; sbn++)
        {
            int k = encoder.GetSourceSymbolCount(sbn);
            for (int esi = 0; esi < k + c.R; esi++)
            {
                encoder.WritePacket(sbn, esi, packet);
                all.Write(packet);
                if (esi >= k) repair.Write(packet);
            }
        }
        File.WriteAllBytes(Path.Combine(dir, $"case_{i}.oti"), info.ToArray());
        File.WriteAllBytes(Path.Combine(dir, $"case_{i}.data"), data);
        File.WriteAllBytes(Path.Combine(dir, $"case_{i}.cs.pkts"), all.ToArray());
        File.WriteAllBytes(Path.Combine(dir, $"case_{i}.cs.repair.pkts"), repair.ToArray());
        File.WriteAllText(Path.Combine(dir, $"case_{i}.repair"), c.R.ToString());
    }
    Console.WriteLine($"exported {cases.Length} cases");
    return 0;
}

// import: decode each case from the Rust crate's repair packets only.
bool allOk = true;
for (int i = 0; i < cases.Length; i++)
{
    var c = cases[i];
    byte[] data = File.ReadAllBytes(Path.Combine(dir, $"case_{i}.data"));
    byte[] rust = File.ReadAllBytes(Path.Combine(dir, $"case_{i}.rust.repair.pkts"));
    var decoder = new RaptorQDecoder(ObjectTransmissionInformation.Parse(File.ReadAllBytes(Path.Combine(dir, $"case_{i}.oti"))));
    int len = 4 + c.T, used = 0;
    for (int o = 0; o + len <= rust.Length && !decoder.IsComplete; o += len) { decoder.AddPacket(rust.AsSpan(o, len)); used++; }
    bool ok = decoder.IsComplete && decoder.ToArray().AsSpan().SequenceEqual(data);
    allOk &= ok;
    Console.WriteLine($"case {i}: cs_decodes_rust_repair={ok} packets_used={used}");
}
Console.WriteLine(allOk ? "C# SIDE: ALL OK" : "C# SIDE: FAILURES");
return allOk ? 0 : 1;
