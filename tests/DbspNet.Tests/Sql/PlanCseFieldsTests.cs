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
/// copies. A field the test cannot change fails it, naming the field. Left out by design: the output names of a
/// projection and of a schema's columns, which no row depends on.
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
