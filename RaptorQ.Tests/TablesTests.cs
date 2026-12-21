using System.Security.Cryptography;
using System.Text;

namespace RaptorQ.Tests;

/// <summary>
/// The constant tables must be exactly those of RFC 6330. The fingerprints below were computed from
/// tables that had been compared, entry by entry, with the text of the RFC: Table 2 of section 5.6,
/// the degree table of section 5.3.5.2, V0 to V3 of section 5.5, and OCT_EXP and OCT_LOG of
/// section 5.7.
/// </summary>
public sealed class TablesTests
{
    [Theory]
    [InlineData("SupportedK", 477, "91be16f5af6c040158a4b2813df5471af695134c93feab4a42dadada742716fe")]
    [InlineData("J", 477, "c71111505415fc122b39e88b10c1b3536e6b9df3cb1812a5ed3d2e8f70b4038f")]
    [InlineData("S", 477, "82e727380818bd3a56e3b22a255c291c46a0dab0b94092f27734ad668205017e")]
    [InlineData("H", 477, "062e2c5d485b26c7b9b501c5948a73ca0927af8a795275b16fc716e7e9e262e4")]
    [InlineData("W", 477, "f5c13d08a16c10136c05619b2c8af930a09625fdf130343c5c0db2e6f9f944e6")]
    [InlineData("DegreeCumulative", 31, "8bcbe4f1546b445afb9ad9fa6dc4c452e4ff286ebd65d02e93e8dd8cb64dc903")]
    [InlineData("V0", 256, "ada47f8bea82527b0cde414ec12638e758c7f9c7abc82b0f84ca5826c22d786d")]
    [InlineData("V1", 256, "4005a2ef5d43b59a413a35dd49058a6fdedc844b7ed54b22ff28b79cc4898c7f")]
    [InlineData("V2", 256, "fd4d003889df65d1d27c4a21293161857515af2c140f87820a8fcff3661c2ba4")]
    [InlineData("V3", 256, "0a093638f3dc84c84e45e33d4f2ea010776deba98da35176505b3e56c07e9466")]
    [InlineData("OctExp", 510, "f593c694491824ce54c14aa5adf58e420408bb20e95d4803447f418e4ac5d11c")]
    [InlineData("OctLog", 256, "6f0b5b933bffb34c344ea2389c1aa1f3ce51b61b42ab492898420936507b3244")]
    public void TableMatchesRfc(string name, int length, string sha256)
    {
        long[] values = name switch
        {
            "SupportedK" => Widen(Rfc6330Tables.SupportedK),
            "J" => Widen(Rfc6330Tables.J),
            "S" => Widen(Rfc6330Tables.S),
            "H" => Widen(Rfc6330Tables.H),
            "W" => Widen(Rfc6330Tables.W),
            "DegreeCumulative" => Widen(Rfc6330Tables.DegreeCumulative),
            "V0" => Widen(Rfc6330Tables.V0),
            "V1" => Widen(Rfc6330Tables.V1),
            "V2" => Widen(Rfc6330Tables.V2),
            "V3" => Widen(Rfc6330Tables.V3),
            "OctExp" => Widen(Rfc6330Tables.OctExp),
            "OctLog" => Widen(Rfc6330Tables.OctLog),
            _ => throw new ArgumentException(name),
        };

        Assert.Equal(length, values.Length);

        // The fingerprint is the SHA-256 of the values in decimal, separated by commas.
        string actual = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(string.Join(",", values))));
        Assert.Equal(sha256, actual);
    }

    [Fact]
    public void Table2CoversEverySourceBlockSize()
    {
        Assert.Equal(10, Rfc6330Tables.SupportedK[0]);
        Assert.Equal(56403, Rfc6330Tables.SupportedK[^1]);
        Assert.Equal(ObjectTransmissionInformation.MaxSourceSymbolsPerBlock, Rfc6330Tables.SupportedK[^1]);
    }

    [Theory]
    [InlineData(1, 10, 254, 7, 10, 17)]
    [InlineData(10, 10, 254, 7, 10, 17)]
    [InlineData(11, 12, 630, 7, 10, 19)]
    [InlineData(49979, 50511, 93, 821, 16, 50993)]
    [InlineData(56403, 56403, 471, 907, 16, 56951)]
    public void BlockParametersFollowTable2(int k, int kPrime, int j, int s, int h, int w)
    {
        var parameters = new BlockParameters(k);

        Assert.Equal(k, parameters.K);
        Assert.Equal(kPrime, parameters.KPrime);
        Assert.Equal(j, parameters.J);
        Assert.Equal(s, parameters.S);
        Assert.Equal(h, parameters.H);
        Assert.Equal(w, parameters.W);
        Assert.Equal(kPrime + s + h, parameters.L);
        Assert.Equal(parameters.L - w, parameters.P);
        Assert.Equal(w - s, parameters.B);
        Assert.True(parameters.P1 >= parameters.P);
    }

    [Fact]
    public void EveryRowOfTable2GivesConsistentParameters()
    {
        foreach (int kPrime in Rfc6330Tables.SupportedK)
        {
            var parameters = new BlockParameters(kPrime);

            Assert.Equal(kPrime, parameters.KPrime);
            Assert.True(IsPrime(parameters.S), $"S is prime for K'={kPrime}");
            Assert.True(IsPrime(parameters.W), $"W is prime for K'={kPrime}");
            Assert.True(IsPrime(parameters.P1), $"P1 is prime for K'={kPrime}");
            Assert.True(parameters.P >= parameters.H, $"P >= H for K'={kPrime}");
            Assert.True(parameters.B >= 1);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(56404)]
    public void BlockParametersRejectImpossibleSizes(int k)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BlockParameters(k));
    }

    private static long[] Widen(ReadOnlySpan<int> values)
    {
        long[] result = new long[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            result[i] = values[i];
        }

        return result;
    }

    private static long[] Widen(ReadOnlySpan<uint> values)
    {
        long[] result = new long[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            result[i] = values[i];
        }

        return result;
    }

    private static long[] Widen(ReadOnlySpan<byte> values)
    {
        long[] result = new long[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            result[i] = values[i];
        }

        return result;
    }

    private static bool IsPrime(int value)
    {
        if (value < 2)
        {
            return false;
        }

        for (int divisor = 2; (long)divisor * divisor <= value; divisor++)
        {
            if (value % divisor == 0)
            {
                return false;
            }
        }

        return true;
    }
}
