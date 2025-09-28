namespace RaptorQ.Tests;

public sealed class ConformanceUnitTests
{
    private const uint DegreeModulus = 1u << 20;
    private const int GaloisFieldOrder = RaptorQ_Version1.GaloisField256GeneratorOrder;

    [Theory]
    [InlineData(0u, 32, 1)]
    [InlineData(5243u, 32, 2)]
    [InlineData((DegreeModulus - 1), 64, 30)]
    public void DegreeDistributionSample_MatchesReference(uint value, int symbolCount, int expectedDegree)
    {
        int actual = RaptorQ_Version1.DegreeDistributionSample(value, symbolCount);
        int reference = ReferenceDegreeSample(value, symbolCount);

        Assert.Equal(expectedDegree, reference);
        Assert.Equal(reference, actual);
    }

    [Fact]
    public void DegreeDistributionSample_ClampsToMaximumDegree()
    {
        uint value = DegreeModulus - 1;
        int symbolCount = 3; // maximum degree becomes 1

        int actual = RaptorQ_Version1.DegreeDistributionSample(value, symbolCount);
        Assert.Equal(1, actual);
    }

    [Fact]
    public void TranslateEncodingSymbolId_FollowsSpecification()
    {
        var parameters = new RaptorQ_Version1.RaptorQParameterSet(10);
        int delta = parameters.KPrime - parameters.K;

        Assert.Equal(0, RaptorQ_Version1.TranslateEncodingSymbolId(in parameters, 0));
        Assert.Equal(parameters.K - 1, RaptorQ_Version1.TranslateEncodingSymbolId(in parameters, parameters.K - 1));

        int repairId = parameters.K + 3;
        int translated = RaptorQ_Version1.TranslateEncodingSymbolId(in parameters, repairId);
        Assert.Equal(repairId + delta, translated);

        Assert.Throws<ArgumentOutOfRangeException>(() => RaptorQ_Version1.TranslateEncodingSymbolId(in parameters, -1));
    }

    [Fact]
    public void TupleGeneratorCreate_MatchesReference()
    {
        var parameters = new RaptorQ_Version1.RaptorQParameterSet(10);

        for (uint esi = 0; esi < 16; esi++)
        {
            var tuple = RaptorQ_Version1.TupleGeneratorCreate(in parameters, esi);
            var reference = ReferenceTuple(in parameters, esi);

            Assert.Equal(reference.Degree, tuple.Degree);
            Assert.Equal(reference.A, tuple.A);
            Assert.Equal(reference.B, tuple.B);
            Assert.Equal(reference.ExtendedDegree, tuple.ExtendedDegree);
            Assert.Equal(reference.ExtendedA, tuple.ExtendedA);
            Assert.Equal(reference.ExtendedB, tuple.ExtendedB);
        }
    }

    [Fact]
    public void PopulateLdpcRows_MatchesReference()
    {
        var parameters = new RaptorQ_Version1.RaptorQParameterSet(10);
        int entries = parameters.L * parameters.L;

        var actual = new byte[entries];
        RaptorQ_Version1.PopulateLdpcRows(actual, in parameters);

        var expected = BuildLdpcReference(parameters);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void PopulateHdpcRows_MatchesReference()
    {
        var parameters = new RaptorQ_Version1.RaptorQParameterSet(10);
        int entries = parameters.L * parameters.L;

        var actual = new byte[entries];
        RaptorQ_Version1.PopulateHdpcRows(actual, in parameters);

        var expected = BuildHdpcReference(parameters);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void PopulateHdpcRows_VectorMatchesScalar()
    {
        var parameters = new RaptorQ_Version1.RaptorQParameterSet(10);
        int entries = parameters.L * parameters.L;

        var scalar = new byte[entries];
        var vector = new byte[entries];
        bool original = RaptorQ_Version1.IsSimdEnabled;

        try
        {
            RaptorQ_Version1.SetSimdEnabled(false);
            RaptorQ_Version1.PopulateHdpcRows(scalar, in parameters);

            RaptorQ_Version1.SetSimdEnabled(true);
            RaptorQ_Version1.PopulateHdpcRows(vector, in parameters);
        }
        finally
        {
            RaptorQ_Version1.SetSimdEnabled(original);
        }

        Assert.Equal(scalar, vector);
    }

    private static int ReferenceDegreeSample(uint value, int symbolCount)
    {
        if (symbolCount < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolCount));
        }

        uint boundedValue = value % DegreeModulus;
        ReadOnlySpan<int> cumulative = Rfc6330Tables.DegreeCumulative;

        int degree = 1;
        while (degree < cumulative.Length && boundedValue >= (uint)cumulative[degree])
        {
            degree++;
        }

        if (degree >= cumulative.Length)
        {
            degree = cumulative.Length - 1;
        }

        int maximumDegree = Math.Max(1, symbolCount - 2);
        if (degree > maximumDegree)
        {
            degree = maximumDegree;
        }

        return degree;
    }

    private static (int Degree, int A, int B, int ExtendedDegree, int ExtendedA, int ExtendedB) ReferenceTuple(in RaptorQ_Version1.RaptorQParameterSet parameters, uint encodingSymbolId)
    {
        int jValue = parameters.J;
        int aBase = 53591 + (jValue * 997);
        if ((aBase & 1) == 0)
        {
            aBase += 1;
        }

        int bBase = 10267 * (jValue + 1);
        uint yValue = (uint)(bBase + encodingSymbolId * aBase);

        uint vValue = ReferenceRandom(yValue, 0, DegreeModulus);
        int degree = ReferenceDegreeSample(vValue, parameters.W);

        int aValue = 1 + (int)ReferenceRandom(yValue, 1, (uint)(parameters.W - 1));
        int bValue = (int)ReferenceRandom(yValue, 2, (uint)parameters.W);

        int extendedDegree = degree < 4 ? 2 + (int)ReferenceRandom(encodingSymbolId, 3, 2) : 2;
        int extendedA = 1 + (int)ReferenceRandom(encodingSymbolId, 4, (uint)(parameters.P1 - 1));
        int extendedB = (int)ReferenceRandom(encodingSymbolId, 5, (uint)parameters.P1);

        return (degree, aValue, bValue, extendedDegree, extendedA, extendedB);
    }

    private static byte[] BuildLdpcReference(RaptorQ_Version1.RaptorQParameterSet parameters)
    {
        int totalSymbols = parameters.L;
        var matrix = new byte[totalSymbols * totalSymbols];

        int s = parameters.S;
        if (s == 0)
        {
            return matrix;
        }

        int rowStride = totalSymbols;
        int identityColumnBase = parameters.B;
        for (int row = 0; row < s; row++)
        {
            Toggle(matrix, rowStride, row, identityColumnBase + row);
        }

        int nonLdpcColumnCount = parameters.B;
        for (int column = 0; column < nonLdpcColumnCount; column++)
        {
            int step = 1 + (column / s);
            int rowIndex = column % s;
            Toggle(matrix, rowStride, rowIndex, column);

            rowIndex = (rowIndex + step) % s;
            Toggle(matrix, rowStride, rowIndex, column);

            rowIndex = (rowIndex + step) % s;
            Toggle(matrix, rowStride, rowIndex, column);
        }

        int p = parameters.P;
        if (p == 0)
        {
            return matrix;
        }

        int w = parameters.W;
        for (int row = 0; row < s; row++)
        {
            int columnA = w + (row % p);
            int columnB = w + ((row + 1) % p);
            Toggle(matrix, rowStride, row, columnA);
            Toggle(matrix, rowStride, row, columnB);
        }

        return matrix;
    }

    private static byte[] BuildHdpcReference(RaptorQ_Version1.RaptorQParameterSet parameters)
    {
        int totalSymbols = parameters.L;
        var matrix = new byte[totalSymbols * totalSymbols];

        int h = parameters.H;
        if (h == 0)
        {
            return matrix;
        }

        int rowStride = totalSymbols;
        int rowBase = parameters.S;
        int identityColumnStart = totalSymbols - h;
        int columnCount = parameters.KPrime + parameters.S;
        int lastColumnIndex = columnCount - 1;

        var accumulator = new byte[h];
        var mtColumn = new byte[h];

        FillMtColumnReference(parameters, lastColumnIndex, mtColumn);
        Array.Copy(mtColumn, accumulator, h);
        WriteHdpcColumn(matrix, rowStride, rowBase, lastColumnIndex, accumulator);

        for (int column = lastColumnIndex - 1; column >= 0; column--)
        {
            MultiplyColumnByAlphaReference(accumulator);
            FillMtColumnReference(parameters, column, mtColumn);
            AddColumnReference(accumulator, mtColumn);
            WriteHdpcColumn(matrix, rowStride, rowBase, column, accumulator);
        }

        for (int row = 0; row < h; row++)
        {
            int absoluteRow = rowBase + row;
            int identityColumn = identityColumnStart + row;
            matrix[(absoluteRow * rowStride) + identityColumn] = 1;
        }

        return matrix;
    }

    private static void FillMtColumnReference(in RaptorQ_Version1.RaptorQParameterSet parameters, int columnIndex, byte[] destination)
    {
        Array.Clear(destination);

        int h = parameters.H;
        if (h == 0)
        {
            return;
        }

        int columnCount = parameters.KPrime + parameters.S;
        if (columnIndex == columnCount - 1)
        {
            byte value = 1;
            for (int row = 0; row < h; row++)
            {
                destination[row] = value;
                value = ReferenceGaloisMultiply(value, RaptorQ_Version1.IntermediateBuilderAlphaOctet);
            }

            return;
        }

        int rowA = (int)ReferenceRandom((uint)(columnIndex + 1), 6, (uint)h);
        destination[rowA] ^= 1;

        if (h > 1)
        {
            uint modulus = (uint)(h - 1);
            uint offset = ReferenceRandom((uint)(columnIndex + 1), 7, modulus);
            int rowB = (rowA + (int)offset + 1) % h;
            destination[rowB] ^= 1;
        }
    }

    private static void MultiplyColumnByAlphaReference(byte[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = ReferenceGaloisMultiply(values[i], RaptorQ_Version1.IntermediateBuilderAlphaOctet);
        }
    }

    private static void AddColumnReference(byte[] destination, byte[] source)
    {
        for (int i = 0; i < destination.Length; i++)
        {
            destination[i] ^= source[i];
        }
    }

    private static void WriteHdpcColumn(byte[] matrix, int rowStride, int rowBase, int columnIndex, byte[] values)
    {
        for (int row = 0; row < values.Length; row++)
        {
            int absoluteRow = rowBase + row;
            matrix[(absoluteRow * rowStride) + columnIndex] = values[row];
        }
    }

    private static void Toggle(byte[] matrix, int rowStride, int rowIndex, int columnIndex)
    {
        int offset = (rowIndex * rowStride) + columnIndex;
        matrix[offset] ^= 1;
    }

    private static uint ReferenceRandom(uint seed, int index, uint modulus)
    {
        if (index < 0 || index > 255)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        if (modulus == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(modulus));
        }

        uint offset = (uint)index & 0xFFu;
        byte x0 = (byte)((seed + offset) & 0xFFu);
        byte x1 = (byte)(((seed >> 8) + offset) & 0xFFu);
        byte x2 = (byte)(((seed >> 16) + offset) & 0xFFu);
        byte x3 = (byte)(((seed >> 24) + offset) & 0xFFu);

        uint mixed = Rfc6330Tables.V0[x0] ^ Rfc6330Tables.V1[x1] ^ Rfc6330Tables.V2[x2] ^ Rfc6330Tables.V3[x3];
        return mixed % modulus;
    }

    private static byte ReferenceGaloisMultiply(byte left, byte right)
    {
        if ((left | right) == 0)
        {
            return 0;
        }

        int logSum = Rfc6330Tables.OctLog[left] + Rfc6330Tables.OctLog[right];
        if (logSum >= GaloisFieldOrder)
        {
            logSum -= GaloisFieldOrder;
        }

        return Rfc6330Tables.OctExp[logSum];
    }
}

