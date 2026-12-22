// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using DbspNet.Core.Collections;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// A LIST or a STRUCT cast to VARCHAR as DuckDB 2.0.1 writes it (<see cref="SqlDialect.DuckDb"/>, 2026-12-21;
/// DuckDB's <c>ListToVarcharCast</c>, <c>StructToVarcharCast</c>, <c>TupleToVarcharCast</c> and
/// <c>VectorCastHelpers::WriteEscapedString</c>): a list is <c>[a, b]</c>, a struct <c>{'name': value}</c>, a tuple
/// <c>(a, b)</c> (<c>(a,)</c> of one field); NULL is <c>NULL</c>. A scalar part is its own cast to VARCHAR, quoted with
/// <c>'</c> where it is empty, starts or ends with a blank, is <c>null</c> in any case, or holds one of
/// <c>" ' ( ) , : = [ \ ] { }</c>, a <c>'</c> and a <c>\</c> in it escaped with a backslash; a nested part is written as
/// it is. A struct's name is always quoted. The text read back by a cast from VARCHAR (<see cref="NestedText"/>) is the
/// value again.
/// </summary>
internal sealed class NestedToText
{
    private readonly SqlType _type;
    private readonly Func<IReadOnlyList<object?>, object?>? _scalar;
    private readonly NestedToText[] _parts;
    private readonly string[] _names;

    /// <param name="type">The type of the value.</param>
    /// <param name="scalarText">The cast to VARCHAR of a scalar type (DuckDB's text of it), over a one-column row.</param>
    public NestedToText(SqlType type, Func<SqlType, Func<IReadOnlyList<object?>, object?>> scalarText)
    {
        _type = type;
        switch (type)
        {
            case SqlListType list:
                _parts = [new NestedToText(list.Element, scalarText)];
                _names = [];
                break;
            case SqlStructType s:
                _parts = [.. s.Fields.Select(f => new NestedToText(f.Type, scalarText))];
                _names = [.. s.Fields.Select(f => f.Name)];
                break;
            default:
                _parts = [];
                _names = [];
                _scalar = type is SqlVarcharType or SqlNullType ? null : scalarText(type);
                break;
        }
    }

    private bool Nested => _type is SqlListType or SqlStructType;

    /// <summary>The text of <paramref name="value"/>, or NULL for NULL.</summary>
    public object? Text(object? value)
    {
        if (value is null)
        {
            return null;
        }

        var sb = new StringBuilder();
        Write(sb, value);
        return Utf8String.Of(sb.ToString());
    }

    private void Write(StringBuilder sb, object? value)
    {
        if (value is null)
        {
            sb.Append("NULL");
            return;
        }

        switch (_type)
        {
            case SqlListType:
            {
                var list = (StructuralRow)value;
                sb.Append('[');
                for (var i = 0; i < list.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(", ");
                    }

                    _parts[0].WritePart(sb, list[i]);
                }

                sb.Append(']');
                return;
            }

            case SqlStructType s:
            {
                var row = (StructuralRow)value;
                var tuple = s.IsTuple;
                sb.Append(tuple ? '(' : '{');
                for (var i = 0; i < _parts.Length; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(", ");
                    }

                    if (!tuple)
                    {
                        Escaped(sb, _names[i], quote: true);
                        sb.Append(": ");
                    }

                    _parts[i].WritePart(sb, row[i]);
                }

                if (tuple && _parts.Length == 1)
                {
                    sb.Append(',');
                }

                sb.Append(tuple ? ')' : '}');
                return;
            }

            default:
                sb.Append(ScalarText(value));
                return;
        }
    }

    // A part inside a list or a struct: NULL, a nested value as it is, a scalar's text quoted where it needs it.
    private void WritePart(StringBuilder sb, object? value)
    {
        if (value is null || Nested)
        {
            Write(sb, value);
            return;
        }

        Escaped(sb, ScalarText(value), quote: false);
    }

    private string ScalarText(object value) =>
        (_scalar is null ? value : _scalar([value])) switch
        {
            Utf8String u => u.ToStringDecoded(),
            string s => s,
            var other => throw new InvalidOperationException($"a cast to VARCHAR gave {other?.GetType().Name ?? "NULL"}"),
        };

    /// <summary>DuckDB's <c>WriteEscapedString</c>: quoted where <paramref name="quote"/> (a struct's name) or the text
    /// needs it, a <c>'</c> and a <c>\</c> escaped inside the quotes.</summary>
    private static void Escaped(StringBuilder sb, string text, bool quote)
    {
        if (!quote && !NeedsQuotes(text))
        {
            sb.Append(text);
            return;
        }

        sb.Append('\'');
        foreach (var c in text)
        {
            if (c is '\'' or '\\')
            {
                sb.Append('\\');
            }

            sb.Append(c);
        }

        sb.Append('\'');
    }

    private static bool NeedsQuotes(string text)
    {
        if (text.Length == 0 || IsSpace(text[0]) || (text.Length >= 2 && IsSpace(text[^1]))
            || string.Equals(text, "null", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var c in text)
        {
            if (c is '"' or '\'' or '(' or ')' or ',' or ':' or '=' or '[' or '\\' or ']' or '{' or '}')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\v' or '\f' or '\r';
}
