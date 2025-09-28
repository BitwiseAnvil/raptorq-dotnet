using System;
using Xunit;

namespace RaptorQ.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SimdTestsCollectionDefinition
{
    public const string Name = "SimdTests";
}

[Collection(SimdTestsCollectionDefinition.Name)]
public sealed class SimdTests
{
    [Fact]
    public void SetEnabled_RoundTrips()
    {
        using var guard = new SimdStateGuard();

        RaptorQ_Version1.SetSimdEnabled(false);
        Assert.False(RaptorQ_Version1.IsSimdEnabled);

        RaptorQ_Version1.SetSimdEnabled(true);
        Assert.True(RaptorQ_Version1.IsSimdEnabled);
    }

    [Fact]
    public void Xor_ThrowsOnMismatchedLengths()
    {
        using var guard = new SimdStateGuard();

        byte[] destination = new byte[3];
        byte[] source = new byte[2];

        Assert.Throws<ArgumentException>(() => RaptorQ_Version1.SymbolXor(destination, source));
    }

    [Fact]
    public void Xor_AllowsEmptySpans()
    {
        using var guard = new SimdStateGuard();

        RaptorQ_Version1.SymbolXor(Span<byte>.Empty, ReadOnlySpan<byte>.Empty);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Xor_ComputesExpected(bool enabled)
    {
        using var guard = SimdStateGuard.Override(enabled);

        byte[] destination = CreateSequentialBytes(120, 0x12);
        byte[] source = CreateSequentialBytes(120, 0xA5);
        byte[] expected = ComputeXor(destination, source);

        RaptorQ_Version1.SymbolXor(destination, source);

        Assert.Equal(expected, destination);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Copy_ReplacesDestination(bool enabled)
    {
        using var guard = SimdStateGuard.Override(enabled);

        byte[] destination = CreateSequentialBytes(120, 0x40);
        byte[] source = CreateSequentialBytes(120, 0x11);

        RaptorQ_Version1.SimdCopy(destination, source);

        Assert.Equal(source, destination);
    }

    [Fact]
    public void Copy_AllowsEmptySpan()
    {
        using var guard = new SimdStateGuard();

        RaptorQ_Version1.SimdCopy(Span<byte>.Empty, ReadOnlySpan<byte>.Empty);
    }

    [Fact]
    public void Copy_ThrowsOnMismatchedLengths()
    {
        using var guard = new SimdStateGuard();

        byte[] destination = new byte[8];
        byte[] source = new byte[5];

        Assert.Throws<ArgumentException>(() => RaptorQ_Version1.SimdCopy(destination, source));
    }

    [Fact]
    public void Clear_AllowsEmptySpan()
    {
        using var guard = new SimdStateGuard();

        RaptorQ_Version1.SimdClear(Span<byte>.Empty);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Clear_ZerosAllBytes(bool enabled)
    {
        using var guard = SimdStateGuard.Override(enabled);

        byte[] data = CreateSequentialBytes(120, 0x37);

        RaptorQ_Version1.SimdClear(data);

        Assert.All(data, value => Assert.Equal(0, value));
    }

    [Fact]
    public void MultiplyAdd_FactorZero_NoChange()
    {
        using var guard = new SimdStateGuard();

        byte[] destination = CreateSequentialBytes(23, 0x21);
        byte[] baseline = (byte[])destination.Clone();
        byte[] source = CreateSequentialBytes(23, 0xAB);

        RaptorQ_Version1.MultiplyAdd(destination, source, 0);

        Assert.Equal(baseline, destination);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MultiplyAdd_FactorOne_ActsAsXor(bool enabled)
    {
        using var guard = SimdStateGuard.Override(enabled);

        byte[] destination = CreateSequentialBytes(23, 0xD1);
        byte[] source = CreateSequentialBytes(23, 0x0F);
        byte[] expected = ComputeXor(destination, source);

        RaptorQ_Version1.MultiplyAdd(destination, source, 1);

        Assert.Equal(expected, destination);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MultiplyAdd_GeneralFactor_UsesGaloisArithmetic(bool enabled)
    {
        using var guard = SimdStateGuard.Override(enabled);

        byte[] destination = CreateSequentialBytes(23, 0x05);
        byte[] source = CreateSequentialBytes(23, 0xE1);
        byte factor = 37;
        byte[] expected = (byte[])destination.Clone();

        for (int i = 0; i < expected.Length; i++)
        {
            byte product = RaptorQ_Version1.GaloisField256Multiply(source[i], factor);
            expected[i] ^= product;
        }

        RaptorQ_Version1.MultiplyAdd(destination, source, factor);

        Assert.Equal(expected, destination);
    }

    [Fact]
    public void MultiplyAdd_ThrowsOnMismatchedLengths()
    {
        using var guard = new SimdStateGuard();

        byte[] destination = new byte[5];
        byte[] source = new byte[4];

        Assert.Throws<ArgumentException>(() => RaptorQ_Version1.MultiplyAdd(destination, source, 2));
    }

    [Fact]
    public void MultiplyInPlace_AllowsEmptySpan()
    {
        using var guard = new SimdStateGuard();

        RaptorQ_Version1.SymbolMultiply(Span<byte>.Empty, 3);
    }

    [Fact]
    public void MultiplyInPlace_FactorZero_Clears()
    {
        using var guard = new SimdStateGuard();

        byte[] data = CreateSequentialBytes(23, 0xAA);

        RaptorQ_Version1.SymbolMultiply(data, 0);

        Assert.All(data, value => Assert.Equal(0, value));
    }

    [Fact]
    public void MultiplyInPlace_FactorOne_NoChange()
    {
        using var guard = new SimdStateGuard();

        byte[] data = CreateSequentialBytes(23, 0x4C);
        byte[] baseline = (byte[])data.Clone();

        RaptorQ_Version1.SymbolMultiply(data, 1);

        Assert.Equal(baseline, data);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MultiplyInPlace_GeneralFactor_UsesGaloisArithmetic(bool enabled)
    {
        using var guard = SimdStateGuard.Override(enabled);

        byte[] data = CreateSequentialBytes(23, 0x7D);
        byte factor = 113;
        byte[] expected = new byte[data.Length];

        for (int i = 0; i < data.Length; i++)
        {
            expected[i] = RaptorQ_Version1.GaloisField256Multiply(data[i], factor);
        }

        RaptorQ_Version1.SymbolMultiply(data, factor);

        Assert.Equal(expected, data);
    }

    [Fact]
    public void MultiplyInPlace_VectorMatchesScalar_SpecificValues()
    {
        using var guard = new SimdStateGuard();
        byte[] values = new byte[] { 0x02, 0x04, 0x08, 0x10, 0x1D, 0x3A, 0x74 };
        byte[] expected = (byte[])values.Clone();

        RaptorQ_Version1.SetSimdEnabled(false);
        RaptorQ_Version1.SymbolMultiply(expected, 2);

        RaptorQ_Version1.SetSimdEnabled(true);
        RaptorQ_Version1.SymbolMultiply(values, 2);

        Assert.Equal(expected, values);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(4096)]
    public void MultiplyAdd_LongBuffers_MatchReference(int length)
    {
        using var guard = SimdStateGuard.Override(true);

        byte[] destination = CreateSequentialBytes(length, 0x42);
        byte[] source = CreateSequentialBytes(length, 0xC7);
        byte factor = 173;
        byte[] expected = (byte[])destination.Clone();

        for (int i = 0; i < expected.Length; i++)
        {
            expected[i] ^= RaptorQ_Version1.GaloisField256Multiply(source[i], factor);
        }

        RaptorQ_Version1.MultiplyAdd(destination, source, factor);

        Assert.Equal(expected, destination);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(4096)]
    public void MultiplyInPlace_LongBuffers_MatchReference(int length)
    {
        using var guard = SimdStateGuard.Override(true);

        byte[] data = CreateSequentialBytes(length, 0x3D);
        byte factor = 91;
        byte[] expected = new byte[data.Length];

        for (int i = 0; i < data.Length; i++)
        {
            expected[i] = RaptorQ_Version1.GaloisField256Multiply(data[i], factor);
        }

        RaptorQ_Version1.SymbolMultiply(data, factor);

        Assert.Equal(expected, data);
    }

    private static byte[] CreateSequentialBytes(int length, int seed)
    {
        var buffer = new byte[length];
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer[i] = (byte)((seed + (i * 29)) & 0xFF);
        }

        return buffer;
    }

    private static byte[] ComputeXor(byte[] left, byte[] right)
    {
        var result = new byte[Math.Min(left.Length, right.Length)];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = (byte)(left[i] ^ right[i]);
        }

        return result;
    }

    private sealed class SimdStateGuard : IDisposable
    {
        private readonly bool _original;

        public SimdStateGuard()
        {
            _original = RaptorQ_Version1.IsSimdEnabled;
        }

        public static SimdStateGuard Override(bool enabled)
        {
            var guard = new SimdStateGuard();
            RaptorQ_Version1.SetSimdEnabled(enabled);
            return guard;
        }

        public void Dispose()
        {
            RaptorQ_Version1.SetSimdEnabled(_original);
        }
    }

    [Fact]
    public void MultiplyInPlace_VectorMatchesScalar_Stackalloc()
    {
        using var guard = new SimdStateGuard();
        Span<byte> stackValues = stackalloc byte[] { 0x02, 0x04, 0x08, 0x10, 0x1D, 0x3A, 0x74 };
        Span<byte> stackExpected = stackalloc byte[] { 0x02, 0x04, 0x08, 0x10, 0x1D, 0x3A, 0x74 };

        RaptorQ_Version1.SetSimdEnabled(false);
        RaptorQ_Version1.SymbolMultiply(stackExpected, 2);

        RaptorQ_Version1.SetSimdEnabled(true);
        RaptorQ_Version1.SymbolMultiply(stackValues, 2);

        Assert.Equal(stackExpected.ToArray(), stackValues.ToArray());
    }
}

