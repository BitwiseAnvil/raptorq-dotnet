namespace RaptorQ;

/// <summary>
/// Recovers the K source symbols of one source block from any sufficient set of its encoding
/// symbols (RFC 6330 section 5.4).
/// </summary>
internal sealed class SourceBlockDecoder
{
    private readonly BlockParameters _parameters;
    private readonly int _symbolSize;
    private readonly SymbolBuffer _source;
    private readonly ulong[] _haveSource;
    private int _sourceCount;

    private SymbolBuffer? _repair;
    private List<int>? _repairIds;
    private HashSet<int>? _repairSet;

    public SourceBlockDecoder(int sourceSymbols, int symbolSize)
    {
        _parameters = new BlockParameters(sourceSymbols);
        _symbolSize = symbolSize;
        _source = new SymbolBuffer(symbolSize, sourceSymbols);
        _haveSource = new ulong[(sourceSymbols + 63) >> 6];
    }

    public int SourceSymbolCount => _parameters.K;

    public bool IsComplete { get; private set; }

    /// <summary>
    /// The most encoding symbols a block keeps: K plus this margin. A block that has not been
    /// recovered by then is not going to be, short of a set of symbols no encoder would send by
    /// chance, so further symbols are ignored and memory stays bounded.
    /// </summary>
    private int MaxStoredSymbols => _parameters.K + 64 + (_parameters.K >> 4);

    /// <summary>The number of distinct encoding symbols received so far.</summary>
    public int ReceivedSymbolCount => _sourceCount + (_repairIds?.Count ?? 0);

    /// <summary>Returns source symbol <paramref name="index"/>. Valid once the block is complete.</summary>
    public ReadOnlySpan<byte> GetSourceSymbol(int index) => _source[index];

    /// <summary>
    /// Adds one encoding symbol. A symbol shorter than the symbol size is extended with zeros.
    /// Duplicates, and symbols that arrive after the block is complete, are ignored. The solver to
    /// decode with may be shared between blocks.
    /// </summary>
    public void AddSymbol(int encodingSymbolId, ReadOnlySpan<byte> symbol, InactivationSolver solver)
    {
        if (IsComplete)
        {
            return;
        }

        int k = _parameters.K;
        if (encodingSymbolId < k)
        {
            ulong bit = 1UL << (encodingSymbolId & 63);
            ref ulong word = ref _haveSource[encodingSymbolId >> 6];
            if ((word & bit) != 0)
            {
                return;
            }

            word |= bit;
            Store(symbol, _source[encodingSymbolId]);
            _sourceCount++;
        }
        else
        {
            _repairSet ??= new HashSet<int>();
            if (ReceivedSymbolCount >= MaxStoredSymbols || !_repairSet.Add(encodingSymbolId))
            {
                return;
            }

            _repair ??= new SymbolBuffer(_symbolSize, 0);
            _repairIds ??= new List<int>();
            Store(symbol, _repair[_repair.Add()]);
            _repairIds.Add(encodingSymbolId);
        }

        if (_sourceCount == k)
        {
            Complete();
        }
        else if (ReceivedSymbolCount >= k)
        {
            // Section 5.8 states the recovery requirements at K', K'+1 and K'+2 received symbols,
            // where the K' - K padding symbols count as received. So a solve is attempted as soon
            // as K symbols have arrived, and again with every further symbol. A solve that still
            // fails after 8 extra symbols is not failing by chance, so from there on it is retried
            // only when the number of extra symbols doubles.
            int extra = ReceivedSymbolCount - k;
            if (extra <= 8 || (extra & (extra - 1)) == 0)
            {
                TryDecode(solver);
            }
        }
    }

    private static void Store(ReadOnlySpan<byte> symbol, Span<byte> destination)
    {
        symbol.CopyTo(destination);
        destination.Slice(symbol.Length).Clear();
    }

    private void TryDecode(InactivationSolver solver)
    {
        int k = _parameters.K;
        int padding = _parameters.KPrime - k;
        int repairCount = _repairIds!.Count;

        int[] internalSymbolIds = new int[_sourceCount + padding + repairCount];
        int[] references = new int[internalSymbolIds.Length];
        int row = 0;

        for (int esi = 0; esi < k; esi++)
        {
            if (HaveSource(esi))
            {
                internalSymbolIds[row] = esi;
                references[row] = esi;
                row++;
            }
        }

        // The padding symbols of the extended source block are known to be zero.
        for (int i = 0; i < padding; i++)
        {
            internalSymbolIds[row] = k + i;
            references[row] = ReceivedSymbols.Zero;
            row++;
        }

        for (int i = 0; i < repairCount; i++)
        {
            internalSymbolIds[row] = _parameters.ToInternalSymbolId(_repairIds[i]);
            references[row] = ReceivedSymbols.FirstRepair - i;
            row++;
        }

        var intermediate = new SymbolBuffer(_symbolSize, _parameters.L);
        if (!solver.TrySolve(in _parameters, internalSymbolIds, new ReceivedSymbols(_source, _repair!, references), intermediate))
        {
            return;
        }

        // The second encoding step regenerates the source symbols that were not received.
        Span<int> columns = stackalloc int[Generators.MaxEncodingRowWeight];
        for (int esi = 0; esi < k; esi++)
        {
            if (HaveSource(esi))
            {
                continue;
            }

            int count = Generators.WriteEncodingRow(in _parameters, (uint)esi, columns);
            Span<byte> destination = _source[esi];
            intermediate[columns[0]].CopyTo(destination);
            for (int i = 1; i < count; i++)
            {
                Gf256.Xor(destination, intermediate[columns[i]]);
            }
        }

        Complete();
    }

    private bool HaveSource(int esi) => (_haveSource[esi >> 6] & (1UL << (esi & 63))) != 0;

    private void Complete()
    {
        IsComplete = true;
        _repair = null;
        _repairIds = null;
        _repairSet = null;
    }

    /// <summary>Maps the rows of a solve to the stored source, padding and repair symbols.</summary>
    private sealed class ReceivedSymbols : SymbolSource
    {
        public const int Zero = -1;
        public const int FirstRepair = -2;

        private readonly SymbolBuffer _source;
        private readonly SymbolBuffer _repair;
        private readonly int[] _references;

        public ReceivedSymbols(SymbolBuffer source, SymbolBuffer repair, int[] references)
        {
            _source = source;
            _repair = repair;
            _references = references;
        }

        public override ReadOnlySpan<byte> GetSymbol(int index)
        {
            int reference = _references[index];
            if (reference >= 0)
            {
                return _source[reference];
            }

            return reference == Zero ? default : _repair[FirstRepair - reference];
        }
    }
}
