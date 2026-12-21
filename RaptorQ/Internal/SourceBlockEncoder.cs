namespace RaptorQ;

/// <summary>
/// Produces the encoding symbols of one source block: the K source symbols and any number of
/// repair symbols (RFC 6330 section 5.3).
/// </summary>
internal sealed class SourceBlockEncoder
{
    private readonly BlockParameters _parameters;
    private readonly int _symbolSize;
    private readonly SymbolSource _source;
    private readonly object _gate = new();
    private volatile SymbolBuffer? _intermediate;

    /// <param name="sourceSymbols">K, the number of source symbols.</param>
    /// <param name="symbolSize">T, the symbol size in octets.</param>
    /// <param name="source">The K source symbols. They must not change while the encoder is in use.</param>
    public SourceBlockEncoder(int sourceSymbols, int symbolSize, SymbolSource source)
    {
        _parameters = new BlockParameters(sourceSymbols);
        _symbolSize = symbolSize;
        _source = source;
    }

    public int SourceSymbolCount => _parameters.K;

    /// <summary>The L intermediate symbols of the block, computed on first use.</summary>
    internal SymbolBuffer IntermediateSymbols => _intermediate ?? ComputeIntermediateSymbols();

    /// <summary>Writes the encoding symbol with the given Encoding Symbol ID. Safe to call from several threads.</summary>
    public void WriteSymbol(int encodingSymbolId, Span<byte> destination)
    {
        if (destination.Length != _symbolSize)
        {
            throw new ArgumentException("The destination must be exactly one symbol long.", nameof(destination));
        }

        if (encodingSymbolId < _parameters.K)
        {
            ReadOnlySpan<byte> symbol = _source.GetSymbol(encodingSymbolId);
            if (symbol.IsEmpty)
            {
                destination.Clear();
            }
            else
            {
                symbol.CopyTo(destination);
            }

            return;
        }

        SymbolBuffer intermediate = _intermediate ?? ComputeIntermediateSymbols();

        Span<int> columns = stackalloc int[Generators.MaxEncodingRowWeight];
        int count = Generators.WriteEncodingRow(in _parameters, (uint)_parameters.ToInternalSymbolId(encodingSymbolId), columns);

        intermediate[columns[0]].CopyTo(destination);
        for (int i = 1; i < count; i++)
        {
            Gf256.Xor(destination, intermediate[columns[i]]);
        }
    }

    /// <summary>
    /// The first encoding step, section 5.3.3: the intermediate symbols are the solution of the
    /// system whose encoding rows are the K' symbols of the extended source block.
    /// </summary>
    private SymbolBuffer ComputeIntermediateSymbols()
    {
        lock (_gate)
        {
            if (_intermediate is { } existing)
            {
                return existing;
            }

            int[] internalSymbolIds = new int[_parameters.KPrime];
            for (int i = 0; i < internalSymbolIds.Length; i++)
            {
                internalSymbolIds[i] = i;
            }

            var intermediate = new SymbolBuffer(_symbolSize, _parameters.L);
            var solver = new InactivationSolver();
            if (!solver.TrySolve(in _parameters, internalSymbolIds, new ExtendedSourceBlock(_source, _parameters.K), intermediate))
            {
                // Table 2 of the RFC lists exactly the K' for which this system is invertible.
                throw new InvalidOperationException("The intermediate symbols could not be computed.");
            }

            _intermediate = intermediate;
            return intermediate;
        }
    }

    /// <summary>The source symbols followed by K' - K padding symbols of zeros (section 5.3.1).</summary>
    private sealed class ExtendedSourceBlock : SymbolSource
    {
        private readonly SymbolSource _source;
        private readonly int _sourceSymbols;

        public ExtendedSourceBlock(SymbolSource source, int sourceSymbols)
        {
            _source = source;
            _sourceSymbols = sourceSymbols;
        }

        public override ReadOnlySpan<byte> GetSymbol(int index)
        {
            return index < _sourceSymbols ? _source.GetSymbol(index) : default;
        }
    }
}
