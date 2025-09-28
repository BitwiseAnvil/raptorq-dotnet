# IMPLEMENTATION_PLAN.md

> **Scope**: Wire up `RaptorQ_Version1` as the `IFountain` implementation with a growable pool, keep internals lock‑less & allocation‑free after `Initialize`, and deliver a **portable, Vector512‑first** optimization plan for hot paths. Produce a **`RaptorQ.Runner` console** that measures A/B throughput at **PacketSize = 1280 bytes** for message sizes **64k, 128k, 256k, 512k, 1024k**, emitting a **payload-throughput matrix** with message sizes as columns and encode/decode (source/repair) totals as rows. `PublicAPI.cs` and `Rfc6330Tables.cs` remain unmodified.

---

## 0) Ground Rules & Target Runtime

- Target: .NET 8/9.  
- **Do not** touch `PublicAPI.cs`.  
- Keep `RaptorQ_Version1.cs` as **one** compiled file.  
- The pool is allowed to allocate (growth). **All other allocations happen only in `Initialize` of enc/dec.**  
- **RFC 6330 + Errata conformance** is required; Z=1 profile for now.  
- **SIMD policy**: Vector512‑first walkdown (512→256→128→64→32→16→8→4→2→1) with no `IsSupported` checks; the JIT lowers to best ISA.  

---

## 1) Public API & Pooling (already implemented)

- `RaptorQ_Version1` implements `IFountain` with internal `ConcurrentQueue<FountainEncoderV1/DecoderV1>`.  
- `Rent*` creates or dequeues, then calls `Initialize(...)`; `Return*` enqueues (decoder calls `Reset()` first).  
- Instances are single‑thread owned between `Rent` and `Return`.

---

## 2) SIMD & Hot Paths (portable)

- `Simd.Xor/Copy/Clear/MulAddByConst/MulInPlace` already follow the **Vector512-first** pattern and a **64 KiB** GF(256) multiply table.  
- **B‑mode** will add nibble‑LUT shuffle for multiply‑by‑constant and/or tuned unrolled loops for solver row ops.  
- Global toggle: `RaptorQ_Version1.SetSimdEnabled(true|false)` remains for test isolation.

---

## 3) **RaptorQ.Runner** Console (A/B throughput harness)

### 3.1 Project
- Add new project: `RaptorQ.Runner` (Console, net9.0) to `RaptorQ.sln`; reference `RaptorQ`.  
- No changes to `RaptorQ` assembly public types.

### 3.2 Defaults & CLI
- **Defaults**: `--packet-size 1280`, `--sizes 64k,128k,256k,512k,1024k`, `--runs 5`, `--warmup 1`, `--mode A` (or env `RAPTORQ_PERF_MODE`).  
- Optional: `--csv results.csv`, `--pin true`, `--disable-simd false`, `--gc-no-region false`.

**CLI sketch**:
```
dotnet run -c Release --project RaptorQ.Runner -- \
  --mode A --packet-size 1280 --sizes 64k,128k,256k,512k,1024k \
  --runs 5 --warmup 1 --csv perf.csv
```

### 3.3 Header layout & symbol size
- Use `var layout = new FountainHeaderLayout(version: 1, includeObjectId: true, includeOtiId: true, includeSequence: true, fpiIsRfc32: true, otiInlineBytes: 8);`  
- **SymbolSize `T`** = `packetSize - layout.FixedHeaderBytes`. For the above layout and `PacketSize=1280`, `T = 1280 - 22 = 1258` bytes.

### 3.4 Measurement Policy
- **Stopwatch**: high‑res timestamps; warm‑up iteration per size and mode, excluded from stats.  
- **Affinity/Priority** (optional): pin the process to one P‑core; set High priority.  
- **GC**: Pre‑allocate buffers; optionally `GC.TryStartNoGCRegion(totalBytes)` during timed loops; `GC.EndNoGCRegion()` after.  
- **Throughput**:  
  - *Payload Mbps* = `(payloadBytes / elapsedSeconds) * 8 / 1_000_000`.  
  - *Packet Mbps*  = `((payloadBytes + headerBytesPerPacket*packets) / elapsedSeconds) * 8 / 1_000_000`.  
  - Report both; Payload is the primary metric.

### 3.5 Phases per message size
For each message size `M` and perf mode `{A,B}`:

1) **Encode.Systematic**  
   - Rent encoder; `descriptor = enc.BeginObject(objectId, srcBytes)` with `Systematic=true`.  
   - Emit exactly **K** packets (the first `K` ESIs are systematic).  
   - Time only the `TryWriteNextPacket` loop (copy to a preallocated array).  
   - Count payload bytes = `K*T`; packet bytes = `K*packetSize`.

2) **Encode.Repair**  
   - Continue emitting **R = K** repair packets (or configurable). The encoder auto‑increments ESI beyond `K`.  
   - Time as above. Bytes = `R*T` (payload).

3) **Decode.SystematicIngest**  
   - Rent decoder; Begin via inline OTI or `BeginObject(objectId, descriptor)`.  
   - Ingest only the **K systematic packets** (no decode completion expected).  
   - Time `decoder.Ingest` loop only. Bytes = `K*T`.

4) **Decode.RepairIngest + Solve**  
   - Continue ingesting **repair** packets until `decoder.IsComplete` turns true (typically at `K'` unique ESIs).  
   - Split timing into two parts:  
     a) `Ingest` time for the additional packets.  
     b) Final `Solve` time (measure the delta between the last `Ingest` call that completes and accessing `decoder.GetObjectSpan()` / completion flag).  
   - Verify **decoded bytes equal original**; record solve latency separately.

5) **Correctness**  
   - Compare `decoder.GetObjectSpan()` to `srcBytes.AsSpan(0, F)` and report mismatch (abort).

### 3.6 Output
- Console matrix uses message sizes as columns and rows for `Encode Source (Mbps)`, `Decode Source (Mbps)`, `Encode Repair (Mbps)`, `Decode Repair (Mbps)`.
- Payload Mbps medians populate the matrix; CSV retains per-phase data (`Mode, SizeKiB, SymbolSize, Phase, Packets, Bytes, Payload_Mbps, Packet_Mbps, Median_ns_per_packet`).

### 3.7 Object & Buffer Management
- Pre‑allocate: source buffer `M` bytes; packet arrays `packets * packetSize`; id arrays; decoded buffer.  
- Reuse arrays across runs; **no allocations** occur in encode/decode after `Initialize`.  
- Use the **object pool**: `RentEncoder/ReturnEncoder`, `RentDecoder/ReturnDecoder` for each run.

### 3.8 Switch Mode (A/B)
- Expose internal static `PerfMode Current` in `RaptorQ_Version1` (single file), or reuse existing indirections.  
- Runner sets mode via internal call (friend assembly) or via an exposed `RaptorQ_Version1.SetSimdEnabled` plus an internal perf flag compiled into the single file (preferred: runtime enum inside `RaptorQ_Version1` gated by `InternalsVisibleTo("RaptorQ.Runner")`).  
- **No public API changes.**

### 3.9 Pseudocode (Program.cs)
```csharp
var sizes = ParseSizes("64k,128k,256k,512k,1024k");
int packetSize = 1280;
var layout = new FountainHeaderLayout(version: 1, includeObjectId: true, includeOtiId: true, includeSequence: true, fpiIsRfc32: true, otiInlineBytes: 8);
int header = layout.FixedHeaderBytes;
int T = packetSize - header;

var encOpt = new FountainEncoderOptions(packetSize, layout, emitOtiInBand: true, otiRepeatCount: 1, deterministicSchedule: true, randomSeed: 0x1234UL);
var decOpt = new FountainDecoderOptions(packetSize, layout, requireOtiOutOfBand: false);

var rq = new RaptorQ_Version1();
foreach (var M in sizes)
{
    var src = new byte[M]; FillDeterministic(src);
    using var scope = new NoGcScope(); // optional

    // Encode systematic K
    var enc = rq.RentEncoder(M, encOpt);
    var desc = enc.BeginObject(objectId: 42u, src);
    int K = (M + T - 1) / T;

    var sysPkts = RentPacketArray(K, packetSize);
    var sw = Stopwatch.StartNew();
    for (int i = 0; i < K; i++)
        enc.TryWriteNextPacket(sysPkts[i], out _);
    sw.Stop();
    Report("Encode.Systematic", ...);

    // Encode repair R
    var R = K;
    var repPkts = RentPacketArray(R, packetSize);
    sw.Restart();
    for (int i = 0; i < R; i++)
        enc.TryWriteNextPacket(repPkts[i], out _);
    sw.Stop();
    Report("Encode.Repair", ...);
    rq.ReturnEncoder(enc);

    // Decode systematic ingest
    var dec = rq.RentDecoder(M, decOpt);
    var swIngest = Stopwatch.StartNew();
    for (int i = 0; i < K; i++)
        dec.Ingest(sysPkts[i], out _);
    swIngest.Stop();
    Report("Decode.SystematicIngest", ...);

    // Decode repair ingest + solve
    bool completed = false;
    swIngest.Restart();
    for (int i = 0; i < R && !completed; i++)
        completed = dec.Ingest(repPkts[i], out _) == DecodeAccept.Completed;
    swIngest.Stop();

    var solved = dec.IsComplete;
    var decoded = dec.GetObjectSpan();
    AssertEqual(src.AsSpan(0, desc.ObjectLength), decoded);
    Report("Decode.RepairIngest", ...); // ingest time
    Report("Decode.Solve", ...);        // (swSolve if separated), else 0
    rq.ReturnDecoder(dec);
}
```

---

## 4) A/B Design & Analysis

- **A**: current GF(256) multiply‑table path + portable SIMD walkdown.  
- **B**: enhancements such as nibble‑LUT shuffle (`Shuffle`‑based), row‑op unrolling, and tuned elimination order while preserving RFC correctness.  
- Report medians; gate merges on “B ≥ A” for at least one hot path without unacceptable regressions elsewhere.

---

## 5) Correctness & Conformance

- Leverage existing unit tests (`RaptorQ.Tests`) for tuple generator, LDPC/HDPC layouts, header conformance.  
- Add property tests: encode→lossless decode for several `F` and `T` combinations (payload equals original bytes trimmed to `F`).  
- Future: import authoritative vectors; mark deviations.

---

## 6) Performance Hygiene (portable)

- Avoid branches in hot loops; precompute GF tables in `Initialize`; prevent bounds‑check storms via `Unsafe`.  
- Keep row/column swaps using XOR‑swap with SIMD.  
- Ensure streaming memory order; unroll small tails (4/2/1).  
- Maintain **lock‑less** encode/decode; pool only on rent/return.  

---

## 7) Deliverables

- `RaptorQ.Runner` console with required metrics & CSV output.  
- `AGENTS.md`, `IMPLEMENTATION_PLAN.md`, `IMPLEMENTATION_CHECKLIST.md` at repo root.  
- CI job that builds Runner, executes small matrix of sizes/modes, uploads CSV artifact.

