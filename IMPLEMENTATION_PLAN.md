# IMPLEMENTATION_PLAN.md

> **Scope**: Keep `RaptorQ_Version1` as the single‑file, SIMD‑first engine we iterate on; prove correctness and
> speedups, then **manually promote** to `RaptorQ_Version2`. Deliver two **argument‑free**, top‑level consoles:
> **Runner** (V1 vs V2 throughput) and **TestVectorVerifier** (validates Doc/TestVector_*.txt).  
> **Ground rules**: `PublicAPI.cs` frozen, `Doc/` immutable, zero post‑`Initialize` allocations, lock‑less hot paths.
> **Environment Variables & Argments**: Do not implement them, never use them, hard code defaults instead. Remove them if the exists.

---

## 0) Targets & invariants

- **Runtime**: .NET 9.  
- **Profiles**: Z=1 (single source block) to keep `T` constant for MTU‑friendly packetization.  
- **SIMD**: Vector512‑first walkdown (512→256→128→64→32→16→8→4→2→1), no `IsSupported` checks; the JIT lowers safely.  
- **OTI & headers**: Inline OTI (8 bytes: `F,T,Z,Al`) may appear on early packets; **FEC Payload ID** is RFC 6330 (SBN:8, ESI:24).  
- **Docs**: `Doc/` (RFC, dickens, vectors, instructions) is read‑only; tools never modify these files.

---

## 1) Public API & pooling

- `IFountain` + pools live in the library. Pools may **grow**; Encoder/Decoder hot paths are allocation‑free after `Initialize`.  
- `FountainDescriptor` holds `{F,T,Z,Al}` + CRC32C fingerprint to sanity‑check OTI.  
- `FountainHeaderLayout` defines all fixed header fields (version, flags, ids, FPI, inline OTI bytes).

---

## 2) SIMD & hot‑path plan (V1)

**Kernels** to (re‑)implement or harden with the 512‑walkdown + scalar tails:
- `Simd.Xor/Copy/Clear` (done; re‑audit alignment/tails).
- `Simd.MulInPlace` (GF(256) mul by const) and `Simd.MulAddByConst` (fused multiply‑add).

**Proposals**
1) **Nibble‑LUT shuffle** multiply‑by‑constant path (decreases table traffic vs 64 KiB row lookups on some CPUs).  
2) **Row‑op unroll** for solver: unroll small, cache‑resident loops; hoist `factor==1` to pure XOR.  
3) **Pivot heuristic** tuning: choose minimum weight, prefer non‑HDPC rows on ties to reduce fill‑in.  
4) **Dedup set** micro‑tuning: improve hash mixing and probe step; keep size ≥ 2×K′ (power‑of‑two).  
5) **Bounds‑check control**: use `Unsafe` where necessary; validate with disassembly diffs.

**Validation**:
- Bit‑for‑bit output matches baseline; EventPipe confirms **no allocations** after `Initialize`.  
- Runner shows median throughput wins on at least one hot path; no regressions elsewhere.

---

## 3) Runner (V1 vs V2 comparison) — argument‑free

**Project**: `RaptorQ.Runner` (single file `Program.cs`, top‑level).  
**Behavior**: No CLI. Defaults are compiled in; Environment variables are not allowed.

**Defaults**:
- `PacketSize=1280`  
- Sizes: `64 KiB, 128 KiB, 256 KiB, 512 KiB, 1024 KiB`  
- `Runs=5`, `Warmup=1`  
- Header profile: Version=1, include ObjectId, OtiId, Sequence, RFC FPI, Inline OTI (8 bytes).

**Procedure** for each size and **engine ∈ {V1,V2}**:
 - **Encode Source** The speed of generating the original source packets from the source data.
 - **Decode Source** The speed of reconstructing the original data when all source packets are received (simulating a no-loss scenario).
 - **Encode Repair** The speed of generating redundant repair packets.
 - **Decode Repair** The speed of reconstructing the original data using only repair packets (simulating a total loss of the original source packets).
5. **Correctness**: verify recovered bytes equal original (trimmed to `F`). On mismatch → print diff + non‑zero exit.

**Output**:
- Console matrix:
-       PacketSize: 1280 bytes | SymbolSize: 1254 bytes
        Runs: 5 | Warmup: 1

        | Phase                  | Version |   64 KB  |  128 KB  |  256 KB  |  512 KB  |  1024 KB  |
        |------------------------|:-------:|---------:|---------:|---------:|---------:|----------:|
        | Encode Source (Mbps)   | V1      |  42,198  |  40,052  |  43,527  |  41,742  |   37,823  |
        | Encode Source (Mbps)   | V2      |  42,198  |  40,052  |  43,527  |  41,742  |   37,823  |
        |------------------------|:-------:|---------:|---------:|---------:|---------:|----------:|
        | Decode Source (Mbps)   | V1      |  87,163  |  88,518  |  72,396  |  46,913  |  104,438  |
        | Decode Source (Mbps)   | V2      |  87,163  |  88,518  |  72,396  |  46,913  |  104,438  |
        |------------------------|:-------:|---------:|---------:|---------:|---------:|----------:|
        | Encode Repair (Mbps)   | V1      |  39,679  |  40,670  |  46,920  |  43,786  |   40,214  |
        | Encode Repair (Mbps)   | V2      |  39,679  |  40,670  |  46,920  |  43,786  |   40,214  |
        |------------------------|:-------:|---------:|---------:|---------:|---------:|----------:|
        | Decode Repair (Mbps)   | V1      |   10.78  |   12.62  |    4.58  |    3.08  |     0.51  |
        | Decode Repair (Mbps)   | V2      |   10.78  |   12.62  |    4.58  |    3.08  |     0.51  |
        
**Hygiene**:
- Pin thread (best‑effort), optional `GC.TryStartNoGCRegion` during timed sections.  
- Pre‑allocate buffers and reuse; **no allocations** in DUT after `Initialize`.

**Pseudocode** (top‑level, no args):

```csharp
var sizes = new[]{64*1024,128*1024,256*1024,512*1024,1024*1024};
const int PacketSize = 1280;
var layout = new FountainHeaderLayout(version:1, includeObjectId:true, includeOtiId:true, includeSequence:true, fpiIsRfc32:true, otiInlineBytes:8);
var encOpt = new FountainOptions(maxObjectBytes: MaxObjectBytes, packetSize: PacketSize, layout, emitOtiInBand:true, otiRepeatCount:1, deterministicSchedule:true, randomSeed:0x1234UL, requireOtiOutOfBand:false);
var decOpt = new FountainOptions(maxObjectBytes: MaxObjectBytes, packetSize: PacketSize, layout, emitOtiInBand:true, otiRepeatCount:1, deterministicSchedule:true, randomSeed:0x1234UL, requireOtiOutOfBand:false);
foreach (var engine in new IFountain[]{ new RaptorQ_Version1(), new RaptorQ_Version2() })
  MeasureAll(engine, sizes, encOpt, decOpt);
PrintMatrixAndWriteCsv();
```

---

## 4) TestVectorVerifier — argument‑free

**Project**: `RaptorQ.TestVectorVerifier` (single file `Program.cs`, top‑level).  
**Inputs**: `Doc/TestVector_Instructions.txt`, `Doc/TestVector_*.txt`, `Doc/dickens.txt` (immutable).  
**Engine**: **always V1**.

**Algorithm**:
1. Load `Doc/TestVector_Instructions.txt`; enumerate the vector files and required checks.  
2. Read `Doc/dickens.txt` into a buffer `F` and compute `K = ceil(F/T)` from the header profile.  
3. For each vector file:
   - For each vector case, reconstruct the **exact ESI sequence** (systematic first, then repairs as specified).  
   - Generate symbols from the V1 encoder and compare each byte to the expected hex/bytes in the file.  
   - Validate **FEC Payload ID** `(SBN:8, ESI:24)` and **OTI** fields (`F,T,Z,Al`) where applicable.  
4. On mismatch: print file/case/ESI/offset with expected/actual byte and exit non‑zero.  
5. Print a summary: files, cases, symbols checked, duration; exit `0` if all matched.

**Output**: console only (human‑friendly, timely).

---

## 5) Tests & conformance (V1)

- Property: encode → randomized loss/shuffle → decode == input (trimmed to `F`).  
- Unit: tuple generator, degree sampling, FPI read/write, LDPC/HDPC layout, systematic emission.  
- Robustness: header parsing, dedup states, wrong object id, duplicate ESI.  
- Soak: rent/return under contention; pool growth bounded; no races.  
- Vector: `RaptorQ.TestVectorVerifier` (above) must pass on CI.

---

## 6) Performance validation & promotion flow

1. Implement an improvement in **V1** behind a tiny internal switch if useful.  
2. Verify unit + vectors + property tests.  
3. Benchmark with Runner (CSV artifact).  
4. If **V1 ≥ previous V1** and no regressions → **promote to V2** by copying the single file (no deltas).  
5. Commit V2 with updated header comment referencing the CSV evidence.  
6. Runner (V1 vs V2) must show **V2 ≥ prior V2** in at least one hot path and not regress elsewhere.

---

## 7) Proposed changes to improve `RaptorQ_Version1`

- **SIMD nibble‑LUT multiply** by constant (two 16‑entry tables, lower/upper nibbles + PSHUFB‑like shuffles) to reduce L1 pressure.  
- **Tighter tails**: fold 32/16/8/4/2/1 byte tails into the SIMD kernels to limit scalar loop overhead.  
- **Row‑op fusion**: when eliminating multiple columns, accumulate pending XORs into a SIMD batch per 2–4 columns.  
- **Pivot scoring**: `score = popcount(row[pivot..]) + λ·(isHdpc)`, choose min; experiment with small λ to bias away from HDPC.  
- **Cache‑aware layout**: store matrix in row‑major and RHS interleaved chunks to improve write combine during elimination.  
- **Dedup hashing**: adopt a stronger 32‑bit mix and step by an odd increment to reduce primary clustering.  
- **NoGC region** during timed loops; ensure clean exit paths even on early termination.  
- **Disasm audits** in CI to catch unintended de‑vectorization (range checks, hidden copies).

---

## 8) CI/CD

- Jobs: build, tests, **vectors**, Runner (reduced matrix), artifact upload (CSV, traces, disasm).  
- **Fail** on any post‑`Initialize` allocations (EventPipe), or when vectors fail, or on perf regression vs moving median/baseline.  
- Enforce **Doc/** immutability via a CI guard (diff check).

---

## 9) Deliverables

- `RaptorQ_Version1.cs` (single file) with improvements behind internal switches where needed.  
- `RaptorQ_Version2.cs` (promoted after validation).  
- `RaptorQ.Runner/Program.cs` (argument‑free, top‑level).  
- `RaptorQ.TestVectorVerifier/Program.cs` (argument‑free, top‑level).  
- Updated docs: `README.md`, `AGENTS.md`, `IMPLEMENTATION_PLAN.md`, `IMPLEMENTATION_CHECKLIST.md`.  
- CI that runs tests, vectors, and a small Runner matrix; uploads artifacts.


