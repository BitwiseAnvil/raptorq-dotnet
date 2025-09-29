# IMPLEMENTATION_CHECKLIST — RaptorQ_Version1

> Use this list to track completion. All items target performance for repair symbol encoding/decoding and the linear solve while preserving RFC 6330 conformance.

## ✅ Phase 0 — Baseline & scaffolding
- [ ] Add deterministic test vectors for multiple `K`, `K'`, `T`.
- [ ] Micro‑benchmarks for Tuple, Enc[], sparse vs dense ops, HDPC, full solver.
- [ ] CPU feature detection & kernel dispatch (SSE2/SSSE3/AVX2/NEON; scalar fallback).
- [ ] Align symbol storage to 64 bytes; pooled buffers in place.

## ⚙️ Phase 1 — GF(256) backend (RFC §5.7)
- [ ] Implement scalar `OCT_LOG`/`OCT_EXP` multiply; XOR add.
- [ ] Implement SIMD nibble‑table multiply (`pshufb`‑style) + fused scale‑XOR.
- [ ] Add α‑powers generator for HDPC/GAMMA; validate vs tables.
- [ ] Unit tests: random β, random rows; strict parity with scalar.

## 🚀 Phase 2 — Repair symbol encoding (Enc[])
- [ ] Tuple cache for a window of ESIs; store `b` walks and PI indices (`<P`).
- [ ] Batched Enc[] kernel (R=4..16 outputs at once).
- [ ] Branchless modulo map for `P1→P` (`while (b1≥P)` elimination).
- [ ] SIMD XOR reductions; single writeback per symbol.
- [ ] Benchmarks: ≥2× throughput at `T ≥ 1024`.

## 📥 Phase 3 — Decoder ingestion
- [ ] Direct CSR/COO row build from cached tuples (no re‑derivation).
- [ ] Precompute `G_HDPC = MT·GAMMA` once per block.
- [ ] Defer row ops until row chosen (RFC §5.4.2.2); batch HDPC ops.
- [ ] Zero‑allocation ingestion via pools.

## 🧮 Phase 4 — Linear solver (`SolveLinearSystem`)
- [ ] Implement RFC §5.4.2 phases 1–5 explicitly.
- [ ] Hybrid sparse↔dense switch with nnz/row thresholds + hysteresis.
- [ ] Tiled dense elimination; fused scale‑XOR; `unsafe` span indexing.
- [ ] Lazy permutations (`c[]`, `d[]`) applied to symbol store at the end.
- [ ] Right‑size `workspace`/`perm` based on `L`; reuse across blocks.
- [ ] Bench: ≥1.7× decode speedup in representative scenarios.

## 🧵 Phase 5 — Concurrency & streaming
- [ ] Parallel ESIs in batches (encode).  
- [ ] Opportunistic parallel XOR for independent row updates (decode).
- [ ] Validate determinism across parallel and scalar paths.

## 🧪 Validation & compliance
- [ ] Verify `L=K'+S+H`, `P=L−W`, `P1=prime≥P` for each block (RFC §5.3.3.3).
- [ ] ESI semantics: `[0..K−1]` source; `≥K` repair (RFC §3.2, §4.4.2).
- [ ] Enc[] and Tuple exactly match RFC (§5.3.5.3–§5.3.5.4).
- [ ] GF(256) arithmetic per RFC §5.7; α=2; log/exp math.
- [ ] Decoder phases per RFC §5.4.2; row‑op deferral observed.
- [ ] Cross‑implementation verification; fuzzing across loss patterns.

## 📄 Notes tied to profiler feedback
- [ ] Retune sparse/dense selection logic using live metrics.
- [ ] Streamline non‑zero extraction & permutation; avoid repeated work.
- [ ] Ensure SIMD is applied at the hottest inner loops (elimination & Enc[]).

---

### References
- RFC 6330 — §§3.2, 4.4.2, 5.1, 5.3.3.3, 5.3.3.4.2, 5.3.5.3, 5.3.5.4, 5.6, 5.7, 5.4.2.
