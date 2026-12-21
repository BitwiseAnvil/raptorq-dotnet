namespace RaptorQ;

/// <summary>
/// The parameters of one source block with K source symbols, as defined in RFC 6330 sections
/// 5.1.2, 5.3.3.3 and Table 2 of section 5.6.
/// </summary>
internal readonly struct BlockParameters
{
    /// <summary>K'_max, the largest number of source symbols in a source block.</summary>
    public const int MaxSourceSymbols = 56403;

    /// <summary>K, the number of source symbols in the source block.</summary>
    public readonly int K;

    /// <summary>K', the number of source symbols in the extended source block.</summary>
    public readonly int KPrime;

    /// <summary>J(K'), the systematic index.</summary>
    public readonly int J;

    /// <summary>S, the number of LDPC symbols.</summary>
    public readonly int S;

    /// <summary>H, the number of HDPC symbols.</summary>
    public readonly int H;

    /// <summary>W, the number of LT symbols.</summary>
    public readonly int W;

    /// <summary>L = K' + S + H, the number of intermediate symbols.</summary>
    public readonly int L;

    /// <summary>P = L - W, the number of PI symbols.</summary>
    public readonly int P;

    /// <summary>P1, the smallest prime greater than or equal to P.</summary>
    public readonly int P1;

    /// <summary>B = W - S, the number of LT symbols that are not LDPC symbols.</summary>
    public readonly int B;

    public BlockParameters(int sourceSymbols)
    {
        if (sourceSymbols < 1 || sourceSymbols > MaxSourceSymbols)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceSymbols), sourceSymbols, "A source block has between 1 and 56403 source symbols.");
        }

        int index = IndexOfExtendedSymbolCount(sourceSymbols);

        K = sourceSymbols;
        KPrime = Rfc6330Tables.SupportedK[index];
        J = Rfc6330Tables.J[index];
        S = Rfc6330Tables.S[index];
        H = Rfc6330Tables.H[index];
        W = Rfc6330Tables.W[index];

        L = KPrime + S + H;
        P = L - W;
        P1 = NextPrimeGreaterOrEqual(P);
        B = W - S;
    }

    /// <summary>
    /// Maps an Encoding Symbol ID to the Internal Symbol ID used by the generators. Source symbols
    /// keep their identifier; repair symbols follow the K' - K padding symbols.
    /// </summary>
    public int ToInternalSymbolId(int encodingSymbolId)
    {
        return encodingSymbolId < K ? encodingSymbolId : encodingSymbolId + (KPrime - K);
    }

    /// <summary>The largest K' in Table 2 that is less than or equal to <paramref name="limit"/>, or 0 if there is none.</summary>
    public static int LargestExtendedSymbolCountAtMost(long limit)
    {
        ReadOnlySpan<int> table = Rfc6330Tables.SupportedK;
        int low = 0;
        int high = table.Length - 1;
        int result = 0;

        while (low <= high)
        {
            int mid = (low + high) >> 1;
            if (table[mid] <= limit)
            {
                result = table[mid];
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return result;
    }

    /// <summary>The index in Table 2 of the smallest K' that is greater than or equal to K.</summary>
    private static int IndexOfExtendedSymbolCount(int sourceSymbols)
    {
        ReadOnlySpan<int> table = Rfc6330Tables.SupportedK;
        int low = 0;
        int high = table.Length - 1;

        while (low < high)
        {
            int mid = (low + high) >> 1;
            if (table[mid] >= sourceSymbols)
            {
                high = mid;
            }
            else
            {
                low = mid + 1;
            }
        }

        return low;
    }

    private static int NextPrimeGreaterOrEqual(int value)
    {
        if (value <= 2)
        {
            return 2;
        }

        int candidate = (value & 1) == 0 ? value + 1 : value;
        while (!IsPrime(candidate))
        {
            candidate += 2;
        }

        return candidate;
    }

    private static bool IsPrime(int value)
    {
        if (value < 2)
        {
            return false;
        }

        if ((value & 1) == 0)
        {
            return value == 2;
        }

        for (int divisor = 3; (long)divisor * divisor <= value; divisor += 2)
        {
            if (value % divisor == 0)
            {
                return false;
            }
        }

        return true;
    }
}
