namespace RaptorQ.Tests;

/// <summary>Octet and symbol arithmetic, RFC 6330 section 5.7.</summary>
public sealed class Gf256Tests
{
    /// <summary>
    /// Multiplication written out from the definition in section 5.7.2: polynomials over GF(2)
    /// modulo x^8 + x^4 + x^3 + x^2 + 1.
    /// </summary>
    private static byte ReferenceMultiply(byte a, byte b)
    {
        int product = 0;
        int shifted = a;
        for (int bit = 0; bit < 8; bit++)
        {
            if ((b & (1 << bit)) != 0)
            {
                product ^= shifted;
            }

            shifted <<= 1;
            if ((shifted & 0x100) != 0)
            {
                shifted ^= 0x11D;
            }
        }

        return (byte)product;
    }

    [Fact]
    public void MultiplyMatchesTheFieldDefinition()
    {
        for (int a = 0; a < 256; a++)
        {
            for (int b = 0; b < 256; b++)
            {
                Assert.Equal(ReferenceMultiply((byte)a, (byte)b), Gf256.Multiply((byte)a, (byte)b));
            }
        }
    }

    [Fact]
    public void DivideInvertsMultiply()
    {
        for (int a = 0; a < 256; a++)
        {
            for (int b = 1; b < 256; b++)
            {
                byte quotient = Gf256.Divide((byte)a, (byte)b);
                Assert.Equal((byte)a, Gf256.Multiply(quotient, (byte)b));
            }
        }

        Assert.Throws<DivideByZeroException>(() => Gf256.Divide(1, 0));
    }

    [Fact]
    public void OctExpHoldsThePowersOfAlpha()
    {
        byte power = 1;
        for (int i = 0; i < 510; i++)
        {
            Assert.Equal(power, Rfc6330Tables.OctExp[i]);
            power = ReferenceMultiply(power, 2);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SymbolOperationsMatchOctetByOctet(bool simd)
    {
        bool before = Gf256.SimdEnabled;
        try
        {
            Gf256.SetSimdEnabled(simd);
            Gf256.EnsureTables();
            var random = new Random(7);

            // Lengths around every vector width, so each loop and each tail is exercised.
            foreach (int length in new[] { 0, 1, 2, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 128, 129, 255, 256, 1000, 1281 })
            {
                foreach (byte factor in new byte[] { 0, 1, 2, 3, 0x1D, 0x80, 0xFF, (byte)random.Next(256) })
                {
                    byte[] source = TestData.Random(length, length + factor);
                    byte[] target = TestData.Random(length, length * 31 + factor);

                    byte[] expectedXor = new byte[length];
                    byte[] expectedMulAdd = new byte[length];
                    byte[] expectedMul = new byte[length];
                    for (int i = 0; i < length; i++)
                    {
                        expectedXor[i] = (byte)(target[i] ^ source[i]);
                        expectedMulAdd[i] = (byte)(target[i] ^ ReferenceMultiply(source[i], factor));
                        expectedMul[i] = ReferenceMultiply(target[i], factor);
                    }

                    byte[] actual = (byte[])target.Clone();
                    Gf256.Xor(actual, source);
                    Assert.Equal(expectedXor, actual);

                    actual = (byte[])target.Clone();
                    Gf256.MulAdd(actual, source, factor);
                    Assert.Equal(expectedMulAdd, actual);

                    actual = (byte[])target.Clone();
                    Gf256.Mul(actual, factor);
                    Assert.Equal(expectedMul, actual);
                }
            }
        }
        finally
        {
            Gf256.SetSimdEnabled(before);
        }
    }

    [Fact]
    public void SymbolOperationsRejectDifferentLengths()
    {
        Assert.Throws<ArgumentException>(() => Gf256.Xor(new byte[4], new byte[5]));
        Assert.Throws<ArgumentException>(() => Gf256.MulAdd(new byte[4], new byte[5], 3));
    }
}
