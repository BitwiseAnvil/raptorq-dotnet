# AGENTS — Components & Responsibilities

This document maps the major components (“agents”) of **RaptorQ_Version1** and the contracts between them. It aligns with RFC 6330 terminology and the profiling findings you provided.

> Key method under optimization (hot path):  
> **`RaptorQ.RaptorQ_Version1.SolveLinearSystem(Span<byte> A, Span<byte> D, int T, ref RaptorQParameterSet p, Span<byte> workspace, Span<int> perm)`**

---

## 1) Encoder Agent

**Purpose**: Produce source & repair symbols for each source block.

**Inputs**: `byte[] object`, `T`, block partitioning (`Z`, `N`), params derived from RFC §5.6 (S, H, W, L, P, P1, B, U, J).  
**Outputs**: (SBN, ESI, encoding symbols).

**Core steps**

1. **Intermediate symbols**: Build `A` (LDPC/HDPC/ENC structure) and solve `A*C = D` (RFC §5.3.3.4.2).  
2. **Repair symbols**: For each `ISI X ≥ K'`, use `Tuple[K', X]` → `(d,a,b,d1,a1,b1)` and **Enc[]** (RFC §5.3.5.3) to sum selected `C[..]` into one symbol.

**Performance responsibilities**
- Batch Enc[] for vectors of ESIs to reuse cached `C[b]` loads.  
- SIMD XOR for symbol accumulation; memory‑layout‑aware prefetch.  
- Cache tuple streams and modulo maps (W, P, P1) per block.

---

## 2) Decoder Agent

**Purpose**: Recover missing source symbols from any sufficient set of received symbols.

**Inputs**: stream of `(SBN, ESI, symbol)`; knowledge of **K**, **K'**, **T**.  
**Outputs**: restored source block.

**Core steps**

- Build rows of `A` from: LDPC (S rows), HDPC (H rows), and each received encoding symbol (RFC §5.3.3.4.2).  
- Solve `A*C = D`, then form any missing source symbol by applying its tuple (RFC §5.3.3.2).

**Performance responsibilities**
- Maintain **sparse matrix** for early phases; switch to dense when fill‑in exceeds threshold.  
- Apply RFC §5.4.2 **five‑phase schedule** with **deferred row ops** and **HDPC batching**.  
- Use SIMD GF(256) kernels for dense phases; CSR/COO kernels for sparse phases.  

---

## 3) Tuple RNG Agent

**Purpose**: Implements `Rand[y,i,m]`, `Deg[v]`, and `Tuple[K',X]` (RFC §5.3.5.1 / §5.3.5.4), providing the `(d,a,b,d1,a1,b1)` sequence.

**Contract**
- Stateless deterministic for given `(K', X)` and table‐driven `J(K')` (§5.6).  
- Vectorizable interface to emit many tuples at once for batches of ESIs.

---

## 4) GF(256) Backend Agent

**Purpose**: Octet arithmetic per RFC §5.7 (XOR add; log/exp multiply; α=2).

**Kernels**
- Scalar fallback using `OCT_LOG`/`OCT_EXP`.  
- SIMD: vector XOR; table‑based byte‑multiply using nibble lookups with `pshufb`‑style shuffles (SSSE3/AVX2) and lane‑wise reduction; optional GFNI/NEON paths.  
- Streaming row ops: fused scale‑and‑XOR for elimination.

---

## 5) Linear System Solver Agent

**Purpose**: Efficient solution of `A*C = D` over GF(256). (Hot path.)

**Sub‑agents**
- **Scheduler**: maintains `c[]`/`d[]` permutations and selects pivots (RFC §5.4.2).  
- **Sparse kernel**: CSR row ops with bitset masks; minimize scatter/gather.  
- **Dense kernel**: tiled, vectorized rows; in‑place elimination with blocked panels.  
- **HDPC kernel**: constructs `MT·GAMMA` once per block; batched elimination across HDPC rows.

**Key API**: the `SolveLinearSystem` method above.

---

## 6) Symbol Store Agent

**Purpose**: Owns contiguous, aligned storage for all symbols (size `T`).

**Contract**
- Returns span/pointer to row slices aligned to 32/64 bytes; supports non‑temporal stores behind a flag; zero‑copy views for SIMD.  
- Pooled buffers to avoid LOH pressure.

---

## 7) Packetizer Agent

**Purpose**: Encodes/decodes **FEC Payload ID** (RFC §3.2) and Common OTI (§3.3); maps `(SBN, ESI)` to data payloads.

---

## 8) Example Program Agent

**Purpose**: Loss simulation (`TryWriteNextPacket`) and `decoder.Ingest`.  
**Per profile**: **No optimizations required** for `Program.Main(string[])`.

---

## Cross‑cutting concerns

- **CPU dispatch** (SSE2/SSSE3/AVX2/ARM NEON) at startup; runtime feature checks.  
- **Diagnostics**: counters for row ops, kernel time, density, cache misses.  
- **Determinism**: identical results across SIMD/scalar paths.

---

## Invariants & compliance (RFC 6330)

- `L=K'+S+H`, `P=L−W`, `P1=prime≥P`; `ESI` semantics; GF(256) ops; tuple & Enc[] semantics; decoding phases exactly as in RFC.  
- OTI: `F` (40‑bit), `T` (16‑bit, multiple of alignment `Al`), `Z`, `N` (§3.3, §4.2, §4.4.2).

**References**: RFC 6330 §§3.2, 3.3, 4.2, 4.4.2, 5.1, 5.3.3.2–5.3.5.4, 5.6, 5.7.
