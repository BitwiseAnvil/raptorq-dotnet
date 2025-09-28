# AGENTS.md

> **Project**: RaptorQ‑CSharp (RFC 6330 + Errata 5548; single‑file engine `RaptorQ_Version1.cs`)  
> **Updated**: 2025-09-28 03:54 UTC

## Non‑negotiables (must hold at all times)

- **Do not modify** `RaptorQ/PublicAPI.cs`.
- **Do not modify** anything under **`Doc/`** (or `Docs/`) – these are immutable reference inputs:
  `Rfc6330 with errata 5548.txt`, `TestVector_Instructions.txt`, `TestVector_*.txt`, `dickens.txt`.
- `RaptorQ_Version1.cs` remains **a single file**; it is the only codebase we **iterate on**.
- **Manual promotion only**: Proven improvements are copied to `RaptorQ_Version2.cs` verbatim after validation.
- **Conformance** is always run against **V1**. **Performance** comparisons are always **V1 vs V2**.
- **Encoder/Decoder** hot paths are **lock‑less** and **allocation‑free after `Initialize`**.
- SIMD policy: **Vector512‑first walkdown** (512→256→128→64→32→16→8→4→2→1) without `IsSupported` probes.
- Object pools may **grow**, but no pooling work appears on the encode/decode hot paths.

---

## Team of Agents (roles, inputs, outputs, gates)

### 1) Program Lead (PL)
**Goal**: Own delivery and guard non‑negotiables.  
**Gate**: Reject any change touching `PublicAPI.cs` or `Doc/` and any hot‑path allocation.

### 2) RFC Conformance Agent (RCA)
**Goal**: Enforce exact RFC 6330 (with Errata) semantics.  
**Focus**: `{J,S,H,W,K',P,P1,B,U}`, degree distribution, tuple gen, LDPC/HDPC/encoding row order, **FEC Payload ID (SBN:8,ESI:24)**, OTI (`F,T,Z,Al`), systematic emission.  
**Gate**: *Conformance green* (unit + vectors).

### 3) Pooling & Public API Agent (PPA)
**Goal**: Maintain `IFountain` pools without touching `PublicAPI.cs`.  
**Gate**: Multi‑thread soak under contention shows no races/leaks.

### 4) Zero‑Alloc & Lock‑less Agent (ZLA)
**Goal**: Prove zero allocations after `Initialize`.  
**Gate**: CI fails on any post‑`Initialize` allocation (EventPipe/GC).

### 5) Vectorization & Intrinsics Agent (VIA)
**Goal**: Portable SIMD with Vector512‑first walkdown.  
**Gate**: New kernels match baseline bit‑for‑bit and lift medians.

### 6) Matrix Solver Agent (MSA)
**Goal**: Optimize `SolveLinearSystem` over GF(256).  
**Gate**: Bit‑identical results vs baseline; better `ns/packet`.

### 7) Decoder Robustness Agent (DRA)
**Goal**: Ingest/dedup correctness; fuzz resilience.  
**Gate**: Zero crashes; correct `DecodeAccept` states.

### 8) Test & Vectors Agent (TVA)
**Goal**: Reproducible verification.  
**Gate**: Property tests + vectors green on CI.

### 9) CI/CD Agent (CIA)
**Goal**: Guardrails + trending.  
**Gate**: Disasm diff no de‑vectorization; perf regressions blocked.

### 10) A/B Performance Agent (ABA)
**Goal**: Define comparisons **V1 vs V2**.  
**Gate**: V2 ≥ V1 on median for ≥1 hot path w/o regressions elsewhere.

### 11) Runner & Telemetry Agent (RTA)
**Goal**: Deliver **argument‑free** `RaptorQ.Runner` (top‑level `Program.cs`) that compares throughput between **V1** and **V2**.  
**Must**:
- Fixed defaults: `PacketSize=1280`, sizes `64k..1024k`, `Runs=5`, `Warmup=1`.
- Print a matrix (columns = sizes; rows = Encode Source, Decode Source, Encode Repair, Decode Repair).  
- Validate `decoded==original` for every run.  
- Emit timestamped CSV artifact to `./artifacts/`.  
- Use pools; no allocations in DUT after `Initialize`; pin CPU; optional NoGC region.  
**Note**: Environment variables may override defaults; no CLI args.

### 12) TestVector Verifier Agent (TVVA) ★
**Goal**: Deliver **argument‑free** `RaptorQ.TestVectorVerifier` (top‑level single‑file `Program.cs`).  
**Must**:
- Load instructions from `Doc/TestVector_Instructions.txt`.  
- Validate **all** `Doc/TestVector_*.txt` vectors using `Doc/dickens.txt`.  
- Check symbol bytes, **FEC Payload ID**, inline **OTI**, and sequencing rules.  
- Print usable progress + first‑failure diffs; exit non‑zero on any mismatch.

---

## Interfaces & sequencing

- **RCA ↔ MSA/VIA**: Semantics sign‑off precedes SIMD or solver rollouts.  
- **RTA/ABA ↔ CIA**: Runner produces CSVs; CI ingests them for trends.  
- **TVA/TVVA ↔ RCA**: Reference vectors + tests gate every change.

---

## Acceptance gates (all green)

1. Conformance (unit + vectors) against **V1**.  
2. Zero allocations after `Initialize` (EventPipe).  
3. Lock‑less encode/decode (code review + tests).  
4. Pool correctness under concurrency.  
5. Runner prints matrix and validates decode equality (V1 vs V2).  
6. V2 ≥ V1 for at least one hot path; no unacceptable regressions.  
7. **Doc/** untouched; repository contains evidence (CSVs, traces, diffs).

---

## Build & run (developer quick refs)

```powershell
# Build everything
dotnet build -c Release

# Tests (target V1)
dotnet test RaptorQ.Tests -c Release

# Throughput (no args; compares V1 vs V2)
dotnet run --project RaptorQ.Runner -c Release

# Vectors (no args; validates all Doc/TestVector_*.txt)
dotnet run --project RaptorQ.TestVectorVerifier -c Release
```
