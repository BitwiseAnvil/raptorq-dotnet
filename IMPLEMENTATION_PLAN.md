# IMPLEMENTATION_PLAN — Performance Upgrade for RaptorQ_Version1

This plan converts the profiling feedback into concrete engineering work to **greatly improve the performance of encoding and decoding of repair symbols** and the GF(256) linear solve. It adheres to RFC 6330.

---

## Goals & success criteria

1. **Repair symbol encoding throughput** (Enc[] path): **≥ 2.0×** vs current (symbols/s) at `T ∈ {128, 512, 1024, 1400}`.  
2. **Decoding (repair symbol ingestion + solve)**: **≥ 1.7×** E2E improvement at 1%–20% loss patterns; overhead ≤ +2 symbols maintains ≥99.99% recovery (RFC‑typical).  
3. **Deterministic correctness**: Byte‑identical results across scalar and SIMD backends; full RFC compliance.  

---

## Phase 0 — Ground truth & scaffolding

- **Test vectors**: Generate cross‑checked vectors for small/medium/large `K` (e.g., 10, 1024, 16384, 56403) with random payloads. Save `(K, K', T, J, S, H, W, L, P, P1)` and a set of `ESI`s plus expected symbols.
- **Bench harness**: Micro‑benchmarks for:
  - Tuple batch (`Tuple[K', X]`) → `(d,a,b,d1,a1,b1)`
  - Repair symbol Enc[] (single & batched)
  - Sparse vs dense row ops (GF(256))
  - HDPC block application
  - Full `SolveLinearSystem`
- **CPU dispatch**: Detect SSE2/SSSE3/AVX2/NEON; select kernels; scalar fallback.  
- **Memory pools**: `ArrayPool<byte>` and pinned buffers where helpful; align to 64 bytes.

---

## Phase 1 — GF(256) backend (RFC §5.7)

**Why**: All dense work reduces to byte‑wise XOR and GF multiplies.

**Deliverables**
- **Scalar** multiply using **OCT_LOG/OCT_EXP** tables (RFC §5.7.2–§5.7.4).  
- **SIMD** multiply: nibble‑table method using `pshufb`‑style shuffles (SSSE3/AVX2 lanes) and XOR reductions. Provide NEON implementation on ARM.  
- **Fused scale‑and‑XOR**: `D += β * Row` kernel operating on `T`‑byte slices; unrolled over 32/64/128 bytes per iteration.  
- **Alpha‑power helpers**: `α^i` vector generator for HDPC/GAMMA (RFC §5.3.3.3).

**Acceptance**
- ≥ 3× vs scalar for large rows (`T ≥ 1024`) on AVX2‑class CPUs.  
- Bit‑exact vs scalar for random β and rows.

---

## Phase 2 — Repair symbol **encoding** (Enc[]), batched & cache‑friendly (RFC §5.3.5.3)

**Why**: Encoding repair symbols is memory‑bound; reduce misses and branch cost.

**Changes**
1. **Tuple caching**: Precompute `(d,a,b,d1,a1,b1)` for a **window of ESIs**; store `b` walks and `PI` indices after modulo adjustments (`while b1 ≥ P`).  
2. **Batched reduction**: Compute **R repair symbols at once** (R=4..16) so each referenced `C[idx]` is read once and XOR‑accumulated into multiple outputs. (Column‑major fusion.)  
3. **Branchless mod maps**: Replace `while (b1 ≥ P)` loops with precomputed mask tables (`P1` map → next `< P` index) to avoid branch mispredictions.  
4. **SIMD XOR**: Process symbol buffers in 64B/128B strides; accumulate in registers; single writeback.  
5. **Prefetch schedule**: Software prefetch `C[b]` 1–2 steps ahead for high `T`.

**Acceptance**
- ≥ 2× throughput vs current single‑symbol Enc[] at `T ≥ 1024`.  
- Tuples generated once per ESI; no correctness changes.

---

## Phase 3 — **Decoder** ingestion & matrix build

**Why**: Fast repair decoding starts with a fast, sparse assembly of its row in `A`.

**Changes**
- **Direct row build**: From cached tuples, generate row structure without re‑deriving modulo loops.  
- **CSR/COO layout** for sparse `A` with pool‑allocated index vectors.  
- **HDPC block**: Build `MT` and `GAMMA` once per block; store as pre‑multiplied `G_HDPC = MT·GAMMA` (RFC §5.3.3.3).  
- **Lazy row ops**: Follow RFC §5.4.2.2 recommendation to **defer** applying row ops until a row is chosen, and batch HDPC ops.

**Acceptance**
- ≥ 1.5× faster row assembly; memory allocations near zero (pools).

---

## Phase 4 — `SolveLinearSystem` redesign (RFC §5.4.2)

**Motivation (profile)**: Forward elimination/back substitution dominate; current sparse/dense split and permutation path cause extra cache misses.

**Algorithmic plan**
1. **Phase‑aware schedule**: Implement RFC’s **five‑phase** approach explicitly (§5.4.2.2–§5.4.2.6):  
   - Phase 1: Grow `I` while tracking `U`/`V`; select rows by r‑nnz and component rules; **defer ops**.  
   - Phase 2: Gaussian elimination on `U_lower` to identity `I_u`.  
   - Phase 3: Apply `X` to re‑sparsify `U_upper`.  
   - Phase 4–5: Zero `U_upper`; triangular solve and cleanup.  
2. **Hybrid kernels**: Use **sparse kernels** (CSR) while avg nnz/row < threshold; switch to **dense tiled** kernels once fill‑in grows.  
3. **Permutation cache**: Keep `c[]`/`d[]` arrays packed; apply permutations lazily to the symbol store instead of shuffling matrix buffers.  
4. **SIMD focus**: Ensure the **dense** region uses fused scale‑and‑XOR kernels from Phase 1; align rows and strip bounds checks via `unsafe` over spans.  
5. **Workspace sizing**: Right‑size `workspace` and `perm` spans based on `L`, avoid reallocation; reuse across blocks.

**Acceptance**
- ≥ 1.7× speedup on blocks where `N ≈ K` and on 5%–20% loss cases.  
- Operation counts and pivot schedule match RFC structure; bit‑exact output.

---

## Phase 5 — Heuristics: **Sparse/Dense** kernel selection

**Policy inputs**: live nnz/row, width of `U`/`V`, HDPC share, `T`, CPU features.

- Start sparse; switch when `(nnz/row ≥ τ1) ∨ (dense_bytes ≥ τ2)`; revert only if density drops below `τ0`.  
- Maintain rolling averages to prevent oscillations; expose tuning knobs.

---

## Phase 6 — Concurrency & streaming

- **Encode**: Parallelize across ESIs in **batches**; each batch uses the fused Enc[] kernel to avoid redundant loads of `C[..]`.  
- **Decode**: Opportunistic parallel XOR for independent rows during batched updates; keep elimination steps sequential where needed to preserve determinism.

---

## Phase 7 — Validation & compliance

- **RFC 6330 checks**: `L=K'+S+H`, `P=L−W`, `P1=prime≥P`; ESI semantics (§3.2/§4.4.2); tuple and Enc[] algorithms (§5.3.5.3–§5.3.5.4); GF(256) arithmetic (§5.7).  
- **Cross‑impl**: Compare against at least one independent implementation for random seeds (ESIs, blocks).  
- **Fuzzing**: Random loss patterns, adversarial rows, near‑singular cases.

---

## Engineering notes tied to the profile

- **Tune Sparse/Dense Kernel Selection** — add nnz‑based switching and hysteresis.  
- **Minimize Redundant Memory Access** — cache tuple results; apply permutations lazily; tile dense updates.  
- **Optimize SIMD Usage** — move SIMD to inner elimination kernels and Enc[]; validate data layout for 32/64‑byte lanes.  
- **Program.Main** — **no changes needed** per profile.

---

## Milestones & deliverables

1. **M1**: GF(256) SIMD kernels + scalar parity; unit tests.  
2. **M2**: Batched Enc[] with tuple cache; micro‑bench parity; ≥2× encoding throughput.  
3. **M3**: Sparse builder + HDPC precompute; lazy row ops; ≥1.5× row assembly.  
4. **M4**: Full solver refactor; ≥1.7× E2E decode speedup.  
5. **M5**: Concurrency options, docs, final validation.

---

## References (pinpoint)

- RFC 6330: §3.2 (FEC Payload ID), §4.4.2 (packet construction), §5.1 (notation), §5.3.3.3 (pre‑coding & parameters), §5.3.3.4.2 (matrix `A`), §5.3.5.3 (Enc[]), §5.3.5.4 (Tuple), §5.6 (Table 2), §5.7 (octet arithmetic), §5.4.2 (decoder phases).
