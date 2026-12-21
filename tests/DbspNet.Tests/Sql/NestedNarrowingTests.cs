// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Linq.Expressions;
using DbspNet.Core.Collections;
using DbspNet.Sql.Expressions;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// The range checks inside a cast to a LIST or a STRUCT (2026-12-21, <see cref="ResolvedCast.NestedNarrowing"/>): how
/// the parts are written and read, and that a cast carrying them is never taken for a no-op where its type equals its
/// operand's (DbspNet holds SMALLINT as INTEGER, so <c>CAST(x AS SMALLINT[])</c> of an INTEGER list is such a cast).
/// The results against DuckDB are <c>EndToEnd/DuckDbTypesDuckDbTests</c>'.
/// </summary>
public class NestedNarrowingTests
{
    [Fact]
    public void ThePartsOfACast_AreItsTypesNarrowings()
    {
        Assert.Equal("{64,[16]}", Narrowing("STRUCT(a UBIGINT, b SMALLINT[])"));
        Assert.Equal("[[8]]", Narrowing("TINYINT[][]"));
        Assert.Null(Narrowing("INTEGER[]"));
        Assert.Null(Narrowing("SMALLINT"));
        Assert.Equal("64", NestedNarrowingText.Field("{64,[16]}", 0));
        Assert.Equal("[16]", NestedNarrowingText.Field("{64,[16]}", 1));
        Assert.Null(NestedNarrowingText.Field("{64,[16]}", 2));
        Assert.Equal("[8]", NestedNarrowingText.Element("[[8]]"));
        Assert.Equal(64, NestedNarrowingText.Bits("64"));
        Assert.Equal(0, NestedNarrowingText.Bits("[16]"));
        Assert.Equal("[16]", NestedNarrowingText.Nested("[16]"));
        Assert.Null(NestedNarrowingText.Nested("[0]"));
    }

    [Fact]
    public void ACastWithNarrowingsInside_IsNoNoOp()
    {
        var list = new SqlListType(new SqlIntegerType(true), false);
        var cast = new ResolvedCast(new ResolvedColumn(0, list), list) { NestedNarrowing = "[16]", DuckDbText = true };
        var value = Expression.Parameter(typeof(object), "value");
        var apply = Expression.Lambda<Func<object?, object?>>(ExpressionCompiler.CastValue(cast, value), value).Compile();
        Assert.Equal(new StructuralRow([7]), apply(new StructuralRow([7])));
        var e = Assert.Throws<OverflowException>(() => apply(new StructuralRow([100000])));
        Assert.Equal("Type INT32 with value 100000 can't be cast because the value is out of range for the destination type INT16", e.Message);
    }

    /// <summary>The narrowings of a cast to <paramref name="type"/> the resolver writes.</summary>
    private static string? Narrowing(string type)
    {
        var resolver = new Resolver(new Catalog());
        resolver.Resolve(DbspNet.Sql.Parser.Parser.ParseStatement("CREATE TABLE t (x INTEGER, l INTEGER[])"));
        var source = type.EndsWith(']') ? "[x]" : type.StartsWith("STRUCT", StringComparison.Ordinal) ? "{'a': x, 'b': [x]}" : "x";
        if (type.EndsWith("[][]", StringComparison.Ordinal))
        {
            source = "[[x]]";
        }

        var plan = ((SelectPlan)resolver.Resolve(DbspNet.Sql.Parser.Parser.ParseStatement($"SELECT CAST({source} AS {type}) FROM t"))).Query;
        var project = (ProjectPlan)plan;
        return ((ResolvedCast)project.Projections[0].Expression).NestedNarrowing;
    }
}
