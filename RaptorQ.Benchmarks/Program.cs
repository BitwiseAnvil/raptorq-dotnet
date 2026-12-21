using System.Diagnostics;
using System.Globalization;
using RaptorQ;

// Measures the library on this machine.
//
//   dotnet run --project RaptorQ.Benchmarks -c Release
//       Encoding and decoding speed for a range of block sizes.
//
//   dotnet run --project RaptorQ.Benchmarks -c Release -- packets
//       The cost per packet, for small groups of packets: producing one repair packet, preparing
//       a group before its first repair packet, and rebuilding a group after one packet was lost.
//
//   dotnet run --project RaptorQ.Benchmarks -c Release -- failure-rate <K> <trials>
//       How often the decoder fails with K, K + 1 and K + 2 randomly chosen symbols, for comparison
//       with the bounds of RFC 6330 section 5.8. Use a K from Table 2 of the RFC (10, 26, 101, ...)
//       so that there are no padding symbols.

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

if (args.Length == 3 && args[0] == "failure-rate")
{
    FailureRate(int.Parse(args[1]), int.Parse(args[2]));
    return 0;
}

if (args.Length == 1 && args[0] == "packets")
{
    PacketCosts();
    return 0;
}

if (args.Length != 0)
{
    Console.Error.WriteLine("Usage: RaptorQ.Benchmarks [packets | failure-rate <K> <trials>]");
    return 1;
}

Speed();
return 0;

static void Speed()
{
    Console.WriteLine($"{Environment.ProcessorCount} logical processors, .NET {Environment.Version}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
    Console.WriteLine("One source block per row, single thread, best of 5 runs. MB = 1,000,000 octets.");
    Console.WriteLine();
    Console.WriteLine("| K (symbols) | T (octets) | Block | Prepare encoder | Repair symbols | Decode, 10% loss | Decode, repair only |");
    Console.WriteLine("|---:|---:|---:|---:|---:|---:|---:|");

    (int K, int T)[] cases =
    {
        (10, 1280), (100, 1280), (1000, 1280), (10000, 1280), (56403, 1280),
        (1000, 64), (10000, 64), (56403, 64),
    };

    foreach ((int k, int t) in cases)
    {
        byte[] data = new byte[k * t];
        new Random(k + t).NextBytes(data);
        var information = new ObjectTransmissionInformation(data.Length, t);
        double megabytes = data.Length / 1e6;
        byte[] symbol = new byte[t];

        // Preparing the encoder: the time to the first repair symbol, which computes the block's
        // intermediate symbols.
        double prepare = Best(() =>
        {
            var encoder = new RaptorQEncoder(data, information);
            var clock = Stopwatch.StartNew();
            encoder.WriteSymbol(0, k, symbol);
            return clock.Elapsed.TotalSeconds;
        });

        var prepared = new RaptorQEncoder(data, information);
        prepared.WriteSymbol(0, k, symbol);

        // Producing repair symbols once the encoder is prepared.
        int repairCount = Math.Max(k, 2000);
        double repair = Best(() =>
        {
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < repairCount; i++)
            {
                prepared.WriteSymbol(0, k + i, symbol);
            }

            return clock.Elapsed.TotalSeconds;
        });

        // Decoding with every tenth source symbol lost and replaced by a repair symbol, and decoding
        // from repair symbols alone. The symbols are produced beforehand; only the decoder is timed.
        double lossy = Best(() => Decode(prepared, information, k, t, esi => esi % 10 != 0));
        double repairOnly = Best(() => Decode(prepared, information, k, t, _ => false));

        Console.WriteLine(
            $"| {k:N0} | {t:N0} | {megabytes:F2} MB | {prepare * 1000:F1} ms ({megabytes / prepare:F0} MB/s) | {repairCount * t / 1e6 / repair:F0} MB/s | {lossy * 1000:F1} ms ({megabytes / lossy:F0} MB/s) | {repairOnly * 1000:F1} ms ({megabytes / repairOnly:F0} MB/s) |");
    }
}

static void PacketCosts()
{
    const int T = 1280;
    static double Microseconds(long ticks) => ticks * 1e6 / Stopwatch.Frequency;
    int[] groups = { 10, 20, 50, 100, 1000 };

    Console.WriteLine("Packets of 1,280 octets, one thread, median of many runs. Times in microseconds.");
    Console.WriteLine();
    Console.WriteLine("| Packets in the group | Prepare the group | One repair packet | One source packet | Rebuild after 1 lost |");
    Console.WriteLine("|---:|---:|---:|---:|---:|");

    // The first pass only warms up the runtime's compiler; the second is reported.
    for (int pass = 0; pass < 2; pass++)
    {
        foreach (int k in groups)
        {
            byte[] data = new byte[k * T];
            new Random(k).NextBytes(data);
            var information = new ObjectTransmissionInformation(data.Length, T, 1, 1, 4);
            byte[] symbol = new byte[T];
            int runs = k <= 100 ? 6000 : 600;

            double[] prepare = new double[runs];
            for (int i = 0; i < runs; i++)
            {
                long start = Stopwatch.GetTimestamp();
                var fresh = new RaptorQEncoder(data, information);
                fresh.WriteSymbol(0, k, symbol);
                prepare[i] = Microseconds(Stopwatch.GetTimestamp() - start);
            }

            var encoder = new RaptorQEncoder(data, information);
            encoder.WriteSymbol(0, k, symbol);

            const int Count = 400_000;
            long begin = Stopwatch.GetTimestamp();
            for (int i = 0; i < Count; i++)
            {
                encoder.WriteSymbol(0, k + (i & 1023), symbol);
            }

            double repair = Microseconds(Stopwatch.GetTimestamp() - begin) / Count;

            begin = Stopwatch.GetTimestamp();
            for (int i = 0; i < Count; i++)
            {
                encoder.WriteSymbol(0, i % k, symbol);
            }

            double source = Microseconds(Stopwatch.GetTimestamp() - begin) / Count;

            byte[][] packets = new byte[k + 4][];
            for (int i = 0; i < packets.Length; i++)
            {
                packets[i] = new byte[T];
                encoder.WriteSymbol(0, i, packets[i]);
            }

            // The first source packet is lost; repair packets arrive until the group is rebuilt.
            double[] rebuild = new double[runs];
            for (int r = 0; r < runs; r++)
            {
                var decoder = new RaptorQDecoder(information);
                for (int j = 1; j < k; j++)
                {
                    decoder.AddSymbol(0, j, packets[j]);
                }

                long start = Stopwatch.GetTimestamp();
                for (int next = k; !decoder.IsComplete; next++)
                {
                    decoder.AddSymbol(0, next, packets[next]);
                }

                rebuild[r] = Microseconds(Stopwatch.GetTimestamp() - start);
            }

            if (pass == 1)
            {
                Array.Sort(prepare);
                Array.Sort(rebuild);
                Console.WriteLine($"| {k:N0} | {prepare[runs / 2]:F1} | {repair:F2} | {source:F2} | {rebuild[runs / 2]:F1} |");
            }
        }
    }
}

static double Decode(RaptorQEncoder encoder, ObjectTransmissionInformation information, int k, int t, Func<int, bool> keepSource)
{
    var esis = new List<int>();
    for (int esi = 0; esi < k; esi++)
    {
        if (keepSource(esi))
        {
            esis.Add(esi);
        }
    }

    // A few more than K symbols in total, in case the first K do not suffice.
    for (int esi = k; esis.Count < k + 4; esi++)
    {
        esis.Add(esi);
    }

    byte[] symbols = new byte[esis.Count * t];
    for (int i = 0; i < esis.Count; i++)
    {
        encoder.WriteSymbol(0, esis[i], symbols.AsSpan(i * t, t));
    }

    var decoder = new RaptorQDecoder(information);
    var clock = Stopwatch.StartNew();
    for (int i = 0; i < esis.Count && !decoder.IsComplete; i++)
    {
        decoder.AddSymbol(0, esis[i], symbols.AsSpan(i * t, t));
    }

    double seconds = clock.Elapsed.TotalSeconds;
    if (!decoder.IsComplete)
    {
        throw new InvalidOperationException("The block was not recovered.");
    }

    return seconds;
}

static double Best(Func<double> run)
{
    double best = double.MaxValue;
    for (int i = 0; i < 5; i++)
    {
        best = Math.Min(best, run());
    }

    return best;
}

static void FailureRate(int k, int trials)
{
    const int T = 4;
    byte[] data = new byte[k * T];
    new Random(k).NextBytes(data);
    var information = new ObjectTransmissionInformation(data.Length, T, 1, 1, 4);
    var encoder = new RaptorQEncoder(data, information);
    var random = new Random(k + trials);
    var chosen = new HashSet<int>();
    byte[] symbol = new byte[T];
    long[] failures = new long[3];
    var clock = Stopwatch.StartNew();

    for (int trial = 0; trial < trials; trial++)
    {
        var decoder = new RaptorQDecoder(information);
        chosen.Clear();
        int received = 0;
        while (!decoder.IsComplete && received < k + 2)
        {
            int esi = random.Next(PayloadId.MaxEncodingSymbolId + 1);
            if (!chosen.Add(esi))
            {
                continue;
            }

            encoder.WriteSymbol(0, esi, symbol);
            decoder.AddSymbol(0, esi, symbol);
            received++;
            if (received >= k && !decoder.IsComplete)
            {
                failures[received - k]++;
            }
        }
    }

    Console.WriteLine($"K = {k}, {trials:N0} trials, {clock.Elapsed.TotalSeconds:F1} s");
    Console.WriteLine($"  not recovered from K     symbols: {failures[0]:N0}  (1 in {Ratio(trials, failures[0])}; RFC 6330 allows 1 in 100)");
    Console.WriteLine($"  not recovered from K + 1 symbols: {failures[1]:N0}  (1 in {Ratio(trials, failures[1])}; RFC 6330 allows 1 in 10,000)");
    Console.WriteLine($"  not recovered from K + 2 symbols: {failures[2]:N0}  (1 in {Ratio(trials, failures[2])}; RFC 6330 allows 1 in 1,000,000)");
}

static string Ratio(long trials, long failures)
{
    return failures == 0 ? $"more than {trials:N0}" : $"{(double)trials / failures:N0}";
}
