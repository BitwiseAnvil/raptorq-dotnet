# AGENTS.md

> **Project**: RaptorQ-CSharp (RFC 6330 + Errata, single-file engine `RaptorQ_Version1.cs`)  
> **Non‑negotiables**:  
> • **Do not modify** `PublicAPI.cs`.  
> • Code must conform **100% to 'Rfc6330 with errata 5548.txt'** at all times.  
> • Encoder/Decoder internals are **lock‑less** and **allocation‑free after `Initialize`**.  
> • The **Public API** (`IFountain` via `RaptorQ_Version1`) manages an **object pool** of `IFountainEncoder` and `IFountainDecoder`. The pool **may grow**.  
> • `RaptorQ_Version1.cs` remains a **single file** implementation used for **A/B performance testing**.  
> • Hot paths are **deeply optimized**, do **no extra work**, and use **System.Runtime.Intrinsics** with a **Vector512-first** strategy (no reliance on `IsSupported` checks).

---

## Team of Agents (roles, inputs, outputs, gates)

### 1) Program Lead (PL)
**Goal**: Own delivery and guard the non‑negotiables.  
**Inputs**: Project goals, constraints, schedules.  
**Outputs**: Cut scopes, merges, release notes, sign-offs.  
**Gates**: Refuse any change that touches `PublicAPI.cs` or breaks allocation/lock‑less guarantees.

---

### 2) RFC Conformance Agent (RCA)
**Goal**: Ensure exact RFC 6330 semantics (with Errata) across encode/decode.  
**Inputs**: `Rfc6330Tables.cs`, code paths in `RaptorQ_Version1.cs`, future test vectors.  
**Duties**:
- Verify **tuple generator** parameters `(J,S,H,W,K',P,P1,B,U)` are derived strictly from tables.
- Validate **Degree distribution** (`DegreeCumulative`) sampling and constraints.
- Validate **LDPC** / **HDPC** / **encoding rows** construction (ordering and counts).
- Validate **FEC Payload ID** layout `(SBN:8, ESI:24)` and header fields.
- Ensure **OTI** (in‑band/out‑of‑band) is handled per RFC; **Z=1** profile conformance until multi‑block is added.
- Confirm **systematic** emission policy matches descriptor flag semantics.
- Cross‑check **CRC32C** for OTI fingerprint.
**Outputs**: Conformance checklist, failing test triage with minimal diffs.  
**Gate**: “Conformance green” required for merges.

---

### 3) Pooling & Public API Agent (PPA)
**Goal**: Implement `IFountain` pooling **without touching `PublicAPI.cs`**.  
**Inputs**: `RaptorQ_Version1 : IFountain`, requirements on growth and thread‑safety.  
**Duties**:
- Implement **lock‑free** (Interlocked‑based) pool for encoders/decoders (growable).
- **No per‑op allocations** beyond permitted pool growth.
- Ensure `Rent*` calls **Initialize(...)** with supplied `maxObjectBytes` and options before returning.
- `Return*` must scrub externally visible state (`Reset` for decoder) and requeue instance.
**Outputs**: `RentEncoder/ReturnEncoder/RentDecoder/ReturnDecoder` implementations, docs.  
**Gate**: Pool **load test** (multi‑thread rent/return, no data races, no leaks).

---

### 4) Zero‑Alloc & Lock‑less Agent (ZLA)
**Goal**: Prove no managed allocations are performed in hot paths after `Initialize`.  
**Inputs**: IL traces, ETW/gc events, disasm.  
**Duties**:
- Audit encoder/decoder methods (`BeginObject`, `TryWriteNextPacket`, `Ingest`, `TryDecode`, solver paths).
- Replace any lingering `new`/LINQ/boxing with stackalloc or preallocated spans.
- Enforce **no locking primitives** in encode/decode paths.
**Outputs**: Allocation report per operation; CI guard (fails PR on regressions).  
**Gate**: Zero allocs after `Initialize` in perf tests.

---

### 5) Vectorization & Intrinsics Agent (VIA)
**Goal**: Ship **portable** SIMD with **Vector512‑first** strategy.  
**Inputs**: Hot paths (`SymbolXor`, `MultiplyAdd`, `SymbolMultiply`, RHS/row ops, memclr/copy).  
**Duties**:
- Implement helpers that iterate **512→256→128→64→32→16→8→4→2→1** bytes without checking `IsSupported`.  
  The JIT will lower to best ISA; this honors the user’s environment where `Vector512<T>.IsSupported` is `false` yet **Vector512** performs best.
- Add optional nibble‑LUT route for `GF(256)` **multiply-by-constant** using shuffle intrinsics where available; keep a **portable default** that is still branchless and fast.
- Ensure XOR and copy paths are **streaming**, aligned where possible, and avoid redundant bounds checks via `Unsafe`.
- There must be a way to globaly disable SIMD and fall back for testing purposes.
**Outputs**: `Simd.Xor`, `Simd.MulAdd`, `Simd.Clear/Copy` primitives. Microbench data.  
**Gate**: Perf A/B: SIMD path must meet or beat baseline.


---

### 6) Matrix Solver Agent (MSA)
**Goal**: Optimize `SolveLinearSystem` over GF(256).  
**Inputs**: Current elimination routine, row/column ops, RFC structure.  
**Duties**:
- Keep pivot heuristic (min weight; prefer non‑HDPC when tied) **exact**.
- Vectorize: (a) **count non‑zeros** per row using SIMD comparisons; (b) **MultiplyAdd** with SIMD; (c) XOR fast‑paths when factor==1.
- Maintain **Stable column permutation**; ensure `rightHandSide` shuffles are streaming.
**Outputs**: Faster solver, correctness proofs & unit tests.  
**Gate**: Same outputs as baseline for randomized seeds and RFC vectors.

---

### 7) Decoder Robustness Agent (DRA)
**Goal**: Packet ingest that is order‑agnostic, dedups by **ESI** (24‑bit), and handles OTI correctly.  
**Inputs**: `FountainDecoderV1.Ingest`, dedup set, `BeginObject`.  
**Duties**:
- Keep **open‑addressing** set lock‑free; verify growth choices vs. `K'`.
- Validate header parse strictness and error codes (`DecodeAccept`).  
**Outputs**: Fuzz harness for malformed headers/payloads.  
**Gate**: Zero crashes; correct `DecodeAccept` transitions.

---

### 8) Test & Vectors Agent (TVA)
**Goal**: Reproducible verification with known good vectors and fuzzing.  
**Inputs**: Reference vectors (when available), randomized object data.  
**Duties**:
- Add **property tests**: encode→shuffle+loss→decode==input.
- Add **deterministic schedule** tests; verify **systematic** first symbols.  
**Outputs**: `RaptorQ.Tests` project (no allocations in DUT paths).  
**Gate**: Tests green on CI Linux/Windows/macOS; .NET 8/9.

---

### 9) CI/CD Agent (CIA)
**Goal**: Guardrails.  
**Duties**:
- CI job to **fail on allocations** after `Initialize` using EventPipe.  
- Disasm diff for hot methods to detect de‑vectorization.  
- Benchmarks w/ CPU pinning; upload CSV artifacts for A/B.  
**Gate**: PR cannot merge if allocation alarm triggers or regressions >N% on median.

---

### 10) A/B Performance Agent (ABA)
**Goal**: Standing up fast switches to compare approaches.  
**Inputs**: Build constants or runtime flags.  
**Duties**:
- Define `PERF_MODE` enum; route hot helpers through mode.  
- Keep **RaptorQ_Version1.cs** single‑file; isolate variations via partial regions.  
**Gate**: “B” must be revertible cleanly; both modes conform.

---

## Interfaces among Agents

- RCA ↔ MSA/VIA: RCA signs off algorithmic equivalence before VIA puts SIMD on it.  
- PPA ↔ ZLA: PPA pool growth is allowed; ZLA ensures **no** allocations in encoder/decoder **after** `Initialize`.  
- TVA ↔ All: TVA owns the red/green signal for merges.

---

## Acceptance Gates (must all be green)

1. **Conformance** (RCA).  
2. **Zero allocations after `Initialize`** in encode/decode (ZLA).  
3. **Lock‑less** encode/decode (ZLA + code review).  
4. **Pool correctness** under concurrency (PPA).  
5. **A/B perf**: B ≥ A on median (VIA/ABA).  
6. **Full test suite** passing across OS/architectures (TVA/CIA).

