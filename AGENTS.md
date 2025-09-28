# AGENTS.md

> **Project**: RaptorQ-CSharp (RFC 6330 + Errata; single-file engine `RaptorQ_Version1.cs`)  
> **Non‑negotiables** *(must hold at all times)*  
> • **Do not modify** `PublicAPI.cs`.  
> • Code must conform **100% to** 'Rfc6330 with errata 5548.txt'.  
> • Encoder/Decoder internals are **lock‑less** and **allocation‑free after `Initialize`**.  
> • The **Public API** (`IFountain` via `RaptorQ_Version1`) manages a growable **object pool** of `IFountainEncoder` and `IFountainDecoder`.  
> • `RaptorQ_Version1.cs` remains a **single file** and is the subject of **A/B perf testing**.  
> • Hot paths are **deeply optimized**, do **no extra work**, and use **System.Runtime.Intrinsics** with a **Vector512‑first** strategy.  
> • **Do not rely on** `Vector512<T>.IsSupported` or `Avx512F.IsSupported` — treat them as false and still emit 512→256→128→64→32→16→8 fallbacks; the JIT lowers appropriately.

---

## Team of Agents (roles, inputs, outputs, gates)

### 1) Program Lead (PL)
**Goal**: Own delivery and guard the non‑negotiables.  
**Inputs**: Project goals, constraints, schedules.  
**Outputs**: Scoping, merges, release notes, sign‑offs.  
**Gate**: Reject any change that touches `PublicAPI.cs` or breaks allocation/lock‑less guarantees.

---

### 2) RFC Conformance Agent (RCA)
**Goal**: Ensure exact RFC 6330 semantics (with Errata) across encode/decode.  
**Inputs**: `Rfc6330Tables.cs`, `RaptorQ_Version1.cs`, future test vectors.  
**Duties**:
- Verify **tuple generator** parameters `(J,S,H,W,K',P,P1,B,U)` are derived strictly from tables.
- Validate **degree distribution** (`DegreeCumulative`) sampling and constraints.
- Validate **LDPC/HDPC/encoding rows** construction (ordering & counts) per spec.
- Validate **FEC Payload ID** `(SBN:8, ESI:24)` layout and OTI handling (in‑band/out‑of‑band).
- Confirm **systematic** emission policy and ESI translation.
- CRC32C OTI fingerprint checks.  
**Gate**: “Conformance green” required for merges.

---

### 3) Pooling & Public API Agent (PPA)
**Goal**: Implement/maintain `IFountain` pooling **without changing `PublicAPI.cs`**.  
**Duties**:
- Lock‑free pool (`ConcurrentQueue` or custom) for enc/dec; **pool may grow**.
- Only `Initialize(...)` of enc/dec may allocate; hot paths never allocate.
- `Rent*` initializes before returning; `Return*` scrubs and re‑queues.  
**Gate**: Multi‑thread soak test: rent/return under contention shows no races/leaks.

---

### 4) Zero‑Alloc & Lock‑less Agent (ZLA)
**Goal**: Prove no managed allocations after `Initialize` in hot paths.  
**Duties**:
- Audit IL & ETW/GC events; eliminate `new[]`, LINQ, boxing; use `stackalloc`/preallocated spans.
- No `lock`/`Monitor` in encode/decode.  
**Gate**: CI fails on any post‑`Initialize` allocation.

---

### 5) Vectorization & Intrinsics Agent (VIA)
**Goal**: Portable SIMD with **Vector512‑first** walkdown.  
**Duties**:
- Implement `Simd.Xor/Copy/Clear/MulAdd/MulInPlace` using 512→256→128→64→32→16→8→4→2→1 progression **without** `IsSupported` checks.
- Keep GF(256) multiply fast with a **64 KiB** table built at `Initialize`/static init.
- Optional B‑variant: nibble‑LUT shuffle path for multiply‑by‑constant.  
**Gate**: B must meet or beat A in median perf; both produce identical results.

---

### 6) Matrix Solver Agent (MSA)
**Goal**: Optimize `SolveLinearSystem` over GF(256).  
**Duties**:
- Pivot heuristic: min weight; prefer non‑HDPC on ties.
- Vectorize row ops and RHS updates; fast‑path factor==1 (XOR).  
**Gate**: Bit‑for‑bit identical outputs vs baseline/tests.

---

### 7) Decoder Robustness Agent (DRA)
**Goal**: Ingest & dedup correctness.  
**Duties**:
- Order‑agnostic ingest; dedup by 24‑bit ESI; open‑addressing set sized ≥ 2×K′.
- Strict header parse; `DecodeAccept` transitions validated; fuzz malformed inputs.  
**Gate**: Zero crashes; correct outcomes under fuzz.

---

### 8) Test & Vectors Agent (TVA)
**Goal**: Reproducible verification.  
**Duties**:
- Property tests: encode → shuffle/loss → decode == input.
- Deterministic schedule tests; systematic sequencing; header layout tests.  
**Gate**: Tests green on CI.

---

### 9) CI/CD Agent (CIA)
**Goal**: Guardrails.  
**Duties**:
- CI job fails on any post‑`Initialize` allocation (EventPipe).
- Disasm diff to detect de‑vectorization.
- Benchmarks with CPU pinning; CSV artifacts for A/B.  
**Gate**: No regressions >N% on medians.

---

### 10) A/B Performance Agent (ABA)
**Goal**: Define & operate A/B switches.  
**Duties**:
- `enum PerfMode { A_Baseline, B_Optimized }` in `RaptorQ_Version1` (single file).
- Route hot helpers through perf mode (no public API changes).  
**Gate**: Both modes conform; “B” is revertible & isolated.

---

### 11) **Runner & Telemetry Agent (RTA)** ★
**Goal**: Deliver **`RaptorQ.Runner` console** that measures throughput at **PacketSize = 1280 bytes** across message sizes **64 KiB, 128 KiB, 256 KiB, 512 KiB, 1024 KiB** with **A/B** perf testing.  
**Must**:
- Print **separate throughput (Mbps)** for **Encoding vs Decoding** and **Systematic vs Repair** symbols.  
- Validate **decoded == original** (byte‑wise) for every run.  
- Show both **Payload Mbps** (symbol bytes only) and optional **Packet Mbps** (header+payload).  
- Support toggles: `--mode A|B`, `--sizes 64k,128k,...`, `--packet-size 1280` (default), `--runs 5`, `--warmup 1`, `--csv out.csv`.  
- Use `IFountain` pool; **no allocations** in DUT after `Initialize`.  
- Timing: use `Stopwatch.GetTimestamp()`; warm‑up; pin thread; disable GC via `GC.TryStartNoGCRegion` during timed sections.  
- Output: table with columns: `Mode, SizeKiB, SymbolSize, Phase, Packets, Bytes, Payload_Mbps, Packet_Mbps, Median_ns_per_packet`.  
- Phases: `Encode.Systematic`, `Encode.Repair`, `Decode.SystematicIngest`, `Decode.RepairIngest`, `Decode.Solve`.

**A/B Experiment design**:
- **A** = current portable table‑mul path.  
- **B** = enhanced SIMD walkdown and/or nibble‑LUT shuffle (when wired).  
- Switch via CLI `--mode`, env `RAPTORQ_PERF_MODE=A|B`, or compile‑time symbol (Runner prefers runtime).  
- Each data point = median of N runs; one cold start + W warm‑ups excluded.

**Correctness gate**:
- After feed, call `decoder.IsComplete` then compare `decoder.GetObjectSpan()` against original (trim to `F`).  
- If mismatch, print failure and exit non‑zero.

---

## Interfaces among Agents

- RCA ↔ MSA/VIA: algorithmic equivalence sign‑off precedes SIMD rollout.  
- PPA ↔ ZLA: pool growth allowed; **no** allocations after `Initialize` in hot paths.  
- RTA ↔ ABA/CIA: Runner emits CSV; CI consumes & trends A/B.

---

## Acceptance Gates (all must be green)

1. Conformance (RCA).  
2. Zero allocations after `Initialize` (ZLA).  
3. Lock‑less encode/decode (ZLA + code review).  
4. Pool correctness under concurrency (PPA).  
5. Runner prints required **A/B** throughput breakdowns; decode==encode source (RTA).  
6. B ≥ A on median for at least one hot path without regressions elsewhere (ABA).  
7. Full test suite passes.
---

## PowerShell Build & Run

- Open Windows PowerShell (`pwsh.exe`), then run `Set-Location C:\Development\RaptorQ-CSharp`.
- Build the core library: `dotnet build RaptorQ\RaptorQ.csproj -c Release`.
- Execute the unit tests: `dotnet test RaptorQ.Tests\RaptorQ.Tests.csproj -c Release`.
- Launch the telemetry runner (baseline): `dotnet run --project RaptorQ.Runner\RaptorQ.Runner.csproj -c Release -- --mode A --sizes 64k,128k,256k,512k,1024k --packet-size 1280 --runs 5 --warmup 1`.
- Launch the telemetry runner (optimized path): `dotnet run --project RaptorQ.Runner\RaptorQ.Runner.csproj -c Release -- --mode B --sizes 64k,128k,256k,512k,1024k --packet-size 1280 --runs 5 --warmup 1`.
- Capture CSV output (PowerShell example): `dotnet run --project RaptorQ.Runner\RaptorQ.Runner.csproj -c Release -- --mode A --csv out.csv`.

## Current Findings

- Runner build required exposing `Program.RunnerOptions` beyond private scope; updated to `internal` to unblock RTA harness.
- Encoder staging now copies only object-length bytes into the preallocated buffer before zero-fill to satisfy SIMD length checks.
- Extended source construction slices destination spans before SIMD copy; avoids runtime `ArgumentException`.
- Runner currently exits with "Decoder did not complete" for 64 KiB baseline despite full systematic+repair ingest; DRA & RTA to investigate solver completion trigger.



