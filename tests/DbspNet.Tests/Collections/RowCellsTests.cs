// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;

namespace DbspNet.Tests.Collections;

/// <summary>Rows added to a builder by their cells, in an array that is written again for each (<see cref="RowCells"/>), against the
/// same rows added as rows.</summary>
public class RowCellsTests
{
    [Fact]
    public void AddingARowsCells_IsAddingTheRow() =>
        Gen.Int.Sample(
            seed =>
            {
                var random = new Random(seed);
                object?[] values = [null, 0, 1, 1L, 0.0, -0.0, double.NaN, "a", new StructuralRow(1, null)];
                var cells = new object?[2];
                var (byCells, byRow) = (new ZSetBuilder<StructuralRow, Z64>(), new ZSetBuilder<StructuralRow, Z64>());
                for (var i = random.Next(40); i > 0; i--)
                {
                    (cells[0], cells[1]) = (values[random.Next(values.Length)], values[random.Next(4)]);
                    var (a, b) = (new Z64(random.Next(-2, 3)), new Z64(random.Next(-1, 2)));
                    byCells.AddProduct(cells, a, b);
                    byRow.AddProduct(new StructuralRow([.. cells]), a, b);
                }

                Assert.Equal(Entries(byRow.Build()), Entries(byCells.Build()));
            },
            iter: 1000);

    /// <summary>Weights whose product, or whose sum on the way, does not fit a long: exact, as with rows (#49).</summary>
    [Fact]
    public void LargeWeights_AddUpExactly()
    {
        var builder = new ZSetBuilder<StructuralRow, Z64>();
        object?[] cells = [1];
        builder.AddProduct(cells, new Z64(long.MaxValue), Z64.One);
        builder.AddProduct(cells, new Z64(int.MaxValue), new Z64(int.MaxValue));
        builder.AddProduct(cells, new Z64(1L << 40), new Z64(1L << 40));
        builder.AddProduct(cells, new Z64(-(1L << 40)), new Z64(1L << 40));
        builder.AddProduct(cells, new Z64(-int.MaxValue), new Z64(int.MaxValue));
        builder.AddProduct(cells, new Z64(-5), Z64.One);
        Assert.Equal([("(1)", long.MaxValue - 5)], Entries(builder.Build()));
    }

    /// <summary>One weight that fits an int beside one whose product with it does not fit a long, on either side: exact while
    /// they cancel, and an overflow when they do not.</summary>
    [Theory]
    [InlineData(long.MaxValue, 3)]
    [InlineData(3, long.MaxValue)]
    public void ALargeWeight_BesideASmallOne_AddsUpExactly(long a, long b)
    {
        var builder = new ZSetBuilder<StructuralRow, Z64>();
        object?[] cells = [1];
        builder.AddProduct(cells, new Z64(-5), Z64.One);
        builder.AddProduct(cells, new Z64(a), new Z64(b));
        builder.AddProduct(cells, new Z64(-a), new Z64(b));
        Assert.Equal([("(1)", -5)], Entries(builder.Build()));

        var tooLarge = new ZSetBuilder<StructuralRow, Z64>();
        tooLarge.AddProduct(cells, new Z64(-5), Z64.One);
        tooLarge.AddProduct(cells, new Z64(a), new Z64(b));
        Assert.Throws<OverflowException>(() => tooLarge.Build());
    }

    private static List<(string Row, long Weight)> Entries(ZSet<StructuralRow, Z64> rows) =>
        [.. rows.Select(r => ("(" + string.Join(", ", r.Key.Select(c => c is null ? "NULL" : $"{c}{(c is long ? "L" : "")}")) + ")", r.Value.Value)).Order()];
}
