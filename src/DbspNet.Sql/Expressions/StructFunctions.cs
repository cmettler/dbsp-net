// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using DbspNet.Core.Collections;
using LiteralKind = DbspNet.Sql.Parser.Ast.LiteralKind;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// The STRUCT functions (DuckDB's names and meaning). A struct value is a <see cref="StructuralRow"/> of
/// its fields; the field names live in its <see cref="SqlStructType"/>. The constructor and the field
/// access are resolved here to <see cref="PackName"/> and <see cref="FieldName"/>, whose names cannot be
/// written in SQL. The typed path has none of them, so a query with one compiles structurally.
/// </summary>
internal static class StructValues
{
    /// <summary>The constructor, <c>{a: x}</c> and <c>struct_pack(a := x)</c>: its arguments are the
    /// field values, its type names the fields.</summary>
    public const string PackName = "$struct";

    /// <summary>A field of a struct: <c>(struct, index)</c>, the index a literal.</summary>
    public const string FieldName = "$struct_field";

    /// <summary>The tuple constructor, <c>ROW(x, y)</c>: its arguments are the values of fields without
    /// names (DuckDB's TUPLE).</summary>
    public const string TupleName = "$tuple";

    public static object Pack(object?[] fields) => new StructuralRow(fields);

    /// <summary>The text of a constant string, or null for anything else.</summary>
    public static string? Text(ResolvedExpression e) => e is ResolvedLiteral { Kind: LiteralKind.String } literal
        ? literal.Value switch
        {
            Utf8String u => u.ToString(),
            string s => s,
            _ => null,
        }
        : null;

    public static object? Field(object? value, int index) => (value as StructuralRow)?[index];

    /// <summary>A struct cast to another: each field of the new one taken from the field of the old one
    /// <paramref name="sources"/> names (NULL for <c>-1</c>) and cast (a null cast keeps it); NULL for NULL.</summary>
    public static object? Cast(object? value, int[] sources, Func<IReadOnlyList<object?>, object?>?[] fields)
    {
        if (value is not StructuralRow row)
        {
            return null;
        }

        var cells = new object?[fields.Length];
        for (var i = 0; i < cells.Length; i++)
        {
            var cell = sources[i] < 0 ? null : row[sources[i]];
            cells[i] = fields[i] is { } cast ? cast([cell]) : cell;
        }

        return new StructuralRow(cells);
    }

    /// <summary>The access to the field named <paramref name="name"/> of <paramref name="target"/>.</summary>
    public static ResolvedFunctionCall Access(ResolvedExpression target, string name)
    {
        if (target.Type is not SqlStructType type)
        {
            throw new ResolveException($"a field '{name}' of a {target.Type.Display}, which is not a STRUCT");
        }

        var index = type.IndexOf(name);
        if (index < 0)
        {
            throw new ResolveException($"{type.Name} has no field '{name}'");
        }

        return new ResolvedFunctionCall(
            FieldName,
            [target, new ResolvedLiteral(LiteralKind.Integer, (long)index, new SqlBigintType(false))],
            type.Fields[index].Type.WithNullable(true));
    }
}

/// <summary><c>{a: x, b: y}</c>, <c>struct_pack(a := x, b := y)</c>: arguments name, value, name, value…</summary>
internal sealed class StructPackFunction : IScalarFunction
{
    public string Name => StructValues.PackName;

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args)
    {
        var fields = new List<SqlStructField>(args.Count / 2);
        var values = new List<ResolvedExpression>(args.Count / 2);
        for (var i = 0; i + 1 < args.Count; i += 2)
        {
            var name = StructValues.Text(args[i])!;
            if (fields.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ResolveException($"duplicate field '{name}' in a STRUCT");
            }

            fields.Add(new SqlStructField(name, args[i + 1].Type.WithNullable(true)));
            values.Add(args[i + 1]);
        }

        if (fields.Count == 0)
        {
            throw new ResolveException("a STRUCT needs at least one field");
        }

        return new ResolvedFunctionCall(Name, values, new SqlStructType(fields, Nullable: false));
    }

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        Expression.Call(
            typeof(StructValues).GetMethod(nameof(StructValues.Pack))!,
            Expression.NewArrayInit(typeof(object), BuiltinScalarFunctions.CompileArgs(fn, buildArg)));

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;
}

/// <summary><c>ROW(x, y)</c>: a TUPLE, a struct of fields without names, never NULL itself.</summary>
internal sealed class TupleFunction : IScalarFunction
{
    public string Name => StructValues.TupleName;

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args) =>
        new(Name, args, new SqlStructType([.. args.Select(a => new SqlStructField("", a.Type.WithNullable(true)))], Nullable: false));

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        Expression.Call(
            typeof(StructValues).GetMethod(nameof(StructValues.Pack))!,
            Expression.NewArrayInit(typeof(object), BuiltinScalarFunctions.CompileArgs(fn, buildArg)));

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;
}

/// <summary>A field of a struct by its index (<see cref="StructValues.Access"/>); NULL of a NULL struct.</summary>
internal sealed class StructFieldFunction : IScalarFunction
{
    public string Name => StructValues.FieldName;

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args) =>
        throw new InvalidOperationException("a struct field is resolved by name (struct_extract)");

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        Expression.Call(
            typeof(StructValues).GetMethod(nameof(StructValues.Field))!,
            buildArg(fn.Arguments[0]),
            Expression.Constant((int)(long)((ResolvedLiteral)fn.Arguments[1]).Value!));

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;
}

/// <summary>
/// <c>struct_extract(s, 'name')</c>, and <c>array_extract(s, 'name')</c> (<c>s['name']</c>) on a struct:
/// the field named by a constant string.
/// </summary>
internal sealed class StructExtractFunction(string name) : IScalarFunction
{
    public string Name => name;

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count != 2)
        {
            throw new ResolveException($"{name.ToUpperInvariant()} takes a value and a field name");
        }

        if (args[0].Type is not SqlStructType type)
        {
            throw new ResolveException($"{name.ToUpperInvariant()} of a {args[0].Type.Display} is not supported");
        }

        // A TUPLE's field by its 1-based position (a list_zip's element, say), as DuckDB reads one; a named STRUCT's
        // only by its name.
        if (args[1] is ResolvedLiteral { Kind: LiteralKind.Integer, Value: { } position })
        {
            if (!type.IsTuple)
            {
                throw new ResolveException("struct_extract with an integer key can only be used on unnamed structs, use a string key instead");
            }

            var i = Convert.ToInt64(position, System.Globalization.CultureInfo.InvariantCulture);
            if (i < 1 || i > type.Fields.Count)
            {
                throw new ResolveException($"Key index {i} for struct_extract out of range - expected an index between 1 and {type.Fields.Count}");
            }

            return new ResolvedFunctionCall(
                StructValues.FieldName,
                [args[0], new ResolvedLiteral(LiteralKind.Integer, i - 1, new SqlBigintType(false))],
                type.Fields[(int)(i - 1)].Type.WithNullable(true));
        }

        if (StructValues.Text(args[1]) is not { } field)
        {
            throw new ResolveException($"{name.ToUpperInvariant()} needs the field's name as a constant string");
        }

        // A TUPLE's fields have no names to match ('' would name the first one).
        return type.IsTuple
            ? throw new ResolveException("struct_extract with a string key cannot be used on an unnamed struct, use a numeric index instead")
            : StructValues.Access(args[0], field);
    }

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        throw new InvalidOperationException($"{name} resolves to a struct field");

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;
}
