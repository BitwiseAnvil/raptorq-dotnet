# RaptorQ_Version1 — High‑Performance RFC 6330 Implementation (C#)

This repository implements **RaptorQ** (IETF **RFC 6330**) with a strong focus on **throughput and low latency** for both encoding and decoding, particularly for **repair symbol** generation and ingestion. It incorporates a new performance plan that targets the exact hot spots surfaced by your profiler in:

- `RaptorQ.RaptorQ_Version1.SolveLinearSystem(Span<byte> A, Span<byte> D, int T, ref RaptorQParameterSet p, Span<byte> workspace, Span<int> perm)`
- `Program.Main(string[])` (no changes needed per profile)

> **Status**: RFC‑compliant data path; aggressive optimizations scheduled (see `IMPLEMENTATION_PLAN.md` and `IMPLEMENTATION_CHECKLIST.md`).

---

## What’s new (highlights)

- **Repair symbol fast path**: batched Enc[] generation, vectorized XOR reductions, and tuple caching to cut memory traffic.
- **Hybrid sparse↔dense solver**: dynamic phase switching, deferring row ops, and HDPC block batching per RFC §5.3.3.3 / §5.4.2.
- **SIMD GF(256) backend**: vectorized XOR and byte‑wise GF multiply based on RFC tables (**OCT_LOG/OCT_EXP**, RFC §5.7) with CPU dispatch.
- **Cache‑aware memory layout**: contiguous, aligned symbol store; row‑major byte‑slices sized to `T` with 32/64‑byte alignment.

See the detailed plan in `IMPLEMENTATION_PLAN.md`.

---

## RFC 6330 essentials we implement

Key parameters (RFC §5.1, §5.3.3.3, §5.6):

- `K` — source symbols per block; `K'` — extended source block size (source + padding). `K'_max = 56,403` (RFC §5.1).  
- Intermediate symbols: `L = K' + S + H`.  
- Partition: `W` LT symbols, `P = L − W` PI symbols, with `P1` the **smallest prime** ≥ `P`.  
- Counts (derived from **Table 2** in RFC §5.6): `S = S(K')` (prime), `H = H(K')`, `W = W(K')`.
- Indexing:  
  - `B = W − S`, `U = P − H`.  
  - `C[0..B−1]` LT‑not‑LDPC, `C[B..B+S−1]` LDPC (also LT), `C[W..W+U−1]` PI‑not‑HDPC, `C[L−H..L−1]` HDPC (also PI) (RFC §5.3.3.3).

**FEC Payload ID** (RFC §3.2, §4.4.2):

- `SBN` (8 bits) and `ESI` (24 bits).  
- `ESI ∈ [0..K−1]` → source symbols; `ESI ≥ K` → repair symbols.

**Encoding symbol generator** (RFC §5.3.5.3): for tuple `(d,a,b,d1,a1,b1)`
```
result = C[b]
repeat d-1 times: b=(b+a)%W; result+=C[b]
while b1 ≥ P: b1 = (b1+a1)%P1
result += C[W+b1]
repeat d1-1 times: b1=(b1+a1)%P1; while b1 ≥ P: b1=(b1+a1)%P1; result += C[W+b1]
```
(‘+’ is symbol XOR; RFC §5.7).

**Tuple generator** (RFC §5.3.5.4): with systematic index `J(K')` (RFC §5.6):
```
A = 53591 + 997*J; if A even, A++
B = 10267*(J+1)
y = (B + X*A) mod 2^32
v = Rand[y,0,2^20]; d = Deg[v]
a = 1 + Rand[y,1,W-1]; b = Rand[y,2,W]
d1 = (d < 4) ? 2 + Rand[X,3,2] : 2
a1 = 1 + Rand[X,4,P1-1]; b1 = Rand[X,5,P1]
```

**Matrix for intermediate symbols** (RFC §5.3.3.4.2): Build `A` using LDPC block `G_LDPC,1 | I_S | G_LDPC,2`, HDPC block `G_HDPC | I_H` with `G_HDPC = MT·GAMMA`, and the `G_ENC` rows. Solve `A*C = D` for intermediate symbols `C` (over GF(256)).

**Octet arithmetic (GF(256))** (RFC §5.7): addition is XOR; multiplication via `OCT_LOG`/`OCT_EXP`; `α=2`, `α^i = OCT_EXP[i]`.

> Full citations are in each file footnotes.

---

## Performance work informed by your profiler

**Bottleneck**: `SolveLinearSystem` (forward elimination/back substitution); nested loops, repeated memory walks; sub‑optimal sparse/dense split; extra work extracting non‑zero columns & permutations; SIMD not centered on hottest spans. **Main** loop is acceptable; no changes required.

**Actions (short list)**
- Tune **sparse↔dense kernel selection** based on live density and row‑nnz thresholds.
- **Defer row ops** and batch **HDPC** processing as recommended in RFC §5.4.2.2.
- Vectorize inner loops; ensure symbol store layout matches 32B/64B/128B lanes.
- Cache tuple→index streams for repair symbols; batch Enc[] for multiple ESIs.

See `IMPLEMENTATION_PLAN.md` for concrete tasks and acceptance criteria.

---

## Build & run

- **.NET**: 8 or newer recommended (`System.Runtime.Intrinsics` dispatch to SSE2/SSSE3/AVX2; scalar fallback).  
- Build the solution, then run the sample: `Example Program.cs` simulates loss, emits packets with `TryWriteNextPacket`, and feeds `decoder.Ingest`. Timing via `Stopwatch` (per profile, no changes needed).

---

## Project layout

- `RaptorQ/` — Encoder, Decoder, Tuple RNG, GF(256) backend, Linear Solver, Packetizer.
- `examples/Example Program.cs` — loss simulation & end‑to‑end demo.
- `AGENTS.md` — responsibilities & APIs per component.
- `IMPLEMENTATION_PLAN.md` — step‑by‑step optimization plan.
- `IMPLEMENTATION_CHECKLIST.md` — practical to‑do and validation list.

---

## References

- RFC 6330 — *RaptorQ Forward Error Correction Scheme for Object Delivery*, August 2011 (Sections §3.2, §4.4.2, §5.1, §5.3.3.3, §5.3.3.4.2, §5.3.5.3, §5.3.5.4, §5.7).  
- RFC 6681 — *Raptor FEC Schemes for FECFRAME* (FEC payload ID fielding).

See in‑file citations for pinpoint locations.
