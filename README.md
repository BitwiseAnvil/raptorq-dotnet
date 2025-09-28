# RaptorQ-CSharp

RaptorQ-CSharp provides a production-quality encoder and decoder for the RaptorQ forward error correction scheme defined in RFC 6330 with errata 5548 applied. The implementation centers on `RaptorQ_Version1`, a single-file engine that exposes the `IFountain` API without introducing post-initialization allocations or locks inside the encode/decode hot paths.

## Repository Layout
- `RaptorQ/` – core library containing `RaptorQ_Version1.cs` and the public API surface.
- `RaptorQ.Tests/` – unit, property, and soak tests validating RFC 6330 semantics, pooling correctness, and decoder robustness.
- `RaptorQ.Runner/` – telemetry harness that exercises the engine in A/B perf modes and reports throughput statistics.
- `AGENTS.md`, `IMPLEMENTATION_PLAN.md`, `IMPLEMENTATION_CHECKLIST.md` – governing documents for scope, ownership, and readiness gates.

## Non-Negotiable Guarantees
- `PublicAPI.cs` defines the stable surface area and must remain unchanged by feature work.
- `RaptorQ_Version1.cs` stays as a single compilation unit while delivering portable Vector512-first SIMD paths that walk down through 256/128/64/32/16/8/4/2/1 widths without runtime probes.
- Encoder and decoder instances allocate only during their respective `Initialize` calls; once initialized, hot paths execute allocation-free and lock-free.
- The public `IFountain` facade manages growable object pools for encoders and decoders, ensuring reuse without introducing contention inside the data plane.
- Conformance is measured against the authoritative text `Rfc6330 with errata 5548.txt` checked into the repository root.

## Building the Library and Tests
```powershell
pwsh> Set-Location C:\Development\RaptorQ-CSharp
pwsh> dotnet build RaptorQ\RaptorQ.csproj -c Release
pwsh> dotnet test RaptorQ.Tests\RaptorQ.Tests.csproj -c Release
```
The test suite covers tuple generation, degree sampling, header layout, systematic sequencing, decoder state transitions, pooling soak scenarios, and encode/decode round-trips.

## Using the Fountain API
```csharp
using RaptorQ;

byte[] message = GetPayload();
var layout = new FountainHeaderLayout(version: 1, includeObjectId: true, includeOtiId: true, includeSequence: true, fpiIsRfc32: true, otiInlineBytes: 8);
var encoderOptions = new FountainEncoderOptions(packetSize: 1280, layout, emitOtiInBand: true, otiRepeatCount: 1, deterministicSchedule: true);
var decoderOptions = new FountainDecoderOptions(packetSize: 1280, layout);

var fountain = new RaptorQ_Version1();
var encoder = fountain.RentEncoder(maxObjectBytes: message.Length, encoderOptions);
var descriptor = encoder.BeginObject(objectId: 0x1234u, message);

int k = (int)((descriptor.ObjectLength + descriptor.SymbolSize - 1) / descriptor.SymbolSize);
var packets = new byte[k][];
for (int i = 0; i < k; i++)
{
    var packet = new byte[encoderOptions.PacketSize];
    encoder.TryWriteNextPacket(packet, out _);
    packets[i] = packet;
}

var decoder = fountain.RentDecoder(maxObjectBytes: (int)descriptor.ObjectLength, decoderOptions);
decoder.BeginObject(0x1234u, descriptor);
foreach (var packet in packets)
{
    if (decoder.Ingest(packet, out _) == DecodeAccept.Completed)
    {
        break;
    }
}

if (decoder.IsComplete)
{
    ReadOnlySpan<byte> recovered = decoder.GetObjectSpan();
    // recovered matches source bytes (trimmed to descriptor.ObjectLength)
}

fountain.ReturnEncoder(encoder);
fountain.ReturnDecoder(decoder);
```
Encoders and decoders are single-thread owned between `Rent*` and `Return*`. Call `Reset()` on a decoder before reuse if you keep a reference beyond the pooling helpers.

## RaptorQ.Runner Telemetry Harness
Run the telemetry harness to collect throughput measurements for both perf modes:
```powershell
pwsh> dotnet run --project RaptorQ.Runner\RaptorQ.Runner.csproj -c Release -- \
      --mode A --sizes 64k,128k,256k,512k,1024k --packet-size 1280 --runs 5 --warmup 1
```
Use `--mode B` to exercise the optimized path, or set `RAPTORQ_PERF_MODE=A|B` in the environment. Helpful switches:
- `--csv path.csv` – write the per-phase medians to a CSV file.
- `--pin true` – pin the worker thread to the first logical processor and elevate priority.
- `--disable-simd true` – force scalar execution (useful for correctness investigations).
- `--gc-no-region true` – request `GC.TryStartNoGCRegion` during timed runs.

Each run prints a table with rows for `Encode.Systematic`, `Encode.Repair`, `Decode.SystematicIngest`, `Decode.RepairIngest`, and `Decode.Solve`. Columns include mode, message size, symbol size, packet counts, payload and packet throughput (Mbps), and median nanoseconds per packet. The harness validates that every decoded object matches the original payload and aborts if a mismatch occurs.

## Performance and A/B Expectations
Perf mode `A_Baseline` exercises the portable GF(256) table-multiply implementation. Perf mode `B_Optimized` enables the enhanced SIMD walkdown and nibble-LUT shuffle path when wired up. CI captures medians for both modes and rejects regressions where the optimized path fails to meet or exceed the baseline on key kernels.

## Conformance and Robustness
- Tuple generator parameters `(J, S, H, W, K', P, P1, B, U)` derive directly from RFC tables.
- Degree distributions, LDPC/HDPC matrices, and payload IDs follow the ordering and bit layout mandated by RFC 6330 with errata 5548.
- Decoder ingest uses an open-addressing dedup set sized at least `2 × K'` to avoid collisions and keep ingest order agnostic.
- Fuzz and soak tests (see `DecoderDedupSetTests` and `PoolingSoakTests`) ensure duplicate handling, header validation, and pooling hygiene remain correct under stress.

## Getting Involved
Before changing code, review `AGENTS.md` for ownership boundaries and `IMPLEMENTATION_PLAN.md` for the current roadmap. Track progress through `IMPLEMENTATION_CHECKLIST.md`; all boxes must be ticked with attached evidence (perf CSVs, allocation traces, disassembly diffs) before merging.
