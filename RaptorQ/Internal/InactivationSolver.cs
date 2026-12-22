using System.Numerics;

namespace RaptorQ;

/// <summary>Supplies the value of each encoding symbol that takes part in a solve.</summary>
internal abstract class SymbolSource
{
    /// <summary>
    /// Returns the symbol with the given position in the list handed to the solver. An empty span
    /// stands for a symbol of all zero octets.
    /// </summary>
    public abstract ReadOnlySpan<byte> GetSymbol(int index);
}

/// <summary>
/// Computes the L intermediate symbols of a source block from a set of encoding symbols, by solving
/// the linear system of RFC 6330 section 5.3.3.4.2 (for encoding) or 5.4.2.1 (for decoding).
/// </summary>
/// <remarks>
/// <para>
/// The system has one row per constraint: S LDPC rows and one row per encoding symbol, all with
/// entries 0 or 1 and few of them, and H HDPC rows over GF(256) that are dense. The method is
/// inactivation decoding, as in section 5.4.2, arranged as follows.
/// </para>
/// <para>
/// 1. Peeling. Repeatedly take the binary row with the fewest entries in columns that are still
/// active. One of those columns becomes the row's pivot; the others are set aside as inactive.
/// The row is then added to every other row that has an entry in the pivot column. Because the
/// chosen row has no other active entry, this creates no new entries among active columns; each row
/// only gains entries in inactive columns, and those are kept as one bit per inactive column. The
/// PI columns are inactive from the start.
/// </para>
/// <para>
/// 2. Dense solve. The rows that were never chosen, and the HDPC rows with the pivot columns
/// substituted out, form a small dense system in the inactive columns only. It is solved by
/// Gaussian elimination over GF(256).
/// </para>
/// <para>
/// 3. Substitution. Each pivot column is then computed from the original, sparse row that chose
/// it, in the order the rows were chosen: every other entry of that row is an inactive column or
/// an earlier pivot column, so its value is already known.
/// </para>
/// <para>
/// The result is exact: the solve succeeds whenever the system has rank L, which is what section
/// 5.8 asks of a decoder.
/// </para>
/// </remarks>
internal sealed class InactivationSolver
{
    private const byte Active = 0;
    private const byte Pivot = 1;
    private const byte Inactive = 2;

    // Sparse binary rows (compressed sparse row) and, for the LT columns, the rows of each column.
    private int[] _rowStart = Array.Empty<int>();
    private int[] _rowColumns = Array.Empty<int>();
    private int[] _columnStart = Array.Empty<int>();
    private int[] _columnRows = Array.Empty<int>();

    // Per row: number of entries in active columns, links of the bucket list it is in, and whether
    // it has been chosen as a pivot row.
    private int[] _activeCount = Array.Empty<int>();
    private int[] _next = Array.Empty<int>();
    private int[] _previous = Array.Empty<int>();
    private bool[] _chosen = Array.Empty<bool>();
    private int[] _bucketHead = Array.Empty<int>();

    // Per column: state, index among the inactive columns, and the row that chose it as pivot.
    private byte[] _columnState = Array.Empty<byte>();
    private int[] _inactiveIndex = Array.Empty<int>();
    private int[] _pivotRowOfColumn = Array.Empty<int>();

    // Pivots in the order they were chosen, and the column of each inactive index.
    private int[] _pivotRows = Array.Empty<int>();
    private int[] _pivotColumns = Array.Empty<int>();
    private int[] _inactiveColumns = Array.Empty<int>();

    // One bit per (row, inactive column).
    private ulong[] _inactiveBits = Array.Empty<ulong>();
    private int _wordsPerRow;

    // The dense system.
    private byte[] _dense = Array.Empty<byte>();
    private int[] _denseSymbol = Array.Empty<int>();
    private bool[] _denseIsHdpc = Array.Empty<bool>();
    private byte[] _hdpcAccumulator = Array.Empty<byte>();

    /// <summary>The number of inactive columns in the most recent solve.</summary>
    public int LastInactiveColumnCount { get; private set; }

    /// <summary>
    /// Room for inactive columns beyond the PI columns before the bit matrix has to grow, or -1 for
    /// the default. Tests set it to 0 to exercise the growth.
    /// </summary>
    internal int InactiveColumnSlack { get; set; } = -1;

    /// <summary>
    /// Solves for the intermediate symbols.
    /// </summary>
    /// <param name="parameters">The parameters of the source block.</param>
    /// <param name="internalSymbolIds">The Internal Symbol ID of each encoding symbol; at least K' of them, all distinct.</param>
    /// <param name="symbols">The values of those encoding symbols, in the same order.</param>
    /// <param name="intermediate">Receives the L intermediate symbols.</param>
    /// <returns>False if the encoding symbols do not determine the intermediate symbols.</returns>
    public bool TrySolve(in BlockParameters parameters, ReadOnlySpan<int> internalSymbolIds, SymbolSource symbols, SymbolBuffer intermediate)
    {
        int l = parameters.L;
        int s = parameters.S;
        int h = parameters.H;
        int w = parameters.W;
        int p = parameters.P;
        int encodingRows = internalSymbolIds.Length;
        int binaryRows = s + encodingRows;
        int symbolSize = intermediate.SymbolSize;

        if (encodingRows < parameters.KPrime)
        {
            return false;
        }

        intermediate.EnsureCount(l);
        Gf256.EnsureTables();

        BuildRows(in parameters, internalSymbolIds);
        BuildColumns(binaryRows, w);

        // Working copies of the right-hand sides: zero for LDPC and HDPC rows, the symbol value for
        // encoding rows. Rows 0..S-1 are LDPC, S..S+n-1 are encoding rows, then H HDPC rows.
        var working = new SymbolBuffer(symbolSize, binaryRows + h);
        for (int e = 0; e < encodingRows; e++)
        {
            ReadOnlySpan<byte> value = symbols.GetSymbol(e);
            if (!value.IsEmpty)
            {
                value.CopyTo(working[s + e]);
            }
        }

        // ---- Phase 1: peeling with inactivation ----

        EnsureLength(ref _columnState, l);
        EnsureLength(ref _inactiveIndex, l);
        EnsureLength(ref _pivotRowOfColumn, l);
        EnsureLength(ref _inactiveColumns, l);
        EnsureLength(ref _pivotRows, l);
        EnsureLength(ref _pivotColumns, l);
        EnsureLength(ref _chosen, binaryRows);
        Array.Clear(_columnState, 0, l);
        Array.Clear(_chosen, 0, binaryRows);

        // The P PI columns start inactive, with inactive indices 0..P-1.
        int inactiveCount = p;
        for (int column = w; column < l; column++)
        {
            _columnState[column] = Inactive;
            _inactiveIndex[column] = column - w;
            _inactiveColumns[column - w] = column;
        }

        int slack = InactiveColumnSlack >= 0 ? InactiveColumnSlack : Math.Max(64, l / 32);
        _wordsPerRow = Math.Max(1, (p + slack + 63) >> 6);
        if ((long)binaryRows * _wordsPerRow > Array.MaxLength)
        {
            return false;
        }

        EnsureLength(ref _inactiveBits, binaryRows * _wordsPerRow);
        Array.Clear(_inactiveBits, 0, binaryRows * _wordsPerRow);

        EnsureLength(ref _activeCount, binaryRows);
        EnsureLength(ref _next, binaryRows);
        EnsureLength(ref _previous, binaryRows);

        int maxActive = 0;
        for (int row = 0; row < binaryRows; row++)
        {
            int count = 0;
            for (int i = _rowStart[row]; i < _rowStart[row + 1]; i++)
            {
                int column = _rowColumns[i];
                if (column < w)
                {
                    count++;
                }
                else
                {
                    int bit = column - w;
                    _inactiveBits[(row * _wordsPerRow) + (bit >> 6)] |= 1UL << (bit & 63);
                }
            }

            _activeCount[row] = count;
            maxActive = Math.Max(maxActive, count);
        }

        EnsureLength(ref _bucketHead, maxActive + 1);
        Array.Fill(_bucketHead, -1, 0, maxActive + 1);
        for (int row = 0; row < binaryRows; row++)
        {
            if (_activeCount[row] > 0)
            {
                BucketInsert(row);
            }
        }

        int pivotCount = 0;
        int lowestBucket = 1;
        while (true)
        {
            while (lowestBucket <= maxActive && _bucketHead[lowestBucket] < 0)
            {
                lowestBucket++;
            }

            if (lowestBucket > maxActive)
            {
                break;
            }

            int row = _bucketHead[lowestBucket];
            BucketRemove(row);

            // Among the active columns of this row, the pivot is the one that occurs in the fewest
            // rows, so the fewest rows need this row added to them. The rest become inactive.
            int pivotColumn = -1;
            int pivotColumnRows = int.MaxValue;
            for (int i = _rowStart[row]; i < _rowStart[row + 1]; i++)
            {
                int column = _rowColumns[i];
                if (column < w && _columnState[column] == Active)
                {
                    int rowsInColumn = _columnStart[column + 1] - _columnStart[column];
                    if (rowsInColumn < pivotColumnRows)
                    {
                        pivotColumnRows = rowsInColumn;
                        pivotColumn = column;
                    }
                }
            }

            for (int i = _rowStart[row]; i < _rowStart[row + 1]; i++)
            {
                int column = _rowColumns[i];
                if (column < w && column != pivotColumn && _columnState[column] == Active)
                {
                    if (inactiveCount == _wordsPerRow << 6 && !GrowInactiveBits(binaryRows))
                    {
                        return false;
                    }

                    int index = inactiveCount++;
                    _columnState[column] = Inactive;
                    _inactiveIndex[column] = index;
                    _inactiveColumns[index] = column;

                    // Every row with an entry in this column is still unchosen: a chosen row has no
                    // active entry left.
                    for (int j = _columnStart[column]; j < _columnStart[column + 1]; j++)
                    {
                        int other = _columnRows[j];
                        _inactiveBits[(other * _wordsPerRow) + (index >> 6)] |= 1UL << (index & 63);
                        if (other != row)
                        {
                            lowestBucket = Math.Min(lowestBucket, DecrementActiveCount(other));
                        }
                    }
                }
            }

            _columnState[pivotColumn] = Pivot;
            _pivotRowOfColumn[pivotColumn] = row;
            _chosen[row] = true;
            _pivotRows[pivotCount] = row;
            _pivotColumns[pivotCount] = pivotColumn;
            pivotCount++;

            ReadOnlySpan<ulong> rowBits = new ReadOnlySpan<ulong>(_inactiveBits, row * _wordsPerRow, _wordsPerRow);
            ReadOnlySpan<byte> rowSymbol = working[row];
            for (int j = _columnStart[pivotColumn]; j < _columnStart[pivotColumn + 1]; j++)
            {
                int other = _columnRows[j];
                if (other == row)
                {
                    continue;
                }

                Span<ulong> otherBits = new Span<ulong>(_inactiveBits, other * _wordsPerRow, _wordsPerRow);
                for (int k = 0; k < rowBits.Length; k++)
                {
                    otherBits[k] ^= rowBits[k];
                }

                Gf256.Xor(working[other], rowSymbol);
                lowestBucket = Math.Min(lowestBucket, DecrementActiveCount(other));
            }
        }

        // An LT column that is still active occurs in no unchosen binary row. Only the HDPC rows can
        // determine it, so it joins the dense system.
        for (int column = 0; column < w; column++)
        {
            if (_columnState[column] == Active)
            {
                if (inactiveCount == _wordsPerRow << 6 && !GrowInactiveBits(binaryRows))
                {
                    return false;
                }

                int index = inactiveCount++;
                _columnState[column] = Inactive;
                _inactiveIndex[column] = index;
                _inactiveColumns[index] = column;
            }
        }

        LastInactiveColumnCount = inactiveCount;

        // ---- Phase 2: dense system in the inactive columns ----

        int u = inactiveCount;
        int remainingRows = binaryRows - pivotCount;
        int denseRows = remainingRows + h;
        if (denseRows < u || (long)denseRows * u > Array.MaxLength)
        {
            // Too few rows to determine the inactive columns, or a dense system too large to hold.
            // The second cannot happen with symbols an encoder would send in practice; it is a
            // limit on what a hostile choice of symbols can make the solver do.
            return false;
        }

        EnsureLength(ref _dense, denseRows * u);
        Array.Clear(_dense, 0, denseRows * u);
        EnsureLength(ref _denseSymbol, denseRows);
        EnsureLength(ref _denseIsHdpc, denseRows);

        int denseRow = 0;
        for (int row = 0; row < binaryRows; row++)
        {
            if (_chosen[row])
            {
                continue;
            }

            ExpandBits(new ReadOnlySpan<ulong>(_inactiveBits, row * _wordsPerRow, _wordsPerRow), new Span<byte>(_dense, denseRow * u, u), toggle: false);
            _denseSymbol[denseRow] = row;
            _denseIsHdpc[denseRow] = false;
            denseRow++;
        }

        for (int i = 0; i < h; i++)
        {
            _denseSymbol[remainingRows + i] = binaryRows + i;
            _denseIsHdpc[remainingRows + i] = true;
        }

        ReduceHdpcRows(in parameters, working, binaryRows, new Span<byte>(_dense, remainingRows * u, h * u), u);

        if (!SolveDense(working, denseRows, u))
        {
            return false;
        }

        for (int index = 0; index < u; index++)
        {
            working[_denseSymbol[index]].CopyTo(intermediate[_inactiveColumns[index]]);
        }

        // ---- Phase 3: pivot columns, from the original rows in the order they were chosen ----

        for (int i = 0; i < pivotCount; i++)
        {
            int row = _pivotRows[i];
            int pivotColumn = _pivotColumns[i];
            Span<byte> destination = intermediate[pivotColumn];

            ReadOnlySpan<byte> value = row >= s ? symbols.GetSymbol(row - s) : default;
            if (value.IsEmpty)
            {
                destination.Clear();
            }
            else
            {
                value.CopyTo(destination);
            }

            for (int j = _rowStart[row]; j < _rowStart[row + 1]; j++)
            {
                int column = _rowColumns[j];
                if (column != pivotColumn)
                {
                    Gf256.Xor(destination, intermediate[column]);
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Builds the sparse binary rows: the S LDPC rows of section 5.3.3.3 followed by one row per
    /// encoding symbol.
    /// </summary>
    private void BuildRows(in BlockParameters parameters, ReadOnlySpan<int> internalSymbolIds)
    {
        int s = parameters.S;
        int b = parameters.B;
        int w = parameters.W;
        int p = parameters.P;
        int binaryRows = s + internalSymbolIds.Length;

        EnsureLength(ref _rowStart, binaryRows + 1);
        Array.Clear(_rowStart, 0, s + 1);

        // LDPC rows. Column i < B has an entry in rows b, b+a and b+2a (mod S), with a = 1 +
        // floor(i/S) and b = i mod S. When a is a multiple of S the three coincide and add up to a
        // single entry. Row r also has column B+r, and the PI columns W + (r mod P) and
        // W + ((r+1) mod P).
        bool twoPiColumns = p > 1;
        for (int i = 0; i < b; i++)
        {
            int step = (1 + (i / s)) % s;
            int row = i % s;
            _rowStart[row + 1]++;
            if (step != 0)
            {
                _rowStart[((row + step) % s) + 1]++;
                _rowStart[((row + step + step) % s) + 1]++;
            }
        }

        for (int row = 0; row < s; row++)
        {
            _rowStart[row + 1] += 1 + (twoPiColumns ? 2 : 0);
        }

        for (int row = 0; row < s; row++)
        {
            _rowStart[row + 1] += _rowStart[row];
        }

        int ldpcEntries = _rowStart[s];
        EnsureLength(ref _rowColumns, checked(ldpcEntries + (internalSymbolIds.Length * Generators.MaxEncodingRowWeight)));

        // Fill positions, one cursor per LDPC row. _next is free at this point and is reused.
        EnsureLength(ref _next, Math.Max(binaryRows, s));
        for (int row = 0; row < s; row++)
        {
            _next[row] = _rowStart[row];
        }

        for (int i = 0; i < b; i++)
        {
            int step = (1 + (i / s)) % s;
            int row = i % s;
            _rowColumns[_next[row]++] = i;
            if (step != 0)
            {
                int second = (row + step) % s;
                int third = (second + step) % s;
                _rowColumns[_next[second]++] = i;
                _rowColumns[_next[third]++] = i;
            }
        }

        for (int row = 0; row < s; row++)
        {
            _rowColumns[_next[row]++] = b + row;
            if (twoPiColumns)
            {
                _rowColumns[_next[row]++] = w + (row % p);
                _rowColumns[_next[row]++] = w + ((row + 1) % p);
            }
        }

        int position = ldpcEntries;
        for (int e = 0; e < internalSymbolIds.Length; e++)
        {
            position += Generators.WriteEncodingRow(in parameters, (uint)internalSymbolIds[e], new Span<int>(_rowColumns, position, Generators.MaxEncodingRowWeight));
            _rowStart[s + e + 1] = position;
        }
    }

    /// <summary>Lists, for every LT column, the rows that have an entry in it.</summary>
    private void BuildColumns(int binaryRows, int w)
    {
        EnsureLength(ref _columnStart, w + 1);
        Array.Clear(_columnStart, 0, w + 1);

        int entries = _rowStart[binaryRows];
        for (int i = 0; i < entries; i++)
        {
            int column = _rowColumns[i];
            if (column < w)
            {
                _columnStart[column + 1]++;
            }
        }

        for (int column = 0; column < w; column++)
        {
            _columnStart[column + 1] += _columnStart[column];
        }

        EnsureLength(ref _columnRows, _columnStart[w]);
        EnsureLength(ref _pivotRowOfColumn, w + 1);
        Span<int> cursor = new Span<int>(_pivotRowOfColumn, 0, w); // free until phase 1 starts
        new ReadOnlySpan<int>(_columnStart, 0, w).CopyTo(cursor);

        for (int row = 0; row < binaryRows; row++)
        {
            for (int i = _rowStart[row]; i < _rowStart[row + 1]; i++)
            {
                int column = _rowColumns[i];
                if (column < w)
                {
                    _columnRows[cursor[column]++] = row;
                }
            }
        }
    }

    /// <summary>
    /// Computes the HDPC rows with the pivot columns substituted out: their coefficients in the
    /// inactive columns, and their right-hand sides.
    /// </summary>
    /// <remarks>
    /// The HDPC rows are MT * GAMMA (section 5.3.3.3), so the product of the HDPC matrix with a
    /// vector v of per-column values is the sum over columns k of MT[k] * w[k], where
    /// w[k] = alpha * w[k-1] + v[k]. MT has two entries of 1 in each column but the last, whose
    /// entries are the powers of alpha. Here v[k] is, for a pivot column, the row that chose it
    /// (its bits in the inactive columns, and its right-hand side); for an inactive column, the
    /// unit vector of that column.
    /// </remarks>
    private void ReduceHdpcRows(in BlockParameters parameters, SymbolBuffer working, int binaryRows, Span<byte> hdpcRows, int u)
    {
        int h = parameters.H;
        int columns = parameters.KPrime + parameters.S;
        int symbolSize = working.SymbolSize;

        EnsureLength(ref _hdpcAccumulator, u + symbolSize);
        Span<byte> coefficients = new Span<byte>(_hdpcAccumulator, 0, u);
        Span<byte> symbol = new Span<byte>(_hdpcAccumulator, u, symbolSize);
        coefficients.Clear();
        symbol.Clear();

        for (int k = 0; k < columns; k++)
        {
            Gf256.Mul(coefficients, 2);
            Gf256.Mul(symbol, 2);

            if (_columnState[k] == Pivot)
            {
                int row = _pivotRowOfColumn[k];
                ExpandBits(new ReadOnlySpan<ulong>(_inactiveBits, row * _wordsPerRow, _wordsPerRow), coefficients, toggle: true);
                Gf256.Xor(symbol, working[row]);
            }
            else
            {
                coefficients[_inactiveIndex[k]] ^= 1;
            }

            if (k < columns - 1)
            {
                int first = (int)Generators.Rand((uint)(k + 1), 6, (uint)h);
                int second = (first + (int)Generators.Rand((uint)(k + 1), 7, (uint)(h - 1)) + 1) % h;

                Gf256.Xor(hdpcRows.Slice(first * u, u), coefficients);
                Gf256.Xor(hdpcRows.Slice(second * u, u), coefficients);
                Gf256.Xor(working[binaryRows + first], symbol);
                Gf256.Xor(working[binaryRows + second], symbol);
            }
            else
            {
                for (int i = 0; i < h; i++)
                {
                    byte power = Rfc6330Tables.OctExp[i];
                    Gf256.MulAdd(hdpcRows.Slice(i * u, u), coefficients, power);
                    Gf256.MulAdd(working[binaryRows + i], symbol, power);
                }
            }
        }

        // The identity block: HDPC row i has a 1 in column K' + S + i, which is a PI column.
        for (int i = 0; i < h; i++)
        {
            hdpcRows[(i * u) + _inactiveIndex[columns + i]] ^= 1;
        }
    }

    /// <summary>
    /// Gaussian elimination over GF(256) on the dense system. On success, the value of inactive
    /// column t is the working symbol of dense row t.
    /// </summary>
    private bool SolveDense(SymbolBuffer working, int rows, int u)
    {
        for (int t = 0; t < u; t++)
        {
            // Prefer a binary row as pivot: it keeps the other binary rows binary.
            int pivotRow = -1;
            for (int row = t; row < rows; row++)
            {
                if (_dense[(row * u) + t] != 0)
                {
                    if (!_denseIsHdpc[row])
                    {
                        pivotRow = row;
                        break;
                    }

                    if (pivotRow < 0)
                    {
                        pivotRow = row;
                    }
                }
            }

            if (pivotRow < 0)
            {
                return false;
            }

            if (pivotRow != t)
            {
                Span<byte> a = new Span<byte>(_dense, (t * u) + t, u - t);
                Span<byte> b = new Span<byte>(_dense, (pivotRow * u) + t, u - t);
                Gf256.Xor(a, b);
                Gf256.Xor(b, a);
                Gf256.Xor(a, b);
                (_denseSymbol[t], _denseSymbol[pivotRow]) = (_denseSymbol[pivotRow], _denseSymbol[t]);
                (_denseIsHdpc[t], _denseIsHdpc[pivotRow]) = (_denseIsHdpc[pivotRow], _denseIsHdpc[t]);
            }

            Span<byte> pivotCoefficients = new Span<byte>(_dense, (t * u) + t, u - t);
            Span<byte> pivotSymbol = working[_denseSymbol[t]];
            byte pivotValue = pivotCoefficients[0];
            if (pivotValue != 1)
            {
                byte inverse = Gf256.Divide(1, pivotValue);
                Gf256.Mul(pivotCoefficients, inverse);
                Gf256.Mul(pivotSymbol, inverse);
            }

            for (int row = t + 1; row < rows; row++)
            {
                byte factor = _dense[(row * u) + t];
                if (factor != 0)
                {
                    Gf256.MulAdd(new Span<byte>(_dense, (row * u) + t, u - t), pivotCoefficients, factor);
                    Gf256.MulAdd(working[_denseSymbol[row]], pivotSymbol, factor);
                }
            }
        }

        for (int t = u - 1; t > 0; t--)
        {
            ReadOnlySpan<byte> solved = working[_denseSymbol[t]];
            for (int row = 0; row < t; row++)
            {
                byte factor = _dense[(row * u) + t];
                if (factor != 0)
                {
                    Gf256.MulAdd(working[_denseSymbol[row]], solved, factor);
                }
            }
        }

        return true;
    }

    /// <summary>Writes, or adds, a row of bits to a row of octets that are 0 or 1.</summary>
    private static void ExpandBits(ReadOnlySpan<ulong> bits, Span<byte> destination, bool toggle)
    {
        for (int word = 0; word < bits.Length; word++)
        {
            ulong value = bits[word];
            while (value != 0)
            {
                int index = (word << 6) + BitOperations.TrailingZeroCount(value);
                value &= value - 1;
                if (toggle)
                {
                    destination[index] ^= 1;
                }
                else
                {
                    destination[index] = 1;
                }
            }
        }
    }

    private bool GrowInactiveBits(int binaryRows)
    {
        int newWords = _wordsPerRow * 2;
        if ((long)binaryRows * newWords > Array.MaxLength)
        {
            return false;
        }

        var grown = new ulong[binaryRows * newWords];
        for (int row = 0; row < binaryRows; row++)
        {
            Array.Copy(_inactiveBits, row * _wordsPerRow, grown, row * newWords, _wordsPerRow);
        }

        _inactiveBits = grown;
        _wordsPerRow = newWords;
        return true;
    }

    private void BucketInsert(int row)
    {
        int count = _activeCount[row];
        int head = _bucketHead[count];
        _next[row] = head;
        _previous[row] = -1;
        if (head >= 0)
        {
            _previous[head] = row;
        }

        _bucketHead[count] = row;
    }

    private void BucketRemove(int row)
    {
        int next = _next[row];
        int previous = _previous[row];
        if (previous >= 0)
        {
            _next[previous] = next;
        }
        else
        {
            _bucketHead[_activeCount[row]] = next;
        }

        if (next >= 0)
        {
            _previous[next] = previous;
        }
    }

    /// <summary>Moves a row down one bucket and returns the bucket to resume the search from.</summary>
    private int DecrementActiveCount(int row)
    {
        BucketRemove(row);
        int count = --_activeCount[row];
        if (count > 0)
        {
            BucketInsert(row);
            return count;
        }

        return int.MaxValue;
    }

    private static void EnsureLength<T>(ref T[] array, int length)
    {
        if (array.Length < length)
        {
            array = new T[length];
        }
    }
}
