using Xunit;
using System.Reflection;

namespace RaptorQ.Tests;

public sealed class SolverOptimizationTests
{
    [Fact]
    public void GaloisMultiplyTable_IsSingleton()
    {
        var field = typeof(RaptorQ_Version1).GetField("s_galoisMultiplyTable", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);

        field!.SetValue(null, null);

        byte first = RaptorQ_Version1.GaloisField256Multiply(7, 11);
        var firstTable = field.GetValue(null);
        Assert.NotNull(firstTable);

        byte second = RaptorQ_Version1.GaloisField256Multiply(11, 7);
        var secondTable = field.GetValue(null);

        Assert.True(ReferenceEquals(firstTable, secondTable));
        Assert.Equal(first, RaptorQ_Version1.GaloisField256Multiply(7, 11));
        Assert.Equal(second, RaptorQ_Version1.GaloisField256Multiply(11, 7));
    }

    [Fact]
    public void NormalizePivotRow_ScalesNonPivotEntries()
    {
        var matrix = new byte[8];
        matrix[0] = 7;
        matrix[1] = 19;
        matrix[2] = 203;
        matrix[3] = 88;
        matrix[4] = 5;

        var columns = new[] { 0, 1, 2, 3, 4 };
        var originals = new byte[columns.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            originals[i] = matrix[columns[i]];
        }

        byte inverse = RaptorQ_Version1.GaloisField256Divide(1, matrix[0]);
        RaptorQ_Version1.NormalizePivotRow(matrix, 0, columns, columns.Length, inverse);

        Assert.Equal(1, matrix[0]);
        for (int i = 1; i < columns.Length; i++)
        {
            byte expected = RaptorQ_Version1.GaloisField256Multiply(originals[i], inverse);
            Assert.Equal(expected, matrix[columns[i]]);
        }
    }

    [Fact]
    public void NormalizePivotRow_PivotAlreadyNormalized()
    {
        var matrix = new byte[3];
        matrix[0] = 1;
        matrix[1] = 42;
        matrix[2] = 99;

        var columns = new[] { 0, 1, 2 };
        var snapshot = matrix.AsSpan().ToArray();

        RaptorQ_Version1.NormalizePivotRow(matrix, 0, columns, columns.Length, 1);

        Assert.Equal(snapshot, matrix);
    }
}