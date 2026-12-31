// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using Apache.Arrow;
using Apache.Arrow.Types;
using DbspNet.Arrow;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Arrow;

/// <summary>
/// HUGEINT at the Arrow boundary (docs/design-hugeint.md): DuckDB exports one as <c>Decimal128(38, 0)</c> and so does
/// DbspNet, refusing a value past 38 digits on export; a decimal of scale 0 is read into a HUGEINT column, any other
/// scale refused; the engine's own encodings (snapshots, logs) keep all 128 bits.
/// </summary>
public class HugeintArrowTests
{
    private static readonly Int128 Max = Int128.MaxValue;
    private static readonly Int128 ThirtyEightNines = Int128.Parse("99999999999999999999999999999999999999", System.Globalization.CultureInfo.InvariantCulture);

    private static CompiledQuery Compile(string ddl, string query)
    {
        var resolver = new Resolver(new Catalog());
        resolver.Resolve(Parser.ParseStatement(ddl));
        return PlanToCircuit.Compile(((SelectPlan)resolver.Resolve(Parser.ParseStatement(query))).Query);
    }

    private static Int128 Read(Decimal128Array column, int i) =>
        System.Runtime.InteropServices.MemoryMarshal.Read<Int128>(column.GetBytes(i));

    [Fact]
    public void AHugeint_IsADecimalOfScaleZero_AsDuckDbExportsIt()
    {
        var type = Assert.IsType<Decimal128Type>(ArrowSchemaBridge.ToArrowType(new SqlHugeintType(true)));
        Assert.Equal((38, 0), (type.Precision, type.Scale));
    }

    [Fact]
    public void AnExport_WritesEveryValue_OfAtMost38Digits()
    {
        var q = Compile("CREATE TABLE t (h HUGEINT)", "SELECT h FROM t");
        q.Table("t").Push([([ThirtyEightNines], 1L), ([-ThirtyEightNines], 1L), ([(Int128)1 << 64], 1L), ([null], 1L), ([(Int128)(-1)], 1L)]);
        q.Step();
        var delta = q.ToArrowDelta();
        var column = Assert.IsType<Decimal128Array>(delta.Rows.Column(0));
        var values = Enumerable.Range(0, delta.Rows.Length).Select(i => column.IsNull(i) ? (Int128?)null : Read(column, i)).ToList();
        Assert.Equal(
            new Int128?[] { ThirtyEightNines, -ThirtyEightNines, (Int128)1 << 64, null, -1 }.Order(),
            values.Order());
    }

    [Theory]
    [InlineData("SELECT h FROM t")]
    [InlineData("SELECT {a: h} FROM t")]
    [InlineData("SELECT [h] FROM t")]
    public void AnExport_OfAValuePast38Digits_IsAnError(string query)
    {
        var q = Compile("CREATE TABLE t (h HUGEINT)", query);
        q.Table("t").Insert(Max);
        q.Step();
        var e = Assert.Throws<OverflowException>(() => q.ToArrowDelta());
        Assert.Equal("HUGEINT value 170141183460469231731687303715884105727 does not fit the Arrow decimal128(38, 0) it is exported as", e.Message);
    }

    [Fact]
    public void AnInput_ReadsADecimalOfScaleZero()
    {
        var q = Compile("CREATE TABLE t (h HUGEINT)", "SELECT h, h + 1 FROM t");
        var schema = new Apache.Arrow.Schema.Builder().Field(new Field("h", new Decimal128Type(38, 0), nullable: true)).Build();
        var builder = new Decimal128Array.Builder(new Decimal128Type(38, 0));
        builder.Append(12345m).AppendNull().Append(-7m);
        q.Table("t").PushArrow(new RecordBatch(schema, [builder.Build()], 3));
        q.Step();
        Assert.Equal(
            new[] { "-7|-6", "12345|12346", "NULL|NULL" },
            q.Current.Select(kv => string.Join("|", Enumerable.Range(0, 2).Select(i => kv.Key[i]?.ToString() ?? "NULL"))).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AConnector_BindsADecimalOfScaleZero_ToAHugeintColumn()
    {
        var declared = new DbspNet.Sql.Plan.Schema([new SchemaColumn("h", new SqlHugeintType(true))]);
        var source = new Apache.Arrow.Schema.Builder().Field(new Field("h", new Decimal128Type(38, 0), nullable: true)).Build();
        Assert.Equal([0], DbspNet.Connectors.Abstractions.ArrowSchemaMapper.Instance.Bind(declared, source).SourceIndexByDeclaredColumn);
        var scaled = new Apache.Arrow.Schema.Builder().Field(new Field("h", new Decimal128Type(38, 2), nullable: true)).Build();
        Assert.Throws<InvalidOperationException>(() => DbspNet.Connectors.Abstractions.ArrowSchemaMapper.Instance.Bind(declared, scaled));
    }

    [Fact]
    public void AnInput_OfAnotherScale_IsRefused()
    {
        var q = Compile("CREATE TABLE t (h HUGEINT)", "SELECT h FROM t");
        var schema = new Apache.Arrow.Schema.Builder().Field(new Field("h", new Decimal128Type(10, 2), nullable: true)).Build();
        var builder = new Decimal128Array.Builder(new Decimal128Type(10, 2));
        builder.Append(1.5m);
        var e = Assert.Throws<InputContractException>(() => q.Table("t").PushArrow(new RecordBatch(schema, [builder.Build()], 1)));
        Assert.Contains("a HUGEINT reads a decimal of scale 0", e.Message);
    }

    /// <summary>The engine's own encoding (a snapshot's, a log's) is the same Arrow column, unchecked: every value
    /// comes back, the extremes of the range too.</summary>
    [Fact]
    public void TheEnginesEncoding_KeepsAll128Bits()
    {
        object?[] values = [Max, Int128.MinValue, (Int128)0, null, ThirtyEightNines + 1];
        var array = ArrowColumns.Build(new SqlHugeintType(true), values);
        Assert.Equal(values, ArrowColumns.Extract(array, new SqlHugeintType(true), values.Length));

        // In a struct and a list too.
        var structType = new SqlStructType([new SqlStructField("a", new SqlHugeintType(true))], true);
        object?[] structs = [new StructuralRow([Max]), null, new StructuralRow([null])];
        Assert.Equal(structs, ArrowColumns.Extract(ArrowColumns.Build(structType, structs), structType, structs.Length));
        var listType = new SqlListType(new SqlHugeintType(true), true);
        object?[] lists = [new StructuralRow([Int128.MinValue, null, (Int128)1]), null];
        Assert.Equal(lists, ArrowColumns.Extract(ArrowColumns.Build(listType, lists), listType, lists.Length));
    }

    [Fact]
    public void AnIpcStream_CarriesHugeints()
    {
        var producer = Compile("CREATE TABLE t (h HUGEINT NOT NULL)", "SELECT h FROM t");
        producer.Table("t").Insert(ThirtyEightNines);
        producer.Table("t").Insert((Int128)(-5));
        producer.Step();
        using var stream = new MemoryStream();
        producer.WriteArrowStream(stream, leaveOpen: true);
        stream.Position = 0;

        var consumer = Compile("CREATE TABLE t (h HUGEINT NOT NULL)", "SELECT SUM(h) FROM t");
        consumer.Table("t").ReadArrowStream(stream);
        consumer.Step();
        Assert.Equal(ThirtyEightNines - 5, Assert.Single(consumer.Current).Key[0]);
    }
}
