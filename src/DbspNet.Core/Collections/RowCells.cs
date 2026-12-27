// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;

namespace DbspNet.Core.Collections;

/// <summary>
/// A <see cref="StructuralRow"/> that is only made if it is new: its cells are given in an array that the caller writes again for the
/// next one. Most pairs of a join whose projection drops columns give a row that is there already (a path of 200 nodes has 1.3
/// million pairs and 20,000 rows of its closure), and for those nothing is allocated.
/// </summary>
internal static class RowCells
{
    /// <summary><see cref="ZSetBuilder{TKey,TWeight}.AddProduct"/> for the row of <paramref name="cells"/>.</summary>
    public static void AddProduct(this ZSetBuilder<StructuralRow, Z64> builder, object?[] cells, Z64 a, Z64 b)
    {
        var hash = StructuralRow.ComputeHash(cells);
        if ((int)a.Value == a.Value
            && (int)b.Value == b.Value
            && builder.TryAddToExisting(new Probe(cells, hash), new Z64(a.Value * b.Value)))
        {
            return;
        }

        builder.AddProduct(new StructuralRow([.. cells], hash), a, b);
    }

    private readonly struct Probe(object?[] cells, int hash) : IMapProbe<StructuralRow>
    {
        public int Hash => hash;

        public bool Matches(StructuralRow key)
        {
            if (key.Count != cells.Length)
            {
                return false;
            }

            for (var i = 0; i < cells.Length; i++)
            {
                if (!Equals(key[i], cells[i]))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
