using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Numerics; // for BitOperations.PopCount

namespace RaptorQ;

public partial class RaptorQ_Version1 : IFountain
{
    private readonly ConcurrentDictionary<FountainOptions, ConcurrentQueue<IFountainEncoder>> _encoderPool = new();
    private readonly ConcurrentDictionary<FountainOptions, ConcurrentQueue<IFountainDecoder>> _decoderPool = new();

    // ========= GF(256) lookup caches =========
    // 64 KiB multiply table (256 rows x 256 entries).
    private static byte[]? s_galoisMultiplyTable;

    // Precomputed nibble LUTs for all 256 factors:
    // For each factor f, we store 32 bytes: [16 low-nibble][16 high-nibble].
    // Total = 256 * 32 = 8192 bytes.
    private static byte[]? s_galoisNibbleLut;

    public IFountainEncoder RentEncoder(in FountainOptions options)
    {
        ConcurrentQueue<IFountainEncoder> queue = _encoderPool.GetOrAdd(options, static _ => new ConcurrentQueue<IFountainEncoder>());

        if (!queue.TryDequeue(out var encoder))
        {
            encoder = new FountainEncoderV1();
            encoder.Initialize(in options);
        }

        return encoder;
    }

    public void ReturnEncoder(IFountainEncoder encoder)
    {
        if (encoder is null)
        {
            throw new ArgumentNullException(nameof(encoder));
        }

        if (encoder is not FountainEncoderV1 concrete)
        {
            throw new ArgumentException("Encoder instance was not created by this implementation.", nameof(encoder));
        }

        if (!_encoderPool.TryGetValue(concrete.Options, out var queue))
        {
            throw new InvalidOperationException("Encoder instance does not match any known pool.");
        }

        queue.Enqueue(concrete);
    }

    public IFountainDecoder RentDecoder(in FountainOptions options)
    {
        ConcurrentQueue<IFountainDecoder> queue = _decoderPool.GetOrAdd(options, static _ => new ConcurrentQueue<IFountainDecoder>());

        if (!queue.TryDequeue(out var decoder))
        {
            decoder = new FountainDecoderV1();
            decoder.Initialize(in options);
        }

        return decoder;
    }

    public void ReturnDecoder(IFountainDecoder decoder)
    {
        if (decoder is null)
        {
            throw new ArgumentNullException(nameof(decoder));
        }

        if (decoder is not FountainDecoderV1 concrete)
        {
            throw new ArgumentException("Decoder instance was not created by this implementation.", nameof(decoder));
        }

        if (!_decoderPool.TryGetValue(concrete.Options, out var queue))
        {
            throw new InvalidOperationException("Decoder instance does not match any known pool.");
        }

        queue.Enqueue(concrete);
    }

    public static void SetSimdEnabled(bool enabled) => Simd.SetEnabled(enabled);

    public static bool IsSimdEnabled => Simd.IsEnabled;

    // =========================
    // Fountain Encoder (V1)
    // =========================

    /// <summary>
    /// Allocation-free after Initialize. Uses RFC 6330 core (RaptorQ_Version1) to produce symbols.
    /// Z=1 (single source block) profile to keep symbol T constant and MTU-friendly.
    /// </summary>
    public class FountainEncoderV1 : IFountainEncoder
    {
        private FountainOptions _opt;
        private int _packetSize;
        private int _headerBytes;
        private int _T; // symbol size
        private bool _initialized;
        private int _maxObjectBytes;
        private int _maxSourceSymbols;

        // Preallocated work buffers sized for max F
        private byte[] _matrix = Array.Empty<byte>();            // L_max * L_max (scratch)
        private byte[] _rhs = Array.Empty<byte>();               // L_max * T     (scratch)
        private byte[] _intermediate = Array.Empty<byte>();      // L_max * T     (output)
        private int[] _workspace = Array.Empty<int>();           // 2 * L_max     (perm + temp)
        private byte[] _sourceStaging = Array.Empty<byte>();     // K_max * T

        // Current object
        private uint _objectId;
        private FountainDescriptor _desc;
        private RaptorQParameterSet _ps;
        private int _K;
        private int _KPrime;
        private int _L;

        private uint _sequence;
        private uint _nextEsi; // 24-bit
        private int _sentCount; // for OTI repeat

        // Lazy compute
        private bool _haveIntermediateComputed;

        public FountainEncoderV1()
        {
        }

        public FountainOptions Options => _opt;

        public void Initialize(in FountainOptions options)
        {
            if (_initialized)
                throw new InvalidOperationException("Already Initialized.");

            _opt = options;
            _packetSize = options.PacketSize;
            _headerBytes = checked(options.HeaderLayout.FixedHeaderBytes + 4); // ObjectId always present
            if (_headerBytes >= _packetSize) throw new ArgumentException("PacketSize too small for header + ObjectId.", nameof(options));
            _T = _packetSize - _headerBytes;

            // Build both GF tables once (64 KiB table + nibble LUTs).
            EnsureGaloisLookupCaches();

            int maxObjectBytes = options.MaxObjectBytes;
            long maxBytesRounded = ((long)maxObjectBytes + _T - 1);
            int K_max = checked((int)(maxBytesRounded / _T));
            if (K_max < 2) K_max = 2;
            var psMax = new RaptorQParameterSet(K_max);
            int L_max = psMax.L;

            _matrix = new byte[checked(L_max * L_max)];
            _rhs = new byte[checked(L_max * _T)];
            _intermediate = new byte[checked(L_max * _T)];
            _workspace = new int[checked(L_max * 2)];
            _sourceStaging = new byte[checked((int)((long)K_max * _T))];

            _maxObjectBytes = maxObjectBytes;
            _maxSourceSymbols = K_max;

            _initialized = true;
        }

        public FountainDescriptor BeginObject(uint objectId, ReadOnlySpan<byte> objectBytes, FountainDescriptor? requested = null)
        {
            if (!_initialized) throw new InvalidOperationException("Initialize must be called first.");
            _objectId = objectId;

            if ((uint)objectBytes.Length > (uint)_maxObjectBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(objectBytes), objectBytes.Length, "Object exceeds maxObjectBytes configured during Initialize.");
            }

            // Z=1 profile
            _K = checked((objectBytes.Length + _T - 1) / _T);
            if (_K < 2) _K = 2; // RFC tables expect at least 2
            if (_K > _maxSourceSymbols)
            {
                throw new ArgumentOutOfRangeException(nameof(objectBytes), objectBytes.Length, "Object requires more symbols than permitted by maxObjectBytes.");
            }
            _ps = new RaptorQParameterSet(_K);
            _KPrime = _ps.KPrime;
            _L = _ps.L;

            // Stage source symbols K*T (zero-padded tail)
            var src = new Span<byte>(_sourceStaging, 0, _K * _T);
            Simd.Clear(src);
            if (!objectBytes.IsEmpty)
            {
                Simd.Copy(src[..objectBytes.Length], objectBytes);
            }

            // Do NOT compute intermediate here: lazy (first repair).
            _haveIntermediateComputed = false;

            // Descriptor and OTI ID
            byte Z = 1;
            byte Al = 4;
            ushort T_ushort = checked((ushort)_T);
            uint F = checked((uint)objectBytes.Length);
            uint otiId = Crc32CComputeForOti(F, T_ushort, Z, Al);
            bool systematic = requested?.Systematic ?? true;

            _desc = new FountainDescriptor(F, T_ushort, Z, Al, systematic, otiId);

            _sequence = 0;
            _nextEsi = 0;
            _sentCount = 0;

            return _desc;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EnsureIntermediateComputed()
        {
            if (_haveIntermediateComputed) return;

            var matrix = new Span<byte>(_matrix, 0, _L * _L);
            var rhs = new Span<byte>(_rhs, 0, _L * _T);
            var interm = new Span<byte>(_intermediate, 0, _L * _T);
            var ws = new Span<int>(_workspace, 0, _L * 2);

            ComputeIntermediateSymbols(new ReadOnlySpan<byte>(_sourceStaging, 0, _K * _T), _T, in _ps, matrix, rhs, interm, ws);

            _haveIntermediateComputed = true;
        }

        public bool TryWriteNextPacket(Span<byte> destination, out FountainPacketInfo info)
        {
            if (destination.Length != _packetSize) throw new ArgumentOutOfRangeException(nameof(destination), "destination length must equal PacketSize");
            if (_L == 0) throw new InvalidOperationException("BeginObject must be called first.");

            // Build flags
            bool includeOtiThisPacket = _opt.EmitOtiInBand && _opt.HeaderLayout.OtiInlineBytes >= 8 && _sentCount < _opt.OtiRepeatCount;
            var flags = FountainHeaderFlags.None;
            if (includeOtiThisPacket) flags |= FountainHeaderFlags.OtiInBand;

            bool emitSystematic = _desc.Systematic && _nextEsi < (uint)_K;
            if (emitSystematic) flags |= FountainHeaderFlags.Systematic;

            // Header
            var headerSpan = destination.Slice(0, _headerBytes);
            WriteHeader(headerSpan, includeOtiThisPacket, flags, _objectId, _desc.OtiId, _sequence, sbn: 0, esi: (int)(_nextEsi & 0xFFFFFFu));

            // Payload (T bytes)
            var payload = destination.Slice(_headerBytes, _T);
            int esiInt = (int)(_nextEsi & 0xFFFFFFu);

            if (emitSystematic)
            {
                // Just copy from staged source
                var src = new ReadOnlySpan<byte>(_sourceStaging, (int)_nextEsi * _T, _T);
                Simd.Copy(payload, src);
            }
            else
            {
                // Need intermediate symbols for repairs (or non-systematic mode)
                EnsureIntermediateComputed();
                GenerateEncodingSymbol(
                    new ReadOnlySpan<byte>(_intermediate, 0, _L * _T), _T, in _ps, esiInt, payload);
            }

            info = new FountainPacketInfo(_objectId, 0, _nextEsi & 0xFFFFFFu, flags, _sequence);

            unchecked { _nextEsi = (_nextEsi + 1) & 0xFFFFFFu; }
            _sequence++;
            _sentCount++;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private void WriteHeader(Span<byte> dst, bool includeOti, FountainHeaderFlags flags, uint objectId, uint otiId, uint sequence, byte sbn, int esi)
        {
            var layout = _opt.HeaderLayout;
            int idx = 0;
            dst[idx++] = layout.Version;
            dst[idx++] = (byte)flags;

            WriteBE32(dst.Slice(idx), objectId); idx += 4;

            if (layout.IncludeOtiId)
            {
                WriteBE32(dst.Slice(idx), otiId); idx += 4;
            }
            if (layout.IncludeSequence)
            {
                WriteBE32(dst.Slice(idx), sequence); idx += 4;
            }
            if (layout.FpiIsRfc32)
            {
                // FEC Payload ID
                WriteFecPayloadId(sbn, esi, dst.Slice(idx)); idx += 4;
            }

            // OTI reserved area (always present; populated only when includeOti)
            if (layout.OtiInlineBytes > 0)
            {
                var otiSeg = dst.Slice(idx, layout.OtiInlineBytes);
                if (includeOti)
                {
                    // Minimal OTI: F(4), T(2), Z(1), Al(1) (8 bytes). Rest zero.
                    Simd.Clear(otiSeg);
                    WriteBE32(otiSeg, _desc.ObjectLength);
                    WriteBE16(otiSeg.Slice(4), _desc.SymbolSize);
                    otiSeg[6] = _desc.SourceBlocks;
                    otiSeg[7] = _desc.Alignment;
                }
                else
                {
                    // Keep zeros to maintain constant T
                    Simd.Clear(otiSeg);
                }
                idx += layout.OtiInlineBytes;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private static void WriteBE32(Span<byte> dst, uint value)
        {
            dst[0] = (byte)(value >> 24);
            dst[1] = (byte)(value >> 16);
            dst[2] = (byte)(value >> 8);
            dst[3] = (byte)(value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private static void WriteBE16(Span<byte> dst, ushort value)
        {
            dst[0] = (byte)(value >> 8);
            dst[1] = (byte)(value);
        }
    }

    // =========================
    // Fountain Decoder (V1)
    // =========================

    /// <summary>
    /// Allocation-free after Initialize. Accepts packets in any order, dedups, and decodes once K' unique symbols are collected.
    /// This implementation targets Z=1 for simplicity (single source block).
    /// </summary>
    public class FountainDecoderV1 : IFountainDecoder
    {
        private FountainOptions _opt;
        private int _packetSize;
        private int _headerBytes;
        private int _T; // symbol size
        private bool _initialized;
        private int _maxObjectBytes;
        private int _maxSourceSymbols;
        private int _maxKPrime;

        // Current object
        private uint _objectId;
        private FountainDescriptor _desc;
        private bool _haveDescriptor;
        private RaptorQParameterSet _ps;
        private int _K, _KPrime, _L;
        private int _rowBase; // S+H cached
        private bool _complete;

        // Work buffers (preallocated for max object length)
        private byte[] _matrix = Array.Empty<byte>();            // L_max * L_max (scratch for solving)
        private byte[] _rhs = Array.Empty<byte>();               // L_max * T     (scratch for solving)
        private byte[] _intermediate = Array.Empty<byte>();      // L_max * T     (output)
        private int[] _workspace = Array.Empty<int>();           // 2 * L_max     (perm + temp)

        // NEW: stable "base" copies we incrementally maintain per object
        private byte[] _matrixBase = Array.Empty<byte>();        // L_max * L_max (LDPC+HDPC + current encoding rows)
        private byte[] _rhsBase = Array.Empty<byte>();           // L_max * T     (prefix zeros + received symbols)

        private byte[] _recvSymbols = Array.Empty<byte>();       // K'_max * T
        private int[] _recvIds = Array.Empty<int>();             // K'_max internal ids
        private int _recvCount;
        private int _replaceBase;
        private int _nextReplaceIndex;

        // Solve attempt gating (avoid heavy solves on every packet under loss)
        private int _solveRetryStride;           // attempt every N replacements after the first full set
        private int _replaceSinceLastSolve;
        private bool _triedInitialSolve;

        private int[] _esiSet = Array.Empty<int>();              // open-addressing set for dedup (stores ESI 24-bit)
        private int _esiMask;                                    // length-1 (power of two minus one)

        private byte[] _decodedObject = Array.Empty<byte>();     // maxObjectBytes
        private int _decodedLength;

        // Fast-path for systematic no-loss: bitset and counter
        private ulong[] _sysBitmap = Array.Empty<ulong>();       // (K_max + 63) / 64
        private int _sysUniqueCount;

        public FountainDecoderV1()
        {
        }

        public FountainOptions Options => _opt;

        public void Initialize(in FountainOptions options)
        {
            if (_initialized)
                throw new InvalidOperationException("Already Initialized.");

            _opt = options;
            _packetSize = options.PacketSize;
            _headerBytes = checked(options.HeaderLayout.FixedHeaderBytes + 4); // ObjectId always present
            if (_headerBytes >= _packetSize) throw new ArgumentException("PacketSize too small for header + ObjectId.", nameof(options));
            _T = _packetSize - _headerBytes;

            // Build both GF tables once (64 KiB table + nibble LUTs).
            EnsureGaloisLookupCaches();

            int maxObjectBytes = options.MaxObjectBytes;
            long maxBytesRounded = ((long)maxObjectBytes + _T - 1);
            int K_max = checked((int)(maxBytesRounded / _T));
            if (K_max < 2) K_max = 2;
            var psMax = new RaptorQParameterSet(K_max);
            int L_max = psMax.L;
            int KPrime_max = psMax.KPrime;
            _maxKPrime = KPrime_max;

            // Scratch (solve) areas
            _matrix = new byte[checked(L_max * L_max)];
            _rhs = new byte[checked(L_max * _T)];
            _intermediate = new byte[checked(L_max * _T)];
            _workspace = new int[checked(L_max * 2)];

            // Bases we maintain incrementally across ingest
            _matrixBase = new byte[checked(L_max * L_max)];
            _rhsBase = new byte[checked(L_max * _T)];

            _recvSymbols = new byte[checked((int)((long)KPrime_max * _T))];
            _recvIds = new int[KPrime_max];

            int setSize = 1;
            while (setSize < (KPrime_max << 1)) setSize <<= 1;
            _esiSet = new int[setSize];
            for (int i = 0; i < setSize; i++) _esiSet[i] = -1;
            _esiMask = setSize - 1;

            int decodedCapacity = checked((int)((long)K_max * _T));
            _decodedObject = new byte[decodedCapacity];

            // Systematic fast-path bitset (preallocated; cleared on Reset/BeginObject)
            _sysBitmap = new ulong[((K_max + 63) >> 6)];

            _maxObjectBytes = maxObjectBytes;
            _maxSourceSymbols = K_max;

            _initialized = true;
            Reset();
        }

        public void BeginObject(uint objectId, in FountainDescriptor descriptor)
        {
            if (!_initialized) throw new InvalidOperationException("Initialize first.");
            Reset();
            _objectId = objectId;
            _desc = descriptor;
            if (descriptor.SourceBlocks != 1) throw new NotSupportedException("This decoder implementation supports Z=1 only.");
            if (descriptor.SymbolSize != _T) throw new InvalidOperationException("Descriptor symbol size does not match configured PacketSize/header.");
            if (descriptor.ObjectLength > (uint)_maxObjectBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(descriptor), "Descriptor exceeds maxObjectBytes configured during Initialize.");
            }
            _K = checked((int)((descriptor.ObjectLength + descriptor.SymbolSize - 1) / descriptor.SymbolSize));
            if (_K < 2) _K = 2;
            if (_K > _maxSourceSymbols)
            {
                throw new ArgumentOutOfRangeException(nameof(descriptor), "Descriptor requires more symbols than configured capacity.");
            }
            _ps = new RaptorQParameterSet(_K);
            _KPrime = _ps.KPrime;
            if (_KPrime > _maxKPrime)
            {
                throw new ArgumentOutOfRangeException(nameof(descriptor), "Descriptor exceeds decoder capacity.");
            }
            _L = _ps.L;
            _rowBase = _ps.S + _ps.H;
            _haveDescriptor = true;
            _replaceBase = _K < _KPrime ? _K : 0;
            if (_replaceBase >= _KPrime) _replaceBase = 0;
            _nextReplaceIndex = _replaceBase;

            // Initialize bases for this object: LDPC+HDPC prefix; zero RHS.
            var baseM = new Span<byte>(_matrixBase, 0, _L * _L);
            Simd.Clear(baseM);
            PopulateLdpcRows(baseM, in _ps);
            PopulateHdpcRows(baseM, in _ps);
            var baseR = new Span<byte>(_rhsBase, 0, _L * _T);
            Simd.Clear(baseR);

            // Solve gating: attempt immediately when we first reach K′, then every few replacements.
            _triedInitialSolve = false;
            _replaceSinceLastSolve = 0;
            _solveRetryStride = _KPrime <= 128 ? 4 : (_KPrime <= 512 ? 8 : 16);

            // Clear systematic fast-path state
            Array.Clear(_sysBitmap, 0, _sysBitmap.Length);
            _sysUniqueCount = 0;
        }

        public DecodeAccept Ingest(ReadOnlySpan<byte> packet, out FountainPacketInfo info)
        {
            if (!_initialized) throw new InvalidOperationException("Initialize first.");
            if (packet.Length != _packetSize) { info = default; return DecodeAccept.IgnoredBadHeader; }

            byte version = packet[0];
            var flags = (FountainHeaderFlags)packet[1];
            if (version != _opt.HeaderLayout.Version) { info = default; return DecodeAccept.IgnoredBadHeader; }

            int idx = 2;
            uint objectId = 0;
            uint otiId = 0;
            uint sequence = 0;
            objectId = ReadBE32(packet.Slice(idx)); idx += 4;
            if (_opt.HeaderLayout.IncludeOtiId) { otiId = ReadBE32(packet.Slice(idx)); idx += 4; }
            if (_opt.HeaderLayout.IncludeSequence) { sequence = ReadBE32(packet.Slice(idx)); idx += 4; }

            byte sbn = 0; int esi = 0;
            if (_opt.HeaderLayout.FpiIsRfc32)
            {
                ReadFecPayloadId(packet.Slice(idx, 4), out sbn, out esi);
                idx += 4;
            }

            // Inline OTI?
            if (_opt.HeaderLayout.OtiInlineBytes > 0)
            {
                var otiSeg = packet.Slice(idx, _opt.HeaderLayout.OtiInlineBytes);
                idx += _opt.HeaderLayout.OtiInlineBytes;

                if ((flags & FountainHeaderFlags.OtiInBand) != 0 && !_opt.RequireOtiOutOfBand && !_haveDescriptor)
                {
                    if (_opt.HeaderLayout.OtiInlineBytes >= 8)
                    {
                        uint F = ReadBE32(otiSeg);
                        ushort T = ReadBE16(otiSeg.Slice(4));
                        byte Z = otiSeg[6];
                        byte Al = otiSeg[7];
                        uint computedOtiId = Crc32CComputeForOti(F, T, Z, Al);
                        // sanity checks
                        if (T != _T) { info = default; return DecodeAccept.IgnoredBadHeader; }
                        if (F > (uint)_maxObjectBytes) { info = default; return DecodeAccept.IgnoredBadHeader; }
                        // Start object implicitly
                        var desc = new FountainDescriptor(F, T, Z, Al, (flags & FountainHeaderFlags.Systematic) != 0, computedOtiId);
                        BeginObject(objectId, in desc);
                    }
                }
            }

            info = new FountainPacketInfo(objectId, sbn, (uint)(esi & 0xFFFFFF), flags, sequence);

            // Object routing
            if (_haveDescriptor)
            {
                if (objectId != _objectId) return DecodeAccept.IgnoredWrongObject;
            }
            else
            {
                if (_opt.RequireOtiOutOfBand) return DecodeAccept.IgnoredBadHeader;
                return DecodeAccept.IgnoredBadHeader;
            }

            if (_complete) return DecodeAccept.Completed;
            if (sbn != 0) return DecodeAccept.IgnoredBadHeader; // Z=1 only

            // Dedup by ESI (24-bit)
            uint uesi = (uint)(esi & 0xFFFFFF);
            if (!InsertEsi((int)uesi)) return DecodeAccept.Duplicate;

            ReadOnlySpan<byte> payload = packet.Slice(_headerBytes, _T);

            // ===== Systematic no-loss fast-path =====
            if ((flags & FountainHeaderFlags.Systematic) != 0)
            {
                if (TryAcceptSystematic(esi, payload))
                {
                    if (_complete)
                        return DecodeAccept.Completed; // finished with zero matrix work
                }
            }
            // ========================================

            // Accept symbol; keep K' symbols in a working set
            bool attemptSolve = false;
            int symbolId = TranslateEncodingSymbolId(in _ps, esi);

            if (_recvCount < _KPrime)
            {
                int idxInSet = _recvCount;

                var dstSym = new Span<byte>(_recvSymbols, idxInSet * _T, _T);
                Simd.Copy(dstSym, payload);
                _recvIds[idxInSet] = symbolId;
                _recvCount++;

                // Update bases (matrix+rhs) for the new row
                int absRow = _rowBase + idxInSet;
                var rowSpan = new Span<byte>(_matrixBase, absRow * _L, _L);
                Simd.Clear(rowSpan);
                WriteEncodingRow(new Span<byte>(_matrixBase, 0, _L * _L), _L, absRow, in _ps, symbolId);

                Simd.Copy(new Span<byte>(_rhsBase, absRow * _T, _T), payload);

                if (_recvCount == _KPrime)
                {
                    attemptSolve = true; // first full set — try immediately
                    _triedInitialSolve = true;
                    _replaceSinceLastSolve = 0;
                }
            }
            else if (_KPrime > 0)
            {
                int index = _nextReplaceIndex;
                if ((uint)index >= (uint)_KPrime)
                {
                    index %= _KPrime;
                    _nextReplaceIndex = index;
                }

                // Replace in working set
                var dstSym = new Span<byte>(_recvSymbols, index * _T, _T);
                Simd.Copy(dstSym, payload);
                _recvIds[index] = symbolId;

                // Update bases (matrix+rhs) for replaced row
                int absRow = _rowBase + index;
                var rowSpan = new Span<byte>(_matrixBase, absRow * _L, _L);
                Simd.Clear(rowSpan);
                WriteEncodingRow(new Span<byte>(_matrixBase, 0, _L * _L), _L, absRow, in _ps, symbolId);

                Simd.Copy(new Span<byte>(_rhsBase, absRow * _T, _T), payload);

                int next = index + 1;
                if (next >= _KPrime)
                {
                    next = _replaceBase;
                    if (next >= _KPrime)
                    {
                        next = 0;
                    }
                }
                _nextReplaceIndex = next;

                // Gated attempts after first full set to avoid thrashing
                if (_triedInitialSolve)
                {
                    _replaceSinceLastSolve++;
                    if (_replaceSinceLastSolve >= _solveRetryStride)
                    {
                        attemptSolve = true;
                        _replaceSinceLastSolve = 0;
                    }
                }
            }

            if (attemptSolve && TryDecode())
            {
                _complete = true;
                return DecodeAccept.Completed;
            }

            return DecodeAccept.Accepted;
        }

        public bool IsComplete => _complete;

        public ReadOnlySpan<byte> GetObjectSpan()
        {
            if (!_complete) return ReadOnlySpan<byte>.Empty;
            return new ReadOnlySpan<byte>(_decodedObject, 0, _decodedLength);
        }

        public int CopyObject(Span<byte> destination)
        {
            if (!_complete) return 0;
            int n = Math.Min(destination.Length, _decodedLength);
            Simd.Copy(destination, new ReadOnlySpan<byte>(_decodedObject, 0, n));
            return n;
        }

        public DecodeProgress Progress => new DecodeProgress((uint)_recvCount, (uint)(_KPrime));

        public void Reset()
        {
            _haveDescriptor = false;
            _complete = false;
            _recvCount = 0;
            _replaceBase = 0;
            _nextReplaceIndex = 0;
            for (int i = 0; i < _esiSet.Length; i++) _esiSet[i] = -1;
            _decodedLength = 0;

            if (_sysBitmap.Length != 0)
            {
                Array.Clear(_sysBitmap, 0, _sysBitmap.Length);
            }
            _sysUniqueCount = 0;

            _triedInitialSolve = false;
            _replaceSinceLastSolve = 0;
        }

        // -------------------------
        // Internal helpers
        // -------------------------

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryAcceptSystematic(int esi, ReadOnlySpan<byte> payload)
        {
            if (esi < 0 || esi >= _K) return false;

            int word = esi >> 6;
            ulong mask = 1UL << (esi & 63);
            ulong old = _sysBitmap[word];
            if ((old & mask) != 0) return false; // already have

            _sysBitmap[word] = old | mask;

            // copy directly into final object buffer
            var dst = new Span<byte>(_decodedObject, esi * _T, _T);
            Simd.Copy(dst, payload);

            _sysUniqueCount++;
            if (_sysUniqueCount == _K)
            {
                _decodedLength = checked((int)_desc.ObjectLength);
                _complete = true;
            }
            return true;
        }

        private bool TryDecode()
        {
            Debug.Assert(_recvCount >= _KPrime);

            int L = _L;

            // Copy bases into scratch and solve
            var matrix = new Span<byte>(_matrix, 0, L * L);
            var rhs = new Span<byte>(_rhs, 0, L * _T);
            Simd.Copy(matrix, new ReadOnlySpan<byte>(_matrixBase, 0, L * L));
            Simd.Copy(rhs, new ReadOnlySpan<byte>(_rhsBase, 0, L * _T));

            var interm = new Span<byte>(_intermediate, 0, L * _T);
            var ws = new Span<int>(_workspace, 0, L * 2);

            try
            {
                SolveLinearSystem(matrix, rhs, _T, in _ps, interm, ws);
            }
            catch
            {
                return false; // not solvable yet; wait for more replacements
            }

            // Rebuild the original object: generate K source symbols then trim to F
            int totalBytes = _K * _T;
            if (_decodedObject.Length < totalBytes) return false; // should not happen
            var outSpan = new Span<byte>(_decodedObject, 0, totalBytes);
            for (int esi = 0; esi < _K; esi++)
            {
                var dst = outSpan.Slice(esi * _T, _T);
                GenerateEncodingSymbol(interm, _T, in _ps, esi, dst);
            }

            _decodedLength = checked((int)_desc.ObjectLength);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private static void ToggleUnitEntry(Span<byte> matrix, int rowStride, int rowIndex, int columnIndex)
        {
            int offset = (rowIndex * rowStride) + columnIndex;
            matrix[offset] = (byte)(matrix[offset] ^ 1);
        }

        // Writes a single encoding row for a given internal symbol id into the matrix.
        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private static void WriteEncodingRow(Span<byte> matrix, int rowStride, int absoluteRow, in RaptorQParameterSet parameters, int internalId)
        {
            int w = parameters.W;
            int p = parameters.P;
            int p1 = parameters.P1;

            var tuple = TupleGeneratorCreate(in parameters, (uint)internalId);
            int degree = tuple.Degree;
            if (degree > 0)
            {
                int current = tuple.B;
                ToggleUnitEntry(matrix, rowStride, absoluteRow, current);
                int increment = tuple.A;
                for (int j = 1; j < degree; j++)
                {
                    current += increment;
                    if (current >= w) current -= w;
                    ToggleUnitEntry(matrix, rowStride, absoluteRow, current);
                }
            }

            int extendedDegree = tuple.ExtendedDegree;
            if (extendedDegree > 0 && p > 0)
            {
                int extendedIndex = tuple.ExtendedB;
                int extendedIncrement = tuple.ExtendedA;
                NormalizeExtendedIndex(ref extendedIndex, extendedIncrement, p, p1);
                ToggleUnitEntry(matrix, rowStride, absoluteRow, w + extendedIndex);

                for (int j = 1; j < extendedDegree; j++)
                {
                    extendedIndex = (extendedIndex + extendedIncrement) % p1;
                    NormalizeExtendedIndex(ref extendedIndex, extendedIncrement, p, p1);
                    ToggleUnitEntry(matrix, rowStride, absoluteRow, w + extendedIndex);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private static uint ReadBE32(ReadOnlySpan<byte> src)
        {
            return (uint)(src[0] << 24 | src[1] << 16 | src[2] << 8 | src[3]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private static ushort ReadBE16(ReadOnlySpan<byte> src)
        {
            return (ushort)(src[0] << 8 | src[1]);
        }

        // Very small open-addressing set for 24-bit ESI dedup. Returns false if already present.
        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private bool InsertEsi(int esi)
        {
            int mask = _esiMask;
            if (mask == 0)
            {
                ref int slotRef = ref _esiSet[0];
                if (slotRef == esi)
                {
                    return false;
                }

                slotRef = esi;
                return true;
            }

            uint maskValue = (uint)mask;
            uint hash = HashMix((uint)esi);
            uint slot = hash & maskValue;
            uint step = ((hash >> 16) | 1u) & maskValue;

            while (true)
            {
                ref int entry = ref _esiSet[(int)slot];
                int current = entry;
                if (current == -1)
                {
                    entry = esi;
                    return true;
                }

                if (current == esi)
                {
                    return false;
                }

                slot = (slot + step) & maskValue;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private static uint HashMix(uint value)
        {
            unchecked
            {
                value += 0x9E3779B9u;
                value ^= value >> 16;
                value *= 0x85EBCA6Bu;
                value ^= value >> 13;
                value *= 0xC2B2AE35u;
                value ^= value >> 16;
                value *= 0x9E3779B1u;
                value ^= value >> 15;
                return value;
            }
        }
    }

    // ========= GF(256) tables: creation & accessors =========

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte[] GetGaloisMultiplyTable()
    {
        return Volatile.Read(ref s_galoisMultiplyTable) ?? EnsureGaloisFieldMultiplyTable();
    }

    // getter for nibble LUTs (build-once).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte[] GetGaloisNibbleLut()
    {
        return Volatile.Read(ref s_galoisNibbleLut) ?? EnsureGaloisNibbleTables();
    }

    /// <summary>
    /// Ensures both the 64 KiB multiply table and the nibble LUTs exist.
    /// Called during Initialize; hot paths remain allocation-free.
    /// </summary>
    private static void EnsureGaloisLookupCaches()
    {
        EnsureGaloisFieldMultiplyTable();
        EnsureGaloisNibbleTables();
    }

    private static byte[] EnsureGaloisFieldMultiplyTable()
    {
        var existing = Volatile.Read(ref s_galoisMultiplyTable);
        if (existing is not null)
        {
            return existing;
        }

        byte[] created = CreateGaloisFieldMultiplyTable();
        byte[]? prior = Interlocked.CompareExchange(ref s_galoisMultiplyTable, created, null);
        return prior ?? created;
    }

    // build nibble LUTs once (depends on multiply table rows).
    private static byte[] EnsureGaloisNibbleTables()
    {
        var existing = Volatile.Read(ref s_galoisNibbleLut);
        if (existing is not null) return existing;

        // Ensure main table is available (row references depend on it).
        EnsureGaloisFieldMultiplyTable();

        // For factor f, layout is: [offset = f*32] -> 16 bytes (low nibble), 16 bytes (high nibble)
        byte[] nibs = new byte[256 * 32];
        ref byte baseRef = ref MemoryMarshal.GetArrayDataReference(nibs);

        for (int factor = 0; factor < 256; factor++)
        {
            ref byte rowRef = ref GetGaloisMultiplyRow((byte)factor);
            int offset = factor << 5; // *32
            for (int nib = 0; nib < 16; nib++)
            {
                // low nibble: index nib
                Unsafe.Add(ref baseRef, offset + nib) = Unsafe.Add(ref rowRef, nib);
                // high nibble: index (nib << 4)
                Unsafe.Add(ref baseRef, offset + 16 + nib) = Unsafe.Add(ref rowRef, nib << 4);
            }
        }

        byte[]? prior = Interlocked.CompareExchange(ref s_galoisNibbleLut, nibs, null);
        return prior ?? nibs;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref byte GetGaloisMultiplyRow(byte multiplier)
    {
        byte[] table = GetGaloisMultiplyTable();
        ref byte baseRef = ref MemoryMarshal.GetArrayDataReference(table);
        return ref Unsafe.Add(ref baseRef, multiplier << 8);
    }

    private static byte[] CreateGaloisFieldMultiplyTable()
    {
        byte[] table = new byte[256 * 256];
        for (int left = 1; left < 256; left += 1)
        {
            int leftIndex = left << 8;
            int leftLog = Rfc6330Tables.OctLog[left];
            for (int right = 1; right < 256; right += 1)
            {
                int logSum = leftLog + Rfc6330Tables.OctLog[right];
                if (logSum >= GaloisField256GeneratorOrder)
                {
                    logSum -= GaloisField256GeneratorOrder;
                }

                table[leftIndex | right] = Rfc6330Tables.OctExp[logSum];
            }
        }

        return table;
    }

    // Helper: nibble-LUT refs for a given factor (low/high)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref byte GetNibbleLowRef(byte factor)
    {
        byte[] lut = GetGaloisNibbleLut();
        ref byte baseRef = ref MemoryMarshal.GetArrayDataReference(lut);
        return ref Unsafe.Add(ref baseRef, factor << 5); // *32
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref byte GetNibbleHighRef(byte factor)
    {
        return ref Unsafe.Add(ref GetNibbleLowRef(factor), 16);
    }

    // =========================
    // CRC32C for OTI Id
    // =========================

    internal static readonly uint[] _crc32CTable = CreateTable();

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static uint Crc32CCompute(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            uint idx = (crc ^ data[i]) & 0xFFu;
            crc = _crc32CTable[idx] ^ (crc >> 8);
        }
        return ~crc;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static uint Crc32CComputeForOti(uint F, ushort T, byte Z, byte Al)
    {
        Span<byte> buf = stackalloc byte[8];
        buf[0] = (byte)(F >> 24);
        buf[1] = (byte)(F >> 16);
        buf[2] = (byte)(F >> 8);
        buf[3] = (byte)(F);
        buf[4] = (byte)(T >> 8);
        buf[5] = (byte)(T);
        buf[6] = Z;
        buf[7] = Al;
        return Crc32CCompute(buf);
    }

    internal static uint[] CreateTable()
    {
        const uint poly = 0x82F63B78u; // reflected 0x1EDC6F41
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int j = 0; j < 8; j++)
            {
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? poly : 0);
            }
            table[i] = crc;
        }
        return table;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void ComputeIntermediateSymbols(
        ReadOnlySpan<byte> sourceSymbols,
        int symbolSize,
        in RaptorQParameterSet parameters,
        Span<byte> matrix,
        Span<byte> rightHandSide,
        Span<byte> intermediateSymbols,
        Span<int> workspace)
    {
        // Build system and solve without I/O or heap traffic.
        BuildLinearSystem(sourceSymbols, symbolSize, in parameters, matrix, rightHandSide);
        SolveLinearSystem(matrix, rightHandSide, symbolSize, in parameters, intermediateSymbols, workspace);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void GenerateEncodingSymbol(
        ReadOnlySpan<byte> intermediateSymbols,
        int symbolSize,
        in RaptorQParameterSet parameters,
        int encodingSymbolId,
        Span<byte> destination)
    {
        int internalSymbolId = TranslateEncodingSymbolId(in parameters, encodingSymbolId);
        TupleData tuple = TupleGeneratorCreate(in parameters, (uint)internalSymbolId);
        GenerateEncodingSymbol(in parameters, intermediateSymbols, symbolSize, in tuple, destination);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int DegreeDistributionSample(uint value, int symbolCount)
    {
        const uint Precision = 1u << 20;

        if (symbolCount < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolCount), symbolCount, "Symbol count must be at least 2.");
        }

        uint boundedValue = value % Precision;
        ReadOnlySpan<int> cumulative = Rfc6330Tables.DegreeCumulative;

        int degree = 1;
        int length = cumulative.Length;
        while (degree < length)
        {
            if (boundedValue < (uint)cumulative[degree])
            {
                break;
            }

            degree += 1;
        }

        if (degree >= length)
        {
            degree = length - 1;
        }

        int maximumDegree = symbolCount - 2;
        if (maximumDegree < 1)
        {
            maximumDegree = 1;
        }

        if (degree > maximumDegree)
        {
            degree = maximumDegree;
        }

        return degree;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void GenerateEncodingSymbol(
        in RaptorQParameterSet parameters,
        ReadOnlySpan<byte> intermediateSymbols,
        int symbolSize,
        in TupleData tuple,
        Span<byte> destination)
    {
        if (symbolSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolSize), symbolSize, "Symbol size must be positive.");
        }

        if (destination.Length != symbolSize)
        {
            throw new ArgumentOutOfRangeException(nameof(destination), destination.Length, "Destination span length must equal symbol size.");
        }

        int expectedByteCount = parameters.L * symbolSize;
        if (intermediateSymbols.Length < expectedByteCount)
        {
            throw new ArgumentOutOfRangeException(nameof(intermediateSymbols), intermediateSymbols.Length, "Insufficient intermediate symbol data supplied.");
        }

        int w = parameters.W;
        int p = parameters.P;
        int p1 = parameters.P1;

        int b = tuple.B;
        if (b < 0 || b >= w)
        {
            throw new ArgumentOutOfRangeException(nameof(tuple), b, "Tuple parameter b must be in [0, W).");
        }

        ReadOnlySpan<byte> current = GetSymbolSpan(intermediateSymbols, b, symbolSize);
        Simd.Copy(destination, current);

        int degree = tuple.Degree;
        int a = tuple.A;
        for (int j = 1; j < degree; j += 1)
        {
            b += a;
            if (b >= w)
            {
                b -= w;
            }

            current = GetSymbolSpan(intermediateSymbols, b, symbolSize);
            SymbolXor(destination, current);
        }

        int extendedDegree = tuple.ExtendedDegree;
        if (extendedDegree > 0 && p > 0)
        {
            int b1 = tuple.ExtendedB;
            int a1 = tuple.ExtendedA;

            NormalizeExtendedIndex(ref b1, a1, p, p1);
            current = GetSymbolSpan(intermediateSymbols, w + b1, symbolSize);
            SymbolXor(destination, current);

            for (int j = 1; j < extendedDegree; j += 1)
            {
                b1 = (b1 + a1) % p1;
                NormalizeExtendedIndex(ref b1, a1, p, p1);
                current = GetSymbolSpan(intermediateSymbols, w + b1, symbolSize);
                SymbolXor(destination, current);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int TranslateEncodingSymbolId(in RaptorQParameterSet p, int esi)
    {
        if (esi < 0) throw new ArgumentOutOfRangeException(nameof(esi), esi, "ESI must be non-negative.");
        return esi < p.K ? esi : esi + (p.KPrime - p.K);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static ReadOnlySpan<byte> GetSymbolSpan(ReadOnlySpan<byte> intermediateSymbols, int index, int symbolSize)
    {
        int offset = index * symbolSize;
        return intermediateSymbols.Slice(offset, symbolSize);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void NormalizeExtendedIndex(ref int index, int increment, int p, int p1)
    {
        while (index >= p)
        {
            index = (index + increment) % p1;
        }
    }

    internal const int GaloisField256GeneratorOrder = 255;

    internal static byte GaloisField256Multiply(byte left, byte right)
    {
        if ((left | right) == 0)
        {
            return 0;
        }

        ref byte rowRef = ref GetGaloisMultiplyRow(left);
        return Unsafe.Add(ref rowRef, (int)right);
    }

    internal static byte GaloisField256Divide(byte numerator, byte denominator)
    {
        if (denominator == 0)
        {
            throw new DivideByZeroException("Attempted to divide by zero in GF(256).");
        }

        if (numerator == 0)
        {
            return 0;
        }

        int logDiff = Rfc6330Tables.OctLog[numerator] - Rfc6330Tables.OctLog[denominator];
        if (logDiff < 0)
        {
            logDiff += GaloisField256GeneratorOrder;
        }

        return Rfc6330Tables.OctExp[logDiff];
    }

    internal const byte IntermediateBuilderAlphaOctet = 2;

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void CreateExtendedSourceBlock(ReadOnlySpan<byte> sourceSymbols, int symbolSize, in RaptorQParameterSet parameters, Span<byte> destination)
    {
        if (symbolSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolSize), symbolSize, "Symbol size must be positive.");
        }

        int expectedSourceBytes = parameters.K * symbolSize;
        if (sourceSymbols.Length != expectedSourceBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceSymbols), sourceSymbols.Length, "Source symbol payload length does not match K * T.");
        }

        int expectedDestinationBytes = parameters.KPrime * symbolSize;
        if (destination.Length != expectedDestinationBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(destination), destination.Length, "Destination span length must equal K\' * T.");
        }

        Simd.Copy(destination[..sourceSymbols.Length], sourceSymbols);
        Simd.Clear(destination.Slice(sourceSymbols.Length));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void CreateRightHandSide(ReadOnlySpan<byte> extendedSourceBlock, int symbolSize, in RaptorQParameterSet parameters, Span<byte> destination)
    {
        if (symbolSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolSize), symbolSize, "Symbol size must be positive.");
        }

        int expectedSourceLength = parameters.KPrime * symbolSize;
        if (extendedSourceBlock.Length != expectedSourceLength)
        {
            throw new ArgumentOutOfRangeException(nameof(extendedSourceBlock), extendedSourceBlock.Length, "Extended source block length must equal K\' * T.");
        }

        int expectedDestinationLength = parameters.L * symbolSize;
        if (destination.Length != expectedDestinationLength)
        {
            throw new ArgumentOutOfRangeException(nameof(destination), destination.Length, "Destination span must supply room for L * T bytes.");
        }

        int prefixSymbols = parameters.S + parameters.H;
        int prefixBytes = prefixSymbols * symbolSize;
        Simd.Clear(destination.Slice(0, prefixBytes));
        Simd.Copy(destination.Slice(prefixBytes), extendedSourceBlock);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void PopulateLdpcRows(Span<byte> matrix, in RaptorQParameterSet parameters)
    {
        int totalSymbols = parameters.L;
        int totalEntries = totalSymbols * totalSymbols;
        if (matrix.Length < totalEntries && matrix.Length != (parameters.S + parameters.H) * totalSymbols)
        {
            throw new ArgumentOutOfRangeException(nameof(matrix), matrix.Length, "Matrix span must supply L x L or (S+H) x L entries.");
        }

        int s = parameters.S;
        if (s == 0)
        {
            return;
        }

        int rowStride = totalSymbols;
        int identityColumnBase = parameters.B;
        for (int row = 0; row < s; row += 1)
        {
            int identityColumn = identityColumnBase + row;
            ToggleUnitEntry(matrix, rowStride, row, identityColumn);
        }

        int nonLdpcColumnCount = parameters.B;
        for (int column = 0; column < nonLdpcColumnCount; column += 1)
        {
            int step = 1 + (column / s);
            int rowIndex = column % s;
            ToggleUnitEntry(matrix, rowStride, rowIndex, column);

            rowIndex += step;
            rowIndex %= s;
            ToggleUnitEntry(matrix, rowStride, rowIndex, column);

            rowIndex += step;
            rowIndex %= s;
            ToggleUnitEntry(matrix, rowStride, rowIndex, column);
        }

        int p = parameters.P;
        if (p == 0)
        {
            return;
        }

        int w = parameters.W;
        for (int row = 0; row < s; row += 1)
        {
            int columnA = w + (row % p);
            int columnB = w + ((row + 1) % p);
            ToggleUnitEntry(matrix, rowStride, row, columnA);
            ToggleUnitEntry(matrix, rowStride, row, columnB);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void PopulateHdpcRows(Span<byte> matrix, in RaptorQParameterSet parameters)
    {
        int totalSymbols = parameters.L;
        int totalEntries = totalSymbols * totalSymbols;
        if (matrix.Length < totalEntries && matrix.Length != (parameters.S + parameters.H) * totalSymbols)
        {
            throw new ArgumentOutOfRangeException(nameof(matrix), matrix.Length, "Matrix span must supply L x L or (S+H) x L entries.");
        }

        int h = parameters.H;
        if (h == 0)
        {
            return;
        }

        int rowStride = totalSymbols;
        int rowBase = parameters.S;
        int identityColumnStart = totalSymbols - h;
        int columnCount = parameters.KPrime + parameters.S;
        if (columnCount <= 0)
        {
            throw new InvalidOperationException("Invalid column count for HDPC block.");
        }

        int lastColumnIndex = columnCount - 1;
        Span<byte> accumulator = stackalloc byte[h];
        Span<byte> mtColumn = stackalloc byte[h];

        FillMtColumn(lastColumnIndex, mtColumn, in parameters);
        Simd.Copy(accumulator, mtColumn);
        WriteHdpcColumn(matrix, rowStride, rowBase, lastColumnIndex, accumulator);

        for (int column = lastColumnIndex - 1; column >= 0; column -= 1)
        {
            MultiplyColumnByAlpha(accumulator);
            FillMtColumn(column, mtColumn, in parameters);
            AddColumn(accumulator, mtColumn);
            WriteHdpcColumn(matrix, rowStride, rowBase, column, accumulator);
        }

        for (int row = 0; row < h; row += 1)
        {
            int absoluteRow = rowBase + row;
            int identityColumn = identityColumnStart + row;
            matrix[(absoluteRow * rowStride) + identityColumn] = 1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void PopulateEncodingRows(Span<byte> matrix, in RaptorQParameterSet parameters)
    {
        int totalSymbols = parameters.L;
        int totalEntries = totalSymbols * totalSymbols;
        if (matrix.Length < totalEntries)
        {
            throw new ArgumentOutOfRangeException(nameof(matrix), matrix.Length, "Matrix span must supply L x L entries.");
        }

        int kPrime = parameters.KPrime;
        if (kPrime == 0)
        {
            return;
        }

        int rowStride = totalSymbols;
        int rowBase = parameters.S + parameters.H;
        int w = parameters.W;
        int p = parameters.P;
        int p1 = parameters.P1;

        for (int index = 0; index < kPrime; index += 1)
        {
            int absoluteRow = rowBase + index;
            TupleData tuple = TupleGeneratorCreate(parameters, (uint)index);
            int degree = tuple.Degree;
            if (degree > 0)
            {
                int current = tuple.B;
                ToggleUnitEntry(matrix, rowStride, absoluteRow, current);
                int increment = tuple.A;
                for (int j = 1; j < degree; j += 1)
                {
                    current += increment;
                    if (current >= w)
                    {
                        current -= w;
                    }

                    ToggleUnitEntry(matrix, rowStride, absoluteRow, current);
                }
            }

            int extendedDegree = tuple.ExtendedDegree;
            if (extendedDegree <= 0 || p == 0)
            {
                continue;
            }

            int extendedIndex = tuple.ExtendedB;
            int extendedIncrement = tuple.ExtendedA;
            NormalizeExtendedIndex(ref extendedIndex, extendedIncrement, p, p1);
            ToggleUnitEntry(matrix, rowStride, absoluteRow, w + extendedIndex);

            for (int j = 1; j < extendedDegree; j += 1)
            {
                extendedIndex = (extendedIndex + extendedIncrement) % p1;
                NormalizeExtendedIndex(ref extendedIndex, extendedIncrement, p, p1);
                ToggleUnitEntry(matrix, rowStride, absoluteRow, w + extendedIndex);
            }
        }
    }

    // =========================================================
    // Optimized solver (Gaussian elimination over GF(256))
    // Now: Forward elimination (lower only) + Back substitution
    // =========================================================

    // Densification heuristic: require a wide segment and enough non-zeros
    private const int DenseMinSegmentWidth = 256;
    private const int DenseCrossoverMinNonZeros = 96;
    // Choose dense when: nonZeroCount * DenseCrossoverNumerator >= segmentWidth (favor sparse unless dense clearly wins)
    private const int DenseCrossoverNumerator = 10;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldUseDenseKernel(int nonZeroCount, int segmentWidth)
    {
        if (segmentWidth < DenseMinSegmentWidth) return false;
        if (nonZeroCount < DenseCrossoverMinNonZeros) return false;
        return nonZeroCount * DenseCrossoverNumerator >= segmentWidth;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void NormalizePivotRowDense(Span<byte> matrix, int rowOffset, int pivot, int rowStride, byte inverse)
    {
        int segStart = pivot + 1;
        int segWidth = rowStride - segStart;
        if (segWidth > 0)
        {
            Simd.MulInPlace(matrix.Slice(rowOffset + segStart, segWidth), inverse);
        }
        matrix[rowOffset + pivot] = 1;
    }

    // Sparse normalization helper (scales only non-zero columns we enumerated)
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void NormalizePivotRow(Span<byte> matrix, int rowOffset, Span<int> columns, int count, byte inverse)
    {
        if (count == 0) return;

        int pivotColumn = columns[0];
        if (inverse == 1)
        {
            matrix[rowOffset + pivotColumn] = 1;
            return;
        }

        ref byte inverseRow = ref GetGaloisMultiplyRow(inverse);
        int index = 1;

        // Unroll by 8 entries
        for (; index + 8 <= count; index += 8)
        {
            int c0 = columns[index + 0]; int i0 = rowOffset + c0; byte v0 = matrix[i0]; if (v0 != 0) matrix[i0] = Unsafe.Add(ref inverseRow, v0);
            int c1 = columns[index + 1]; int i1 = rowOffset + c1; byte v1 = matrix[i1]; if (v1 != 0) matrix[i1] = Unsafe.Add(ref inverseRow, v1);
            int c2 = columns[index + 2]; int i2 = rowOffset + c2; byte v2 = matrix[i2]; if (v2 != 0) matrix[i2] = Unsafe.Add(ref inverseRow, v2);
            int c3 = columns[index + 3]; int i3 = rowOffset + c3; byte v3 = matrix[i3]; if (v3 != 0) matrix[i3] = Unsafe.Add(ref inverseRow, v3);
            int c4 = columns[index + 4]; int i4 = rowOffset + c4; byte v4 = matrix[i4]; if (v4 != 0) matrix[i4] = Unsafe.Add(ref inverseRow, v4);
            int c5 = columns[index + 5]; int i5 = rowOffset + c5; byte v5 = matrix[i5]; if (v5 != 0) matrix[i5] = Unsafe.Add(ref inverseRow, v5);
            int c6 = columns[index + 6]; int i6 = rowOffset + c6; byte v6 = matrix[i6]; if (v6 != 0) matrix[i6] = Unsafe.Add(ref inverseRow, v6);
            int c7 = columns[index + 7]; int i7 = rowOffset + c7; byte v7 = matrix[i7]; if (v7 != 0) matrix[i7] = Unsafe.Add(ref inverseRow, v7);
        }

        // Remainder
        for (; index < count; index++)
        {
            int c = columns[index];
            int i = rowOffset + c;
            byte v = matrix[i];
            if (v != 0) matrix[i] = Unsafe.Add(ref inverseRow, v);
        }

        matrix[rowOffset + pivotColumn] = 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAllZeros(ReadOnlySpan<byte> span)
    {
        ref byte r = ref MemoryMarshal.GetReference(span);
        int len = span.Length;
        int i = 0;
        for (; i + 8 <= len; i += 8)
        {
            if (Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, (nint)i)) != 0) return false;
        }
        if (i + 4 <= len)
        {
            if (Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref r, (nint)i)) != 0) return false;
            i += 4;
        }
        for (; i < len; i++)
        {
            if (Unsafe.Add(ref r, (nint)i) != 0) return false;
        }
        return true;
    }

    /// <summary>
    /// Solve A * X = Y over GF(256) using forward elimination (lower-only) followed by back-substitution.
    /// Preserves the existing pivot policy and column permutation. Mutates <paramref name="matrix"/> and <paramref name="rightHandSide"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void SolveLinearSystem(Span<byte> matrix, Span<byte> rightHandSide, int symbolSize, in RaptorQParameterSet parameters, Span<byte> destination, Span<int> workspace)
    {
        if (symbolSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolSize), symbolSize, "Symbol size must be positive.");
        }

        int totalSymbols = parameters.L;
        int requiredMatrixLength = totalSymbols * totalSymbols;
        if (matrix.Length < requiredMatrixLength)
        {
            throw new ArgumentOutOfRangeException(nameof(matrix), matrix.Length, "Matrix span must supply L x L entries.");
        }

        int requiredVectorLength = totalSymbols * symbolSize;
        if (rightHandSide.Length < requiredVectorLength)
        {
            throw new ArgumentOutOfRangeException(nameof(rightHandSide), rightHandSide.Length, "Right-hand side span must supply L symbols.");
        }

        if (destination.Length < requiredVectorLength)
        {
            throw new ArgumentOutOfRangeException(nameof(destination), destination.Length, "Destination span must supply room for L symbols.");
        }

        int requiredWorkspaceLength = totalSymbols * 2;
        if (workspace.Length < requiredWorkspaceLength)
        {
            throw new ArgumentOutOfRangeException(nameof(workspace), workspace.Length, "Workspace span must supply at least 2 * L entries.");
        }

        Span<int> columnPermutation = workspace.Slice(0, totalSymbols);
        Span<int> pivotColumns = workspace.Slice(totalSymbols, totalSymbols);

        for (int index = 0; index < totalSymbols; index += 1)
        {
            columnPermutation[index] = index;
        }

        int rowStride = totalSymbols;
        int hdpcStart = parameters.S;
        int hdpcEnd = parameters.S + parameters.H;

        ref byte mRef = ref MemoryMarshal.GetReference(matrix);

        // -----------------------
        // Forward elimination
        // -----------------------
        for (int pivot = 0; pivot < totalSymbols; pivot += 1)
        {
            // Choose pivot row (prefer smaller weight / non-HDPC). Limit search to rows >= pivot.
            int pivotRow = FindPivotRow(matrix, rowStride, pivot, pivot, totalSymbols, totalSymbols, hdpcStart, hdpcEnd);
            if (pivotRow < 0)
            {
                throw new InvalidOperationException("Singular matrix encountered while solving for intermediate symbols.");
            }

            if (pivotRow != pivot)
            {
                SwapMatrixRows(matrix, rowStride, pivotRow, pivot);
                SwapRightHandSideRows(rightHandSide, symbolSize, pivotRow, pivot);
            }

            int pivotRowOffset = pivot * rowStride;

            // Extract non-zero columns of the pivot row in [pivot..end) once.
            int pivotColumnCount = ExtractNonZeroColumns(matrix, pivotRowOffset, pivot, totalSymbols, pivotColumns);
            if (pivotColumnCount == 0)
            {
                throw new InvalidOperationException("Pivot row is zero; matrix is singular.");
            }

            int pivotColumn = pivotColumns[0];

            // Ensure pivot column is at 'pivot' by swapping columns.
            if (pivotColumn != pivot)
            {
                SwapMatrixColumns(matrix, rowStride, pivotColumn, pivot);
                // Track permutation
                int tmp = columnPermutation[pivotColumn];
                columnPermutation[pivotColumn] = columnPermutation[pivot];
                columnPermutation[pivot] = tmp;

                // Reflect swap in our local list cheaply: put 'pivot' at index 0.
                pivotColumns[0] = pivot;
                pivotColumn = pivot;
            }

            // Read pivot value post-swap
            byte pivotValue = Unsafe.Add(ref mRef, pivotRowOffset + pivot);
            if (pivotValue == 0)
            {
                throw new InvalidOperationException("Pivot value is zero after column swap; matrix is singular.");
            }

            Span<byte> pivotSymbolSpan = rightHandSide.Slice(pivot * symbolSize, symbolSize);

            // Normalize pivot row (matrix + RHS)
            if (pivotValue != 1)
            {
                byte inverse = GaloisField256Divide(1, pivotValue);

                int segStart = pivot + 1;
                int segWidth = rowStride - segStart;
                int eliminationStart = 1; // first entry is pivot itself

                bool useDenseNorm = ShouldUseDenseKernel(pivotColumnCount - eliminationStart, segWidth);
                if (useDenseNorm)
                {
                    NormalizePivotRowDense(matrix, pivotRowOffset, pivot, rowStride, inverse);
                }
                else
                {
                    NormalizePivotRow(matrix, pivotRowOffset, pivotColumns, pivotColumnCount, inverse);
                }

                SymbolMultiply(pivotSymbolSpan, inverse);
            }
            else
            {
                // ensure canonical 1 at the pivot
                Unsafe.Add(ref mRef, pivotRowOffset + pivot) = 1;
            }

            // Columns to eliminate start after pivot location in our list
            int elimStart = 1; // pivotColumns[0] == pivot

            int denseSegStart = pivot + 1;
            int denseSegWidth = rowStride - denseSegStart;
            bool useDenseElimination = ShouldUseDenseKernel(pivotColumnCount - elimStart, denseSegWidth);

            ReadOnlySpan<byte> pivotRowDense = default;
            if (useDenseElimination && denseSegWidth > 0)
            {
                pivotRowDense = matrix.Slice(pivotRowOffset + denseSegStart, denseSegWidth);
            }

            // RHS shortcut: if pivot RHS is all zeros, skip MultiplyAdd on RHS entirely for this pivot.
            bool pivotRhsIsZero = IsAllZeros(pivotSymbolSpan);

            // Eliminate pivot column from rows BELOW only (forward elimination)
            for (int row = pivot + 1; row < totalSymbols; row++)
            {
                int rowOffset = row * rowStride;
                byte factor = Unsafe.Add(ref mRef, rowOffset + pivot);
                if (factor == 0) continue;

                // zero the pivot column entry
                Unsafe.Add(ref mRef, rowOffset + pivot) = 0;

                // RHS update (if needed)
                if (!pivotRhsIsZero)
                {
                    Span<byte> targetSymbol = rightHandSide.Slice(row * symbolSize, symbolSize);
                    if (factor == 1)
                    {
                        Simd.Xor(targetSymbol, pivotSymbolSpan);
                    }
                    else
                    {
                        MultiplyAdd(targetSymbol, pivotSymbolSpan, factor);
                    }
                }

                // Matrix row update
                if (useDenseElimination && denseSegWidth > 0)
                {
                    Span<byte> targetRowDense = matrix.Slice(rowOffset + denseSegStart, denseSegWidth);
                    if (factor == 1)
                    {
                        Simd.Xor(targetRowDense, pivotRowDense);
                    }
                    else
                    {
                        Simd.MulAddByConst(targetRowDense, pivotRowDense, factor);
                    }
                    continue;
                }

                if (elimStart >= pivotColumnCount) continue;

                if (factor == 1)
                {
                    int idxNZ = elimStart;
                    for (; idxNZ + 8 <= pivotColumnCount; idxNZ += 8)
                    {
                        int c0 = pivotColumns[idxNZ + 0]; byte v0 = Unsafe.Add(ref mRef, pivotRowOffset + c0); if (v0 != 0) Unsafe.Add(ref mRef, rowOffset + c0) ^= v0;
                        int c1 = pivotColumns[idxNZ + 1]; byte v1 = Unsafe.Add(ref mRef, pivotRowOffset + c1); if (v1 != 0) Unsafe.Add(ref mRef, rowOffset + c1) ^= v1;
                        int c2 = pivotColumns[idxNZ + 2]; byte v2 = Unsafe.Add(ref mRef, pivotRowOffset + c2); if (v2 != 0) Unsafe.Add(ref mRef, rowOffset + c2) ^= v2;
                        int c3 = pivotColumns[idxNZ + 3]; byte v3 = Unsafe.Add(ref mRef, pivotRowOffset + c3); if (v3 != 0) Unsafe.Add(ref mRef, rowOffset + c3) ^= v3;
                        int c4 = pivotColumns[idxNZ + 4]; byte v4 = Unsafe.Add(ref mRef, pivotRowOffset + c4); if (v4 != 0) Unsafe.Add(ref mRef, rowOffset + c4) ^= v4;
                        int c5 = pivotColumns[idxNZ + 5]; byte v5 = Unsafe.Add(ref mRef, pivotRowOffset + c5); if (v5 != 0) Unsafe.Add(ref mRef, rowOffset + c5) ^= v5;
                        int c6 = pivotColumns[idxNZ + 6]; byte v6 = Unsafe.Add(ref mRef, pivotRowOffset + c6); if (v6 != 0) Unsafe.Add(ref mRef, rowOffset + c6) ^= v6;
                        int c7 = pivotColumns[idxNZ + 7]; byte v7 = Unsafe.Add(ref mRef, pivotRowOffset + c7); if (v7 != 0) Unsafe.Add(ref mRef, rowOffset + c7) ^= v7;
                    }
                    for (; idxNZ < pivotColumnCount; idxNZ++)
                    {
                        int c = pivotColumns[idxNZ];
                        byte v = Unsafe.Add(ref mRef, pivotRowOffset + c);
                        if (v != 0) Unsafe.Add(ref mRef, rowOffset + c) ^= v;
                    }
                }
                else
                {
                    // general sparse: factor * pivotRowEntries (only columns in the list)
                    ref byte factorRow = ref GetGaloisMultiplyRow(factor);
                    int si = elimStart;

                    for (; si + 8 <= pivotColumnCount; si += 8)
                    {
                        int c0 = pivotColumns[si + 0]; byte e0 = Unsafe.Add(ref mRef, pivotRowOffset + c0); if (e0 != 0) Unsafe.Add(ref mRef, rowOffset + c0) ^= Unsafe.Add(ref factorRow, e0);
                        int c1 = pivotColumns[si + 1]; byte e1 = Unsafe.Add(ref mRef, pivotRowOffset + c1); if (e1 != 0) Unsafe.Add(ref mRef, rowOffset + c1) ^= Unsafe.Add(ref factorRow, e1);
                        int c2 = pivotColumns[si + 2]; byte e2 = Unsafe.Add(ref mRef, pivotRowOffset + c2); if (e2 != 0) Unsafe.Add(ref mRef, rowOffset + c2) ^= Unsafe.Add(ref factorRow, e2);
                        int c3 = pivotColumns[si + 3]; byte e3 = Unsafe.Add(ref mRef, pivotRowOffset + c3); if (e3 != 0) Unsafe.Add(ref mRef, rowOffset + c3) ^= Unsafe.Add(ref factorRow, e3);
                        int c4 = pivotColumns[si + 4]; byte e4 = Unsafe.Add(ref mRef, pivotRowOffset + c4); if (e4 != 0) Unsafe.Add(ref mRef, rowOffset + c4) ^= Unsafe.Add(ref factorRow, e4);
                        int c5 = pivotColumns[si + 5]; byte e5 = Unsafe.Add(ref mRef, pivotRowOffset + c5); if (e5 != 0) Unsafe.Add(ref mRef, rowOffset + c5) ^= Unsafe.Add(ref factorRow, e5);
                        int c6 = pivotColumns[si + 6]; byte e6 = Unsafe.Add(ref mRef, pivotRowOffset + c6); if (e6 != 0) Unsafe.Add(ref mRef, rowOffset + c6) ^= Unsafe.Add(ref factorRow, e6);
                        int c7 = pivotColumns[si + 7]; byte e7 = Unsafe.Add(ref mRef, pivotRowOffset + c7); if (e7 != 0) Unsafe.Add(ref mRef, rowOffset + c7) ^= Unsafe.Add(ref factorRow, e7);
                    }

                    for (; si < pivotColumnCount; si++)
                    {
                        int c = pivotColumns[si];
                        byte pv = Unsafe.Add(ref mRef, pivotRowOffset + c);
                        if (pv != 0)
                        {
                            Unsafe.Add(ref mRef, rowOffset + c) ^= Unsafe.Add(ref factorRow, pv);
                        }
                    }
                }
            }
        }

        // -----------------------
        // Back substitution
        // -----------------------
        for (int row = totalSymbols - 1; row >= 0; row--)
        {
            int rowOffset = row * rowStride;

            // x = rhs[row] - sum_{j>row} (A[row,j] * x_j)
            Span<byte> x = rightHandSide.Slice(row * symbolSize, symbolSize);

            // Extract non-zeros to the right of the diagonal
            int count = ExtractNonZeroColumns(matrix, rowOffset, row + 1, totalSymbols, pivotColumns);
            for (int i = 0; i < count; i++)
            {
                int col = pivotColumns[i];
                byte a = matrix[rowOffset + col];
                if (a == 0) continue;

                ReadOnlySpan<byte> xj = rightHandSide.Slice(col * symbolSize, symbolSize);
                if (a == 1)
                {
                    Simd.Xor(x, xj);
                }
                else
                {
                    MultiplyAdd(x, xj, a);
                }
            }
            // At this point, since diagonal is 1, x already equals solution for this row.
        }

        // Apply column permutation to RHS into destination
        for (int row = 0; row < totalSymbols; row += 1)
        {
            int columnIndex = columnPermutation[row];
            ReadOnlySpan<byte> solvedSymbol = rightHandSide.Slice(row * symbolSize, symbolSize);
            Simd.Copy(destination.Slice(columnIndex * symbolSize, symbolSize), solvedSymbol);
        }
    }

    // ============================================
    // Optimized pivot selection & row weight paths
    // ============================================

    /// <summary>
    /// Find a good pivot row using a 2-phase strategy:
    ///  (1) Fast path: restrict to rows that already have a non-zero in the current pivot column.
    ///  (2) Fallback: bounded full-range scan. Both use early-exit bounded counting and prefer non-HDPC on ties.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int FindPivotRow(Span<byte> matrix, int rowStride, int startRow, int columnStart, int columnEnd, int totalRows, int hdpcStart, int hdpcEnd)
    {
        int bestRow = -1;
        int bestWeight = int.MaxValue;
        bool bestIsHdpc = false;

        // Phase 1: rows with non-zero at pivot column
        if (columnStart < columnEnd)
        {
            for (int row = startRow; row < totalRows; row++)
            {
                int rowOffset = row * rowStride;
                if (matrix[rowOffset + columnStart] == 0)
                    continue;

                int weight = CountNonZeroInRangeBounded(matrix, rowOffset, columnStart, columnEnd, bestWeight);
                if (weight == 0)
                    continue;

                bool isHdpc = row >= hdpcStart && row < hdpcEnd;

                if (bestRow == -1 || weight < bestWeight || (weight == bestWeight && bestIsHdpc && !isHdpc))
                {
                    bestRow = row;
                    bestWeight = weight;
                    bestIsHdpc = isHdpc;

                    if (bestWeight == 1 && !bestIsHdpc)
                        return bestRow;
                }
            }

            if (bestRow != -1)
                return bestRow;
        }

        // Phase 2: full fallback scan (bounded)
        for (int row = startRow; row < totalRows; row++)
        {
            int rowOffset = row * rowStride;
            int weight = CountNonZeroInRangeBounded(matrix, rowOffset, columnStart, columnEnd, bestWeight);
            if (weight == 0)
                continue;

            bool isHdpc = row >= hdpcStart && row < hdpcEnd;
            if (bestRow == -1 || weight < bestWeight || (weight == bestWeight && bestIsHdpc && !isHdpc))
            {
                bestRow = row;
                bestWeight = weight;
                bestIsHdpc = isHdpc;

                if (bestWeight == 1 && !bestIsHdpc)
                    return bestRow;
            }
        }

        return bestRow;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int ExtractNonZeroColumns(Span<byte> matrix, int rowOffset, int columnStart, int columnEnd, Span<int> destination)
    {
        // Word-scan fast path: skip whole 8-byte blocks that are all zero,
        // then inspect only the hit bytes—fewer memory reads and branches.
        ref byte baseRef = ref MemoryMarshal.GetReference(matrix);
        int start = rowOffset + columnStart;
        int end = rowOffset + columnEnd;

        int count = 0;
        int i = start;

        // Align to 8 if possible (not required for correctness)
        for (; i < end && ((i & 7) != 0); i++)
        {
            if (Unsafe.Add(ref baseRef, (nint)i) != 0)
            {
                destination[count++] = (i - rowOffset);
            }
        }

        for (; i + 8 <= end; i += 8)
        {
            ulong w = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref baseRef, (nint)i));
            if (w == 0) continue;

            // Check bytes inside this 8-byte word
            if ((byte)(w & 0xFF) != 0) destination[count++] = (i - rowOffset) + 0;
            if ((byte)((w >> 8) & 0xFF) != 0) destination[count++] = (i - rowOffset) + 1;
            if ((byte)((w >> 16) & 0xFF) != 0) destination[count++] = (i - rowOffset) + 2;
            if ((byte)((w >> 24) & 0xFF) != 0) destination[count++] = (i - rowOffset) + 3;
            if ((byte)((w >> 32) & 0xFF) != 0) destination[count++] = (i - rowOffset) + 4;
            if ((byte)((w >> 40) & 0xFF) != 0) destination[count++] = (i - rowOffset) + 5;
            if ((byte)((w >> 48) & 0xFF) != 0) destination[count++] = (i - rowOffset) + 6;
            if ((byte)((w >> 56) & 0xFF) != 0) destination[count++] = (i - rowOffset) + 7;
        }

        for (; i < end; i++)
        {
            if (Unsafe.Add(ref baseRef, (nint)i) != 0)
            {
                destination[count++] = (i - rowOffset);
            }
        }

        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int CountNonZeroInRange(Span<byte> matrix, int rowOffset, int columnStart, int columnEnd)
    {
        ref byte baseRef = ref MemoryMarshal.GetReference(matrix);
        int start = rowOffset + columnStart;
        int end = rowOffset + columnEnd;

        int count = 0;
        int i = start;

        // 8-byte chunks
        for (; i + 8 <= end; i += 8)
        {
            ulong w = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref baseRef, (nint)i));
            ulong z = (w - 0x0101010101010101UL) & ~w & 0x8080808080808080UL;
            int zeroBytes = BitOperations.PopCount(z);
            count += 8 - zeroBytes;
        }

        // 4-byte chunk
        if (i + 4 <= end)
        {
            uint w = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref baseRef, (nint)i));
            uint z = (w - 0x01010101u) & ~w & 0x80808080u;
            int zeroBytes = BitOperations.PopCount(z);
            count += 4 - zeroBytes;
            i += 4;
        }

        // Tail
        for (; i < end; i++)
        {
            if (Unsafe.Add(ref baseRef, (nint)i) != 0)
                count++;
        }

        return count;
    }

    /// <summary>
    /// Same as CountNonZeroInRange but **early-exits** once the running count reaches <paramref name="bound"/>.
    /// This significantly reduces work during pivot search when a row can no longer beat the current best.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static int CountNonZeroInRangeBounded(Span<byte> matrix, int rowOffset, int columnStart, int columnEnd, int bound)
    {
        ref byte baseRef = ref MemoryMarshal.GetReference(matrix);
        int start = rowOffset + columnStart;
        int end = rowOffset + columnEnd;

        int count = 0;
        int i = start;

        // 8-byte chunks
        for (; i + 8 <= end; i += 8)
        {
            ulong w = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref baseRef, (nint)i));
            ulong z = (w - 0x0101010101010101UL) & ~w & 0x8080808080808080UL;
            int nonZero = 8 - BitOperations.PopCount(z);
            count += nonZero;
            if (count >= bound) return count;
        }

        // 4-byte chunk
        if (i + 4 <= end)
        {
            uint w = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref baseRef, (nint)i));
            uint z = (w - 0x01010101u) & ~w & 0x80808080u;
            int nonZero = 4 - BitOperations.PopCount(z);
            count += nonZero;
            if (count >= bound) return count;
            i += 4;
        }

        // Tail
        for (; i < end; i++)
        {
            if (Unsafe.Add(ref baseRef, (nint)i) != 0)
            {
                count++;
                if (count >= bound) return count;
            }
        }

        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void SwapMatrixColumns(Span<byte> matrix, int rowStride, int leftColumn, int rightColumn)
    {
        if (leftColumn == rightColumn)
        {
            return;
        }

        int totalRows = matrix.Length / rowStride;
        for (int row = 0; row < totalRows; row += 1)
        {
            int offset = row * rowStride;
            byte leftValue = matrix[offset + leftColumn];
            matrix[offset + leftColumn] = matrix[offset + rightColumn];
            matrix[offset + rightColumn] = leftValue;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void SwapMatrixRows(Span<byte> matrix, int rowStride, int leftRow, int rightRow)
    {
        if (leftRow == rightRow)
        {
            return;
        }

        Span<byte> left = matrix.Slice(leftRow * rowStride, rowStride);
        Span<byte> right = matrix.Slice(rightRow * rowStride, rowStride);

        Simd.Xor(left, right);
        Simd.Xor(right, left);
        Simd.Xor(left, right);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void SwapRightHandSideRows(Span<byte> rightHandSide, int symbolSize, int leftRow, int rightRow)
    {
        if (leftRow == rightRow)
        {
            return;
        }

        Span<byte> left = rightHandSide.Slice(leftRow * symbolSize, symbolSize);
        Span<byte> right = rightHandSide.Slice(rightRow * symbolSize, symbolSize);

        Simd.Xor(left, right);
        Simd.Xor(right, left);
        Simd.Xor(left, right);
    }

    // ============================
    // Encoder-side system builder
    // ============================

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void BuildLinearSystem(ReadOnlySpan<byte> sourceSymbols, int symbolSize, in RaptorQParameterSet parameters, Span<byte> matrix, Span<byte> rightHandSide)
    {
        if (symbolSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolSize), symbolSize, "Symbol size must be positive.");
        }

        int totalSymbols = parameters.L;
        int requiredMatrixLength = totalSymbols * totalSymbols;
        if (matrix.Length < requiredMatrixLength)
        {
            throw new ArgumentOutOfRangeException(nameof(matrix), matrix.Length, "Matrix span must supply L x L entries.");
        }

        int expectedSourceLength = parameters.K * symbolSize;
        if (sourceSymbols.Length != expectedSourceLength)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceSymbols), sourceSymbols.Length, "Source symbol payload length does not match K * T.");
        }

        int rhsLength = totalSymbols * symbolSize;
        if (rightHandSide.Length < rhsLength)
        {
            throw new ArgumentOutOfRangeException(nameof(rightHandSide), rightHandSide.Length, "Right-hand side span must supply L symbols.");
        }

        // Matrix: LDPC | HDPC | K' encoding rows
        PopulateMatrix(matrix, in parameters);

        // RHS in one pass:
        // [0 .. (S+H)-1] zeros, then K source symbols, then (K'-K) zero padding.
        int prefixSymbols = parameters.S + parameters.H;
        int prefixBytes = prefixSymbols * symbolSize;
        Simd.Clear(rightHandSide.Slice(0, prefixBytes));

        // Copy K*T bytes of source into RHS at offset prefixBytes
        if (expectedSourceLength > 0)
        {
            Simd.Copy(rightHandSide.Slice(prefixBytes, expectedSourceLength), sourceSymbols);
        }

        // Zero the tail (K' - K) * T
        int kPrimeTailBytes = (parameters.KPrime - parameters.K) * symbolSize;
        if (kPrimeTailBytes > 0)
        {
            Simd.Clear(rightHandSide.Slice(prefixBytes + expectedSourceLength, kPrimeTailBytes));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void PopulateMatrix(Span<byte> matrix, in RaptorQParameterSet parameters)
    {
        int totalSymbols = parameters.L;
        int totalEntries = totalSymbols * totalSymbols;
        if (matrix.Length < totalEntries)
        {
            throw new ArgumentOutOfRangeException(nameof(matrix), matrix.Length, "Matrix span must supply L x L entries.");
        }

        Simd.Clear(matrix.Slice(0, totalEntries));
        PopulateLdpcRows(matrix, in parameters);
        PopulateHdpcRows(matrix, in parameters);
        PopulateEncodingRows(matrix, in parameters);
    }

    internal static void ToggleUnitEntry(Span<byte> matrix, int rowStride, int rowIndex, int columnIndex)
    {
        int offset = (rowIndex * rowStride) + columnIndex;
        matrix[offset] = (byte)(matrix[offset] ^ 1);
    }

    internal static void WriteHdpcColumn(Span<byte> matrix, int rowStride, int rowBase, int columnIndex, ReadOnlySpan<byte> values)
    {
        for (int row = 0; row < values.Length; row += 1)
        {
            int absoluteRow = rowBase + row;
            int offset = (absoluteRow * rowStride) + columnIndex;
            matrix[offset] = values[row];
        }
    }

    internal static void MultiplyColumnByAlpha(Span<byte> values)
    {
        Simd.MulInPlace(values, IntermediateBuilderAlphaOctet);
    }

    internal static void AddColumn(Span<byte> destination, ReadOnlySpan<byte> source)
    {
        Simd.Xor(destination, source);
    }

    internal static void FillMtColumn(int columnIndex, Span<byte> destination, in RaptorQParameterSet parameters)
    {
        Simd.Clear(destination);

        int h = parameters.H;
        if (h == 0)
        {
            return;
        }

        int columnCount = parameters.KPrime + parameters.S;
        if (columnIndex == columnCount - 1)
        {
            byte value = 1;
            for (int row = 0; row < h; row += 1)
            {
                destination[row] = value;
                value = GaloisField256Multiply(value, IntermediateBuilderAlphaOctet);
            }

            return;
        }

        int rowA = (int)RaptorQRandomNext((uint)(columnIndex + 1), 6, (uint)h);
        destination[rowA] = (byte)(destination[rowA] ^ 1);

        if (h > 1)
        {
            uint modulus = (uint)(h - 1);
            uint offset = RaptorQRandomNext((uint)(columnIndex + 1), 7, modulus);
            int rowB = (rowA + (int)offset + 1) % h;
            destination[rowB] = (byte)(destination[rowB] ^ 1);
        }
    }

    internal const int FecPayloadIdLength = 4;
    internal const int EncodingSymbolIdBitCount = 24;
    internal const int EncodingSymbolIdMask = (1 << EncodingSymbolIdBitCount) - 1;

    internal static void WriteFecPayloadId(byte sourceBlockNumber, int encodingSymbolId, Span<byte> destination)
    {
        if (destination.Length < FecPayloadIdLength)
        {
            throw new ArgumentOutOfRangeException(nameof(destination), destination.Length, "Destination span too small for FEC Payload ID.");
        }

        if (encodingSymbolId < 0 || encodingSymbolId > EncodingSymbolIdMask)
        {
            throw new ArgumentOutOfRangeException(nameof(encodingSymbolId), encodingSymbolId, "Encoding Symbol ID must be between 0 and 2^24 - 1.");
        }

        destination[0] = sourceBlockNumber;
        destination[1] = (byte)((encodingSymbolId >> 16) & 0xFF);
        destination[2] = (byte)((encodingSymbolId >> 8) & 0xFF);
        destination[3] = (byte)(encodingSymbolId & 0xFF);
    }

    internal static void ReadFecPayloadId(ReadOnlySpan<byte> payloadId, out byte sourceBlockNumber, out int encodingSymbolId)
    {
        if (payloadId.Length < FecPayloadIdLength)
        {
            throw new ArgumentOutOfRangeException(nameof(payloadId), payloadId.Length, "Payload ID span too small.");
        }

        sourceBlockNumber = payloadId[0];
        encodingSymbolId = (payloadId[1] << 16) | (payloadId[2] << 8) | payloadId[3];
    }

    internal static PartitionResult Partition(int totalLength, int partitionCount)
    {
        if (totalLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalLength), totalLength, "Total length must be non-negative.");
        }

        if (partitionCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(partitionCount), partitionCount, "Partition count must be positive.");
        }

        int smallerPartSize = totalLength / partitionCount;
        int largerPartSize = (totalLength + partitionCount - 1) / partitionCount;
        int largerPartCount = totalLength - (smallerPartSize * partitionCount);
        if (largerPartCount < 0)
        {
            largerPartCount = 0;
        }

        int smallerPartCount = partitionCount - largerPartCount;
        return new PartitionResult(largerPartSize, smallerPartSize, largerPartCount, smallerPartCount);
    }

    internal static ObjectPartition ComputeObjectPartition(int transferLength, int symbolSize, int sourceBlockCount, int subBlockCount, int alignment)
    {
        if (transferLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transferLength), transferLength, "Transfer length must be non-negative.");
        }

        if (symbolSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolSize), symbolSize, "Symbol size must be positive.");
        }

        if (alignment <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(alignment), alignment, "Alignment must be positive.");
        }

        if (symbolSize % alignment != 0)
        {
            throw new ArgumentException("Symbol size must be a multiple of the alignment parameter.", nameof(symbolSize));
        }

        if (sourceBlockCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceBlockCount), sourceBlockCount, "Source block count must be positive.");
        }

        if (subBlockCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(subBlockCount), subBlockCount, "Sub-block count must be positive.");
        }

        int totalSymbolCount = (transferLength + symbolSize - 1) / symbolSize;
        PartitionResult blockPartition = Partition(totalSymbolCount, sourceBlockCount);
        int subSymbolUnits = symbolSize / alignment;
        PartitionResult subSymbolPartition = Partition(subSymbolUnits, subBlockCount);

        int largerSubSymbolSize = subSymbolPartition.LargerPartSize * alignment;
        int smallerSubSymbolSize = subSymbolPartition.SmallerPartSize * alignment;
        int paddingBytes = (totalSymbolCount * symbolSize) - transferLength;
        if (paddingBytes < 0)
        {
            paddingBytes = 0;
        }

        int maximumSymbolsPerBlock = Math.Max(blockPartition.LargerPartSize, blockPartition.SmallerPartSize);
        int supportedKMax = Rfc6330Tables.SupportedK[Rfc6330Tables.SupportedK.Length - 1];
        if (maximumSymbolsPerBlock > supportedKMax)
        {
            throw new ArgumentException("Derived source block size exceeds K'_max (56403).", nameof(sourceBlockCount));
        }

        return new ObjectPartition(
            totalSymbolCount,
            blockPartition.LargerPartSize,
            blockPartition.SmallerPartSize,
            blockPartition.LargerPartCount,
            blockPartition.SmallerPartCount,
            largerSubSymbolSize,
            smallerSubSymbolSize,
            subSymbolPartition.LargerPartCount,
            subSymbolPartition.SmallerPartCount,
            symbolSize,
            alignment,
            paddingBytes);
    }


    internal readonly struct PartitionResult
    {
        internal PartitionResult(int largerPartSize, int smallerPartSize, int largerPartCount, int smallerPartCount)
        {
            LargerPartSize = largerPartSize;
            SmallerPartSize = smallerPartSize;
            LargerPartCount = largerPartCount;
            SmallerPartCount = smallerPartCount;
        }

        internal int LargerPartSize { get; }
        internal int SmallerPartSize { get; }
        internal int LargerPartCount { get; }
        internal int SmallerPartCount { get; }
        internal int PartitionCount => LargerPartCount + SmallerPartCount;
    }

    internal readonly struct ObjectPartition
    {
        internal ObjectPartition(
            int totalSymbolCount,
            int largerSourceBlockSymbolCount,
            int smallerSourceBlockSymbolCount,
            int largerSourceBlockCount,
            int smallerSourceBlockCount,
            int largerSubSymbolSize,
            int smallerSubSymbolSize,
            int largerSubBlockCount,
            int smallerSubBlockCount,
            int symbolSize,
            int alignment,
            int paddingBytes)
        {
            TotalSymbolCount = totalSymbolCount;
            LargerSourceBlockSymbolCount = largerSourceBlockSymbolCount;
            SmallerSourceBlockSymbolCount = smallerSourceBlockSymbolCount;
            LargerSourceBlockCount = largerSourceBlockCount;
            SmallerSourceBlockCount = smallerSourceBlockCount;
            LargerSubSymbolSize = largerSubSymbolSize;
            SmallerSubSymbolSize = smallerSubSymbolSize;
            LargerSubBlockCount = largerSubBlockCount;
            SmallerSubBlockCount = smallerSubBlockCount;
            SymbolSize = symbolSize;
            Alignment = alignment;
            PaddingBytes = paddingBytes;
        }

        internal int TotalSymbolCount { get; }
        internal int LargerSourceBlockSymbolCount { get; }
        internal int SmallerSourceBlockSymbolCount { get; }
        internal int LargerSourceBlockCount { get; }
        internal int SmallerSourceBlockCount { get; }
        internal int LargerSubSymbolSize { get; }
        internal int SmallerSubSymbolSize { get; }
        internal int LargerSubBlockCount { get; }
        internal int SmallerSubBlockCount { get; }
        internal int SymbolSize { get; }
        internal int Alignment { get; }
        internal int PaddingBytes { get; }

        internal int SourceBlockCount => LargerSourceBlockCount + SmallerSourceBlockCount;
        internal int SubBlockCount => LargerSubBlockCount + SmallerSubBlockCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static uint RaptorQRandomNext(uint seed, int index, uint modulus)
    {
        if (index < 0 || index > 255)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "Index must be in [0, 255].");
        }

        if (modulus == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(modulus), modulus, "Modulus must be positive.");
        }

        uint offset = (uint)index & 0xFFu;
        byte x0 = (byte)((seed + offset) & 0xFFu);
        byte x1 = (byte)(((seed >> 8) + offset) & 0xFFu);
        byte x2 = (byte)(((seed >> 16) + offset) & 0xFFu);
        byte x3 = (byte)(((seed >> 24) + offset) & 0xFFu);

        uint mixed = Rfc6330Tables.V0[x0] ^
                      Rfc6330Tables.V1[x1] ^
                      Rfc6330Tables.V2[x2] ^
                      Rfc6330Tables.V3[x3];

        return mixed % modulus;
    }

    private static class Simd
    {
        private static int s_enabled = 1;

        internal static bool IsEnabled => Volatile.Read(ref s_enabled) != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void SetEnabled(bool enabled) => Volatile.Write(ref s_enabled, enabled ? 1 : 0);

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        internal static void Xor(Span<byte> destination, ReadOnlySpan<byte> source)
        {
            if (destination.Length != source.Length)
            {
                throw new ArgumentException("Destination and source spans must have identical lengths.", nameof(source));
            }

            if (destination.IsEmpty)
            {
                return;
            }

            ref byte dstRef = ref MemoryMarshal.GetReference(destination);
            ref byte srcRef = ref MemoryMarshal.GetReference(source);
            int length = destination.Length;
            int offset = 0;

            if (IsEnabled)
            {
                for (; offset <= length - Vector512<byte>.Count; offset += Vector512<byte>.Count)
                {
                    var dstVec = Vector512.LoadUnsafe(ref dstRef, (nuint)offset);
                    var srcVec = Vector512.LoadUnsafe(ref srcRef, (nuint)offset);
                    Vector512.StoreUnsafe(dstVec ^ srcVec, ref dstRef, (nuint)offset);
                }

                for (; offset <= length - Vector256<byte>.Count; offset += Vector256<byte>.Count)
                {
                    var dstVec = Vector256.LoadUnsafe(ref dstRef, (nuint)offset);
                    var srcVec = Vector256.LoadUnsafe(ref srcRef, (nuint)offset);
                    Vector256.StoreUnsafe(dstVec ^ srcVec, ref dstRef, (nuint)offset);
                }

                for (; offset <= length - Vector128<byte>.Count; offset += Vector128<byte>.Count)
                {
                    var dstVec = Vector128.LoadUnsafe(ref dstRef, (nuint)offset);
                    var srcVec = Vector128.LoadUnsafe(ref srcRef, (nuint)offset);
                    Vector128.StoreUnsafe(dstVec ^ srcVec, ref dstRef, (nuint)offset);
                }

                for (; offset <= length - Vector64<byte>.Count; offset += Vector64<byte>.Count)
                {
                    var dstVec = Vector64.LoadUnsafe(ref dstRef, (nuint)offset);
                    var srcVec = Vector64.LoadUnsafe(ref srcRef, (nuint)offset);
                    Vector64.StoreUnsafe(dstVec ^ srcVec, ref dstRef, (nuint)offset);
                }
            }

            for (; offset <= length - 4; offset += 4)
            {
                uint dstValue = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref dstRef, (nint)offset));
                uint srcValue = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, (nint)offset));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, (nint)offset), dstValue ^ srcValue);
            }

            if (offset <= length - 2)
            {
                ushort dstValue = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref dstRef, (nint)offset));
                ushort srcValue = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref srcRef, (nint)offset));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, (nint)offset), (ushort)(dstValue ^ srcValue));
                offset += 2;
            }

            for (; offset < length; offset += 1)
            {
                Unsafe.Add(ref dstRef, (nint)offset) ^= Unsafe.Add(ref srcRef, (nint)offset);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        internal static void Copy(Span<byte> destination, ReadOnlySpan<byte> source)
        {
            if (destination.Length != source.Length)
            {
                throw new ArgumentException("Destination and source spans must have identical lengths.", nameof(source));
            }

            if (destination.IsEmpty)
            {
                return;
            }

            ref byte dstRef = ref MemoryMarshal.GetReference(destination);
            ref byte srcRef = ref MemoryMarshal.GetReference(source);
            int length = destination.Length;
            int offset = 0;

            if (IsEnabled)
            {
                for (; offset <= length - Vector512<byte>.Count; offset += Vector512<byte>.Count)
                {
                    var srcVec = Vector512.LoadUnsafe(ref srcRef, (nuint)offset);
                    Vector512.StoreUnsafe(srcVec, ref dstRef, (nuint)offset);
                }

                for (; offset <= length - Vector256<byte>.Count; offset += Vector256<byte>.Count)
                {
                    var srcVec = Vector256.LoadUnsafe(ref srcRef, (nuint)offset);
                    Vector256.StoreUnsafe(srcVec, ref dstRef, (nuint)offset);
                }

                for (; offset <= length - Vector128<byte>.Count; offset += Vector128<byte>.Count)
                {
                    var srcVec = Vector128.LoadUnsafe(ref srcRef, (nuint)offset);
                    Vector128.StoreUnsafe(srcVec, ref dstRef, (nuint)offset);
                }

                for (; offset <= length - Vector64<byte>.Count; offset += Vector64<byte>.Count)
                {
                    var srcVec = Vector64.LoadUnsafe(ref srcRef, (nuint)offset);
                    Vector64.StoreUnsafe(srcVec, ref dstRef, (nuint)offset);
                }
            }

            for (; offset <= length - 4; offset += 4)
            {
                uint value = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, (nint)offset));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, (nint)offset), value);
            }

            if (offset <= length - 2)
            {
                ushort value = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref srcRef, (nint)offset));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, (nint)offset), value);
                offset += 2;
            }

            for (; offset < length; offset += 1)
            {
                Unsafe.Add(ref dstRef, (nint)offset) = Unsafe.Add(ref srcRef, (nint)offset);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        internal static void Clear(Span<byte> destination)
        {
            if (destination.IsEmpty)
            {
                return;
            }

            ref byte dstRef = ref MemoryMarshal.GetReference(destination);
            int length = destination.Length;
            int offset = 0;

            if (IsEnabled)
            {
                var zero512 = Vector512<byte>.Zero;
                for (; offset <= length - Vector512<byte>.Count; offset += Vector512<byte>.Count)
                {
                    Vector512.StoreUnsafe(zero512, ref dstRef, (nuint)offset);
                }

                var zero256 = Vector256<byte>.Zero;
                for (; offset <= length - Vector256<byte>.Count; offset += Vector256<byte>.Count)
                {
                    Vector256.StoreUnsafe(zero256, ref dstRef, (nuint)offset);
                }

                var zero128 = Vector128<byte>.Zero;
                for (; offset <= length - Vector128<byte>.Count; offset += Vector128<byte>.Count)
                {
                    Vector128.StoreUnsafe(zero128, ref dstRef, (nuint)offset);
                }

                var zero64 = Vector64<byte>.Zero;
                for (; offset <= length - Vector64<byte>.Count; offset += Vector64<byte>.Count)
                {
                    Vector64.StoreUnsafe(zero64, ref dstRef, (nuint)offset);
                }
            }

            for (; offset <= length - 4; offset += 4)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, (nint)offset), 0u);
            }

            if (offset <= length - 2)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, (nint)offset), (ushort)0);
                offset += 2;
            }

            for (; offset < length; offset += 1)
            {
                Unsafe.Add(ref dstRef, (nint)offset) = 0;
            }
        }

        // ==============================================
        // MulAddByConst optimized: precomputed nibble LUTs
        // ==============================================
        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        internal static void MulAddByConst(Span<byte> destination, ReadOnlySpan<byte> source, byte factor)
        {
            if (destination.Length != source.Length)
            {
                throw new ArgumentException("Destination and source spans must have identical lengths.", nameof(source));
            }

            int length = destination.Length;
            if (factor == 0 || length == 0)
            {
                return;
            }

            if (factor == 1)
            {
                Xor(destination, source);
                return;
            }

            ref byte dstRef = ref MemoryMarshal.GetReference(destination);
            ref byte srcRef = ref MemoryMarshal.GetReference(source);

            // Load factor-specific nibble LUTs once (precomputed during Initialize)
            ref byte lowRef = ref GetNibbleLowRef(factor);
            ref byte highRef = ref GetNibbleHighRef(factor);

            int offset = 0;

            if (IsEnabled)
            {
                // Create register-replicated LUT vectors (no temp buffers)
                var low128 = Vector128.LoadUnsafe(ref lowRef);
                var high128 = Vector128.LoadUnsafe(ref highRef);

                var low256 = Vector256.Create(low128, low128);
                var high256 = Vector256.Create(high128, high128);

                var low512 = Vector512.Create(low256, low256);
                var high512 = Vector512.Create(high256, high256);

                var mask128 = Vector128.Create((byte)0x0F);
                var mask256 = Vector256.Create(mask128, mask128);
                var mask512 = Vector512.Create(mask256, mask256);

                for (; offset <= length - Vector512<byte>.Count; offset += Vector512<byte>.Count)
                {
                    var s = Vector512.LoadUnsafe(ref srcRef, (nuint)offset);
                    var d = Vector512.LoadUnsafe(ref dstRef, (nuint)offset);
                    var m = MultiplyVector(s, low512, high512, mask512);
                    Vector512.StoreUnsafe(d ^ m, ref dstRef, (nuint)offset);
                }

                for (; offset <= length - Vector256<byte>.Count; offset += Vector256<byte>.Count)
                {
                    var s = Vector256.LoadUnsafe(ref srcRef, (nuint)offset);
                    var d = Vector256.LoadUnsafe(ref dstRef, (nuint)offset);
                    var m = MultiplyVector(s, low256, high256, mask256);
                    Vector256.StoreUnsafe(d ^ m, ref dstRef, (nuint)offset);
                }

                for (; offset <= length - Vector128<byte>.Count; offset += Vector128<byte>.Count)
                {
                    var s = Vector128.LoadUnsafe(ref srcRef, (nuint)offset);
                    var d = Vector128.LoadUnsafe(ref dstRef, (nuint)offset);
                    var m = MultiplyVector(s, low128, high128, mask128);
                    Vector128.StoreUnsafe(d ^ m, ref dstRef, (nuint)offset);
                }

                for (; offset <= length - Vector64<byte>.Count; offset += Vector64<byte>.Count)
                {
                    var s = Vector64.LoadUnsafe(ref srcRef, (nuint)offset);
                    var d = Vector64.LoadUnsafe(ref dstRef, (nuint)offset);
                    var m = MultiplyVector(s, low128, high128, mask128);
                    Vector64.StoreUnsafe(d ^ m, ref dstRef, (nuint)offset);
                }
            }

            // Scalar tail: unrolled 16/8/4/2/1
            for (; offset <= length - 16; offset += 16)
            {
                Unsafe.Add(ref dstRef, (nint)(offset + 0)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 0)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 1)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 1)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 2)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 2)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 3)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 3)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 4)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 4)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 5)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 5)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 6)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 6)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 7)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 7)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 8)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 8)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 9)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 9)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 10)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 10)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 11)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 11)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 12)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 12)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 13)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 13)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 14)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 14)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 15)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 15)), ref lowRef, ref highRef);
            }

            for (; offset <= length - 8; offset += 8)
            {
                Unsafe.Add(ref dstRef, (nint)(offset + 0)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 0)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 1)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 1)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 2)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 2)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 3)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 3)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 4)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 4)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 5)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 5)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 6)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 6)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 7)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 7)), ref lowRef, ref highRef);
            }

            for (; offset <= length - 4; offset += 4)
            {
                Unsafe.Add(ref dstRef, (nint)(offset + 0)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 0)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 1)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 1)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 2)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 2)), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 3)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 3)), ref lowRef, ref highRef);
            }

            if (offset <= length - 2)
            {
                Unsafe.Add(ref dstRef, (nint)offset) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)offset), ref lowRef, ref highRef);
                Unsafe.Add(ref dstRef, (nint)(offset + 1)) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)(offset + 1)), ref lowRef, ref highRef);
                offset += 2;
            }

            for (; offset < length; offset++)
            {
                Unsafe.Add(ref dstRef, (nint)offset) ^= MultiplyScalar(Unsafe.Add(ref srcRef, (nint)offset), ref lowRef, ref highRef);
            }
        }

        // ==============================================
        // MulInPlace optimized: precomputed nibble LUTs
        // ==============================================
        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        internal static void MulInPlace(Span<byte> destination, byte factor)
        {
            if (destination.IsEmpty)
            {
                return;
            }

            if (factor == 0)
            {
                Clear(destination);
                return;
            }

            if (factor == 1)
            {
                return;
            }

            ref byte dstRef = ref MemoryMarshal.GetReference(destination);
            int length = destination.Length;
            int offset = 0;

            // Load factor-specific nibble LUTs once
            ref byte lowRef = ref GetNibbleLowRef(factor);
            ref byte highRef = ref GetNibbleHighRef(factor);

            if (IsEnabled)
            {
                var low128 = Vector128.LoadUnsafe(ref lowRef);
                var high128 = Vector128.LoadUnsafe(ref highRef);

                var low256 = Vector256.Create(low128, low128);
                var high256 = Vector256.Create(high128, high128);

                var low512 = Vector512.Create(low256, low256);
                var high512 = Vector512.Create(high256, high256);

                var mask128 = Vector128.Create((byte)0x0F);
                var mask256 = Vector256.Create(mask128, mask128);
                var mask512 = Vector512.Create(mask256, mask256);

                for (; offset <= length - Vector512<byte>.Count; offset += Vector512<byte>.Count)
                {
                    var d = Vector512.LoadUnsafe(ref dstRef, (nuint)offset);
                    var m = MultiplyVector(d, low512, high512, mask512);
                    Vector512.StoreUnsafe(m, ref dstRef, (nuint)offset);
                }

                for (; offset <= length - Vector256<byte>.Count; offset += Vector256<byte>.Count)
                {
                    var d = Vector256.LoadUnsafe(ref dstRef, (nuint)offset);
                    var m = MultiplyVector(d, low256, high256, mask256);
                    Vector256.StoreUnsafe(m, ref dstRef, (nuint)offset);
                }

                for (; offset <= length - Vector128<byte>.Count; offset += Vector128<byte>.Count)
                {
                    var d = Vector128.LoadUnsafe(ref dstRef, (nuint)offset);
                    var m = MultiplyVector(d, low128, high128, mask128);
                    Vector128.StoreUnsafe(m, ref dstRef, (nuint)offset);
                }

                for (; offset <= length - Vector64<byte>.Count; offset += Vector64<byte>.Count)
                {
                    var d = Vector64.LoadUnsafe(ref dstRef, (nuint)offset);
                    var m = MultiplyVector(d, low128, high128, mask128);
                    Vector64.StoreUnsafe(m, ref dstRef, (nuint)offset);
                }
            }

            // Scalar tail: unrolled 16/8/4/2/1
            for (; offset <= length - 16; offset += 16)
            {
                ref byte d0 = ref Unsafe.Add(ref dstRef, (nint)(offset + 0)); d0 = MultiplyScalar(d0, ref lowRef, ref highRef);
                ref byte d1 = ref Unsafe.Add(ref dstRef, (nint)(offset + 1)); d1 = MultiplyScalar(d1, ref lowRef, ref highRef);
                ref byte d2 = ref Unsafe.Add(ref dstRef, (nint)(offset + 2)); d2 = MultiplyScalar(d2, ref lowRef, ref highRef);
                ref byte d3 = ref Unsafe.Add(ref dstRef, (nint)(offset + 3)); d3 = MultiplyScalar(d3, ref lowRef, ref highRef);
                ref byte d4 = ref Unsafe.Add(ref dstRef, (nint)(offset + 4)); d4 = MultiplyScalar(d4, ref lowRef, ref highRef);
                ref byte d5 = ref Unsafe.Add(ref dstRef, (nint)(offset + 5)); d5 = MultiplyScalar(d5, ref lowRef, ref highRef);
                ref byte d6 = ref Unsafe.Add(ref dstRef, (nint)(offset + 6)); d6 = MultiplyScalar(d6, ref lowRef, ref highRef);
                ref byte d7 = ref Unsafe.Add(ref dstRef, (nint)(offset + 7)); d7 = MultiplyScalar(d7, ref lowRef, ref highRef);
                ref byte d8 = ref Unsafe.Add(ref dstRef, (nint)(offset + 8)); d8 = MultiplyScalar(d8, ref lowRef, ref highRef);
                ref byte d9 = ref Unsafe.Add(ref dstRef, (nint)(offset + 9)); d9 = MultiplyScalar(d9, ref lowRef, ref highRef);
                ref byte dA = ref Unsafe.Add(ref dstRef, (nint)(offset + 10)); dA = MultiplyScalar(dA, ref lowRef, ref highRef);
                ref byte dB = ref Unsafe.Add(ref dstRef, (nint)(offset + 11)); dB = MultiplyScalar(dB, ref lowRef, ref highRef);
                ref byte dC = ref Unsafe.Add(ref dstRef, (nint)(offset + 12)); dC = MultiplyScalar(dC, ref lowRef, ref highRef);
                ref byte dD = ref Unsafe.Add(ref dstRef, (nint)(offset + 13)); dD = MultiplyScalar(dD, ref lowRef, ref highRef);
                ref byte dE = ref Unsafe.Add(ref dstRef, (nint)(offset + 14)); dE = MultiplyScalar(dE, ref lowRef, ref highRef);
                ref byte dF = ref Unsafe.Add(ref dstRef, (nint)(offset + 15)); dF = MultiplyScalar(dF, ref lowRef, ref highRef);
            }

            for (; offset <= length - 8; offset += 8)
            {
                ref byte d0 = ref Unsafe.Add(ref dstRef, (nint)(offset + 0)); d0 = MultiplyScalar(d0, ref lowRef, ref highRef);
                ref byte d1 = ref Unsafe.Add(ref dstRef, (nint)(offset + 1)); d1 = MultiplyScalar(d1, ref lowRef, ref highRef);
                ref byte d2 = ref Unsafe.Add(ref dstRef, (nint)(offset + 2)); d2 = MultiplyScalar(d2, ref lowRef, ref highRef);
                ref byte d3 = ref Unsafe.Add(ref dstRef, (nint)(offset + 3)); d3 = MultiplyScalar(d3, ref lowRef, ref highRef);
                ref byte d4 = ref Unsafe.Add(ref dstRef, (nint)(offset + 4)); d4 = MultiplyScalar(d4, ref lowRef, ref highRef);
                ref byte d5 = ref Unsafe.Add(ref dstRef, (nint)(offset + 5)); d5 = MultiplyScalar(d5, ref lowRef, ref highRef);
                ref byte d6 = ref Unsafe.Add(ref dstRef, (nint)(offset + 6)); d6 = MultiplyScalar(d6, ref lowRef, ref highRef);
                ref byte d7 = ref Unsafe.Add(ref dstRef, (nint)(offset + 7)); d7 = MultiplyScalar(d7, ref lowRef, ref highRef);
            }

            for (; offset <= length - 4; offset += 4)
            {
                ref byte d0 = ref Unsafe.Add(ref dstRef, (nint)(offset + 0)); d0 = MultiplyScalar(d0, ref lowRef, ref highRef);
                ref byte d1 = ref Unsafe.Add(ref dstRef, (nint)(offset + 1)); d1 = MultiplyScalar(d1, ref lowRef, ref highRef);
                ref byte d2 = ref Unsafe.Add(ref dstRef, (nint)(offset + 2)); d2 = MultiplyScalar(d2, ref lowRef, ref highRef);
                ref byte d3 = ref Unsafe.Add(ref dstRef, (nint)(offset + 3)); d3 = MultiplyScalar(d3, ref lowRef, ref highRef);
            }

            if (offset <= length - 2)
            {
                ref byte d0 = ref Unsafe.Add(ref dstRef, (nint)offset); d0 = MultiplyScalar(d0, ref lowRef, ref highRef);
                ref byte d1 = ref Unsafe.Add(ref dstRef, (nint)(offset + 1)); d1 = MultiplyScalar(d1, ref lowRef, ref highRef);
                offset += 2;
            }

            for (; offset < length; offset += 1)
            {
                ref byte d = ref Unsafe.Add(ref dstRef, (nint)offset);
                d = MultiplyScalar(d, ref lowRef, ref highRef);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte MultiplyScalar(byte value, ref byte lowNibbleRef, ref byte highNibbleRef)
        {
            int lowIndex = value & 0x0F;
            int highIndex = (value >> 4) & 0x0F;
            byte low = Unsafe.Add(ref lowNibbleRef, lowIndex);
            byte high = Unsafe.Add(ref highNibbleRef, highIndex);
            return (byte)(low ^ high);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector512<byte> MultiplyVector(Vector512<byte> value, Vector512<byte> lowLut, Vector512<byte> highLut, Vector512<byte> mask)
        {
            var low = value & mask;
            var high = Vector512.ShiftRightLogical(value, 4);
            var lowProduct = Vector512.Shuffle(lowLut, low);
            var highProduct = Vector512.Shuffle(highLut, high);
            return lowProduct ^ highProduct;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<byte> MultiplyVector(Vector256<byte> value, Vector256<byte> lowLut, Vector256<byte> highLut, Vector256<byte> mask)
        {
            var low = value & mask;
            var high = Vector256.ShiftRightLogical(value, 4);
            var lowProduct = Vector256.Shuffle(lowLut, low);
            var highProduct = Vector256.Shuffle(highLut, high);
            return lowProduct ^ highProduct;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<byte> MultiplyVector(Vector128<byte> value, Vector128<byte> lowLut, Vector128<byte> highLut, Vector128<byte> mask)
        {
            var low = value & mask;
            var high = Vector128.ShiftRightLogical(value, 4);
            var lowProduct = Vector128.Shuffle(lowLut, low);
            var highProduct = Vector128.Shuffle(highLut, high);
            return lowProduct ^ highProduct;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector64<byte> MultiplyVector(Vector64<byte> value, Vector128<byte> lowLut, Vector128<byte> highLut, Vector128<byte> mask)
        {
            var widened = Vector128.Create(value, Vector64<byte>.Zero);
            var multiplied = MultiplyVector(widened, lowLut, highLut, mask);
            return multiplied.GetLower();
        }

    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void SymbolXor(Span<byte> destination, ReadOnlySpan<byte> source)
    {
        Simd.Xor(destination, source);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void SimdCopy(Span<byte> destination, ReadOnlySpan<byte> source)
    {
        Simd.Copy(destination, source);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void SimdClear(Span<byte> destination)
    {
        Simd.Clear(destination);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void SymbolMultiply(Span<byte> destination, byte factor)
    {
        Simd.MulInPlace(destination, factor);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static void MultiplyAdd(Span<byte> destination, ReadOnlySpan<byte> source, byte factor)
    {
        Simd.MulAddByConst(destination, source, factor);
    }

    internal readonly struct TupleData
    {
        internal TupleData(int degree, int a, int b, int extendedDegree, int extendedA, int extendedB)
        {
            Degree = degree;
            A = a;
            B = b;
            ExtendedDegree = extendedDegree;
            ExtendedA = extendedA;
            ExtendedB = extendedB;
        }

        internal int Degree { get; }
        internal int A { get; }
        internal int B { get; }
        internal int ExtendedDegree { get; }
        internal int ExtendedA { get; }
        internal int ExtendedB { get; }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    internal static TupleData TupleGeneratorCreate(in RaptorQParameterSet parameters, uint encodingSymbolId)
    {
        const uint DegreeModulus = 1u << 20;

        int jValue = parameters.J;
        int aBase = 53591 + (jValue * 997);
        if ((aBase & 1) == 0)
        {
            aBase += 1;
        }

        int bBase = 10267 * (jValue + 1);
        uint yValue = (uint)(bBase + encodingSymbolId * aBase);

        uint vValue = RaptorQRandomNext(yValue, 0, DegreeModulus);
        int degree = DegreeDistributionSample(vValue, parameters.W);

        int aValue = 1 + (int)RaptorQRandomNext(yValue, 1, (uint)(parameters.W - 1));
        int bValue = (int)RaptorQRandomNext(yValue, 2, (uint)parameters.W);

        int extendedDegree = degree < 4 ? 2 + (int)RaptorQRandomNext(encodingSymbolId, 3, 2) : 2;
        int extendedA = 1 + (int)RaptorQRandomNext(encodingSymbolId, 4, (uint)(parameters.P1 - 1));
        int extendedB = (int)RaptorQRandomNext(encodingSymbolId, 5, (uint)parameters.P1);

        return new TupleData(degree, aValue, bValue, extendedDegree, extendedA, extendedB);
    }
}