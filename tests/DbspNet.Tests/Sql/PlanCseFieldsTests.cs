// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections;
using System.Reflection;
using DbspNet.Core.Operators.Stateful;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;
using JoinType = DbspNet.Sql.Parser.Ast.JoinType;

namespace DbspNet.Tests.Sql;

/// <summary>
/// <see cref="PlanCse"/> shares two nodes only where every field of them is equal (2026-12-21: it shared AVGs that
/// DuckDB computes in two ways, and <c>STRING_AGG</c>s with other separators and orders, because its comparison
/// skipped those fields). For each node kind it shares, each expression kind and the records inside them (an aggregate
/// call, a sort key), the test builds a sample, then for each field a copy with only that field changed, by reflection,
/// so a field added later is changed too: CSE must keep the copy apart from the sample, and share two unchanged
/// copies. A field the test cannot change fails it, naming the field. Then, for each field that carries a type (a type,
/// a schema, an expression, a list of them, a child plan), a copy whose type differs from the sample's only in the case
/// of a STRUCT field name inside a LIST inside a STRUCT: equal as types, as DuckDB's are, but a value's text shows the
/// names, so CSE must keep them apart (2026-12-21: <c>{Abc: i}</c> and <c>{abc: i}</c> in two branches were shared).
/// Left out by design: the output names of a projection and of a schema's columns, which no row depends on.
/// </summary>
public class PlanCseFieldsTests
{
    private static readonly Schema OneColumn = new([new SchemaColumn("a", new SqlBigintType(false))]);

    private static readonly ScanPlan Scan = new("t", OneColumn);

    private static ResolvedLiteral Literal(long value) => new(LiteralKind.Integer, value, new SqlBigintType(false));

    private static readonly ResolvedColumn Column = new(0, new SqlBigintType(false));

    private static readonly SortKey Key = new(Column, Descending: false, NullsFirst: false);

    /// <summary>One sample of every expression kind, each field set where it can be.</summary>
    private static IEnumerable<ResolvedExpression> Expressions() =>
    [
        Literal(7),
        Column,
        new ResolvedCorrelationRef(0, new SqlBigintType(false)),
        new ResolvedLambda([new SqlBigintType(false)], Column, new SqlBigintType(false)),
        new ResolvedLambdaParameter(0, 0, new SqlBigintType(false)),
        new ResolvedBinary(BinaryOperator.Add, Column, Literal(1), new SqlBigintType(false)) { DuckDbDivision = "(a + 1)" },
        new ResolvedUnary(UnaryOperator.Negate, Column, new SqlBigintType(false)),
        new ResolvedIsNull(Column, Negated: false, new SqlBooleanType(false)),
        new ResolvedCast(Column, new SqlIntegerType(false)) { NestedNarrowing = "[16]" },
        new ResolvedFunctionCall("coalesce", [Column, Literal(0)], new SqlBigintType(false)),
        new ResolvedInList(Column, [Literal(1), Literal(2)], IsNegated: false, new SqlBooleanType(false)),
        new ResolvedCaseWhen(
            [new ResolvedCaseClause(new ResolvedIsNull(Column, Negated: true, new SqlBooleanType(false)), Column)],
            Literal(0),
            new SqlBigintType(false)),
    ];

    private static readonly AggregateCall Call = new(
        AggregateKind.StringAgg, Column, new SqlVarcharType(null, true), Fraction: 0.5, Discrete: false, Argument2: Literal(1),
        OrderBy: [Key], Distinct: false, Separator: ",", TopN: 2, Filtered: false, Dialect: SqlDialect.Default, SumOverCount: false);

    /// <summary>One sample of every node kind CSE shares.</summary>
    private static IEnumerable<LogicalPlan> Plans() =>
    [
        new ScanPlan("t", OneColumn, new Dictionary<int, long> { [0] = 5 }, AppendOnly: false),
        new FilterPlan(Scan, new ResolvedIsNull(Column, Negated: true, new SqlBooleanType(false))),
        new ProjectPlan(Scan, [new ProjectionItem(Column, "a")], OneColumn),
        new AggregatePlan(Scan, [Column], [new AggregateCall(AggregateKind.CountStar, null, new SqlBigintType(false))], OneColumn),
        new JoinPlan(Scan, Scan, JoinType.Inner, [new JoinEquality(0, 0, new SqlBigintType(false))], null, OneColumn.Concat(OneColumn)),
        new UnionAllPlan([Scan, Scan], OneColumn),
        new DistinctPlan(Scan),
        new DifferencePlan(Scan, Scan),
        new TopKPlan(Scan, [Key], 3, 1),
        new PartitionedTopKPlan(Scan, [Column], [Key], RankFunction.RowNumber, 3),
        new PartitionedRankPlan(Scan, [Column], [Key], RankFunction.Rank, OneColumn),
    ];

    public static TheoryData<string> ExpressionKinds() => [.. Expressions().Select(e => e.GetType().Name)];

    public static TheoryData<string> PlanKinds() => [.. Plans().Select(p => p.GetType().Name)];

    [Fact]
    public void EveryExpressionKind_HasASample()
    {
        var kinds = typeof(ResolvedExpression).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(ResolvedExpression)) && !t.IsAbstract)
            .Select(t => t.Name)
            .Order(StringComparer.Ordinal);
        Assert.Equal(kinds, Expressions().Select(e => e.GetType().Name).Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(ExpressionKinds))]
    public void AnExpression_DiffersInEachField(string kind)
    {
        var sample = Expressions().Single(e => e.GetType().Name == kind);
        AssertEveryFieldCounts(sample, e => new FilterPlan(Scan, (ResolvedExpression)e));
    }

    [Fact]
    public void AnAggregateCall_DiffersInEachField() =>
        AssertEveryFieldCounts(Call, c => new AggregatePlan(Scan, [], [(AggregateCall)c], OneColumn));

    [Fact]
    public void ASortKey_DiffersInEachField() =>
        AssertEveryFieldCounts(Key, k => new TopKPlan(Scan, [(SortKey)k], 3, null));

    [Theory]
    [MemberData(nameof(PlanKinds))]
    public void ANode_DiffersInEachField(string kind)
    {
        var sample = Plans().Single(p => p.GetType().Name == kind);
        AssertEveryFieldCounts(sample, p => (LogicalPlan)p);
    }

    [Theory]
    [MemberData(nameof(ExpressionKinds))]
    public void AnExpression_DiffersInTheCaseOfAFieldName(string kind)
    {
        var sample = Expressions().Single(e => e.GetType().Name == kind);
        AssertEveryTypeIsSpelledExactly(sample, e => new FilterPlan(Scan, (ResolvedExpression)e));
    }

    [Fact]
    public void AnAggregateCall_DiffersInTheCaseOfAFieldName() =>
        AssertEveryTypeIsSpelledExactly(Call, c => new AggregatePlan(Scan, [], [(AggregateCall)c], OneColumn));

    [Fact]
    public void ASortKey_DiffersInTheCaseOfAFieldName() =>
        AssertEveryTypeIsSpelledExactly(Key, k => new TopKPlan(Scan, [(SortKey)k], 3, null));

    [Theory]
    [MemberData(nameof(PlanKinds))]
    public void ANode_DiffersInTheCaseOfAFieldName(string kind)
    {
        var sample = Plans().Single(p => p.GetType().Name == kind);
        AssertEveryTypeIsSpelledExactly(sample, p => (LogicalPlan)p);
    }

    /// <summary>The two spellings the test gives a STRUCT's field: <c>STRUCT(o STRUCT(Abc BIGINT)[])</c> and the same
    /// type with <c>aBC</c>, equal by <see cref="SqlStructType.Equals(SqlStructType?)"/>.</summary>
    private static SqlStructType Spelled(string name) => new(
        [new SqlStructField("o", new SqlListType(new SqlStructType([new SqlStructField(name, new SqlBigintType(true))], true), true))],
        Nullable: false);

    [Fact]
    public void TheTwoSpellings_AreEqualTypes()
    {
        Assert.Equal(Spelled("Abc"), Spelled("aBC"));
        Assert.True(Spelled("Abc").EqualsExactly(Spelled("Abc")));
        Assert.False(Spelled("Abc").EqualsExactly(Spelled("aBC")));
    }

    /// <summary>For each field of <paramref name="sample"/> that carries a type, two copies whose type is spelled alike
    /// share, and a copy whose type differs only in the case of a field name does not.</summary>
    private static void AssertEveryTypeIsSpelledExactly(object sample, Func<object, LogicalPlan> node)
    {
        foreach (var property in Fields(sample.GetType()))
        {
            if (Respelled(property, "Abc") is not { } spelled)
            {
                continue;
            }

            var first = Clone(sample);
            property.SetValue(first, spelled);
            var same = Clone(sample);
            property.SetValue(same, Respelled(property, "Abc"));
            var other = Clone(sample);
            property.SetValue(other, Respelled(property, "aBC"));
            Assert.True(Shared(node(first), node(same)), $"two copies of a {sample.GetType().Name} with its {property.Name} spelled alike are not shared");
            Assert.False(
                Shared(node(first), node(other)),
                $"CSE shares two {sample.GetType().Name}s whose {property.Name} differ only in the case of a STRUCT field name: compare its types with SqlType.EqualsExactly");
        }
    }

    /// <summary>A value for <paramref name="property"/> whose type is <see cref="Spelled"/> with <paramref name="name"/>,
    /// or null where the property carries no type.</summary>
    private static object? Respelled(PropertyInfo property, string name)
    {
        var type = Spelled(name);
        var column = new ResolvedColumn(0, type);
        object? One(Type t) => t switch
        {
            _ when t == typeof(SqlType) => type,
            _ when t == typeof(Schema) => new Schema([new SchemaColumn("a", type)]),
            _ when t == typeof(ResolvedExpression) => column,
            _ when t == typeof(LogicalPlan) => new ScanPlan("t", new Schema([new SchemaColumn("a", type)])),
            _ when t == typeof(ResolvedCaseClause) => new ResolvedCaseClause(new ResolvedIsNull(Column, false, new SqlBooleanType(false)), column),
            _ when t == typeof(SortKey) => new SortKey(column, Descending: false, NullsFirst: false),
            _ when t == typeof(ProjectionItem) => new ProjectionItem(column, "a"),
            _ when t == typeof(AggregateCall) => new AggregateCall(AggregateKind.Max, column, type),
            _ when t == typeof(JoinEquality) => new JoinEquality(0, 0, type),
            _ => null,
        };

        var propertyType = property.PropertyType;
        if (propertyType.IsGenericType && propertyType.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
        {
            var element = propertyType.GetGenericArguments()[0];
            if (One(element) is not { } item)
            {
                return null;
            }

            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(element))!;
            list.Add(item);
            return list;
        }

        return One(propertyType);
    }

    /// <summary>Two copies of <paramref name="sample"/>, each in a node made by <paramref name="node"/>, share; a copy
    /// with one field changed does not, for every field.</summary>
    private static void AssertEveryFieldCounts(object sample, Func<object, LogicalPlan> node)
    {
        Assert.True(Shared(node(Clone(sample)), node(Clone(sample))), $"two copies of a {sample.GetType().Name} are not shared");
        foreach (var property in Fields(sample.GetType()))
        {
            var changed = Clone(sample);
            property.SetValue(changed, Vary(property.GetValue(sample), property));
            Assert.False(
                Shared(node(Clone(sample)), node(changed)),
                $"CSE shares two {sample.GetType().Name}s that differ in {property.Name}: compare it in PlanCse");
        }
    }

    /// <summary>The fields of a record: its primary constructor's parameters and the properties it declares with a
    /// setter (the init properties), not a schema its node takes from its input.</summary>
    private static IEnumerable<PropertyInfo> Fields(Type type)
    {
        var parameters = type.GetConstructors()
            .Where(c => c.GetParameters() is not [{ } p] || p.ParameterType != type)
            .MaxBy(c => c.GetParameters().Length)!
            .GetParameters()
            .Select(p => p.Name!)
            .ToHashSet(StringComparer.Ordinal);
        return type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.SetMethod is not null
                && (parameters.Contains(p.Name) || (p.DeclaringType == type && p.Name != "Schema")))
            .OrderBy(p => p.Name, StringComparer.Ordinal);
    }

    private static object Clone(object record) =>
        record.GetType().GetMethod("<Clone>$")!.Invoke(record, null)!;

    private static bool Shared(LogicalPlan a, LogicalPlan b)
    {
        var union = (UnionAllPlan)PlanCse.Eliminate(new UnionAllPlan([a, b], a.Schema));
        return ReferenceEquals(union.Branches[0], union.Branches[1]);
    }

    /// <summary>A value other than <paramref name="value"/> for <paramref name="property"/>.</summary>
    private static object? Vary(object? value, PropertyInfo property)
    {
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        return type switch
        {
            _ when type == typeof(bool) => !(bool)value!,
            _ when type == typeof(int) => (int)(value ?? 0) + 1,
            _ when type == typeof(long) => (long)(value ?? 0L) + 1,
            _ when type == typeof(double) => (double)(value ?? 0.0) + 0.5,
            _ when type == typeof(string) => (string?)value + "x",
            _ when type == typeof(object) => value is long l ? l + 1 : 99L,
            _ when type.IsEnum => Enum.GetValues(type).Cast<object>().First(v => !v.Equals(value)),
            _ when type == typeof(SqlType) => value is SqlIntegerType ? new SqlBigintType(false) : new SqlIntegerType(false),
            _ when type == typeof(ResolvedExpression) => Literal(value is ResolvedLiteral { Value: 4242L } ? 4243 : 4242),
            _ when type == typeof(Schema) => new Schema([new SchemaColumn("a", new SqlIntegerType(true))]),
            _ when type == typeof(LogicalPlan) => new ScanPlan("other", OneColumn),
            _ when type == typeof(IReadOnlyDictionary<int, long>) =>
                new Dictionary<int, long> { [0] = (value is IReadOnlyDictionary<int, long> d && d.TryGetValue(0, out var v) ? v : 0) + 1 },
            _ when type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>) =>
                Longer((IEnumerable?)value, type.GetGenericArguments()[0], property),
            _ => throw new Xunit.Sdk.XunitException(
                $"{property.DeclaringType!.Name}.{property.Name} is a {type.Name}, which this test cannot change: teach Vary to"),
        };
    }

    /// <summary><paramref name="items"/> with one more element of type <paramref name="element"/>.</summary>
    private static object Longer(IEnumerable? items, Type element, PropertyInfo property)
    {
        object extra = element switch
        {
            _ when element == typeof(ResolvedExpression) => Literal(4242),
            _ when element == typeof(SqlType) => new SqlIntegerType(false),
            _ when element == typeof(ResolvedCaseClause) => new ResolvedCaseClause(new ResolvedIsNull(Column, false, new SqlBooleanType(false)), Literal(1)),
            _ when element == typeof(SortKey) => new SortKey(Literal(1), Descending: true, NullsFirst: true),
            _ when element == typeof(LogicalPlan) => Scan,
            _ when element == typeof(ProjectionItem) => new ProjectionItem(Literal(1), "b"),
            _ when element == typeof(AggregateCall) => new AggregateCall(AggregateKind.Sum, Column, new SqlBigintType(true)),
            _ when element == typeof(JoinEquality) => new JoinEquality(0, 0, new SqlIntegerType(false)),
            _ => throw new Xunit.Sdk.XunitException(
                $"{property.DeclaringType!.Name}.{property.Name} is a list of {element.Name}, which this test cannot lengthen: teach Longer to"),
        };
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(element))!;
        foreach (var item in items ?? Array.Empty<object>())
        {
            list.Add(item);
        }

        list.Add(extra);
        return list;
    }
}
