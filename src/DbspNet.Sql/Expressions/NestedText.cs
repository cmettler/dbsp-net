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
/// A VARCHAR read as a LIST or a STRUCT, as DuckDB 2.0.1 casts one (<c>vector_cast_helpers.cpp</c>): the
/// text is split into the texts of its elements or fields, each then cast from VARCHAR to its type. A list is
/// <c>[a, b, …]</c>; a struct is <c>{name: value, …}</c>, its names matched exactly to the target's (a name
/// it lacks or a repeated one fails the cast, a field it omits is NULL), or <c>(a, b, …)</c> by position.
/// A value may be quoted with <c>'</c> or <c>"</c> (the quotes are dropped, a backslash escapes the next
/// character), or be a nested list, struct or parenthesis, kept as written for its own cast; the word
/// <c>null</c> in any case, unquoted, is NULL; blanks around a value are dropped. JSON objects and arrays
/// are read this way too. Text that does not split is null here and an error of the cast.
/// </summary>
internal static class NestedText
{
    /// <summary>A VARCHAR cast to a LIST: each element's text cast by <paramref name="element"/>; NULL for
    /// NULL. Text that is not a list is an error naming <paramref name="target"/>.</summary>
    public static object? ToList(object? value, Func<IReadOnlyList<object?>, object?> element, string target)
    {
        if (value is not Utf8String u)
        {
            return null;
        }

        var text = u.ToStringDecoded();
        var parts = SplitList(text) ?? throw Failed(text, target);
        return new StructuralRow([.. parts.Select(p => p is null ? null : element([Utf8String.Of(p)]))]);
    }

    /// <summary>A VARCHAR cast to a STRUCT of <paramref name="names"/>: each field's text cast by its
    /// function; NULL for NULL. Text that is not such a struct is an error naming <paramref name="target"/>.</summary>
    public static object? ToStruct(
        object? value, string[] names, bool tuple, Func<IReadOnlyList<object?>, object?>[] fields, string target)
    {
        if (value is not Utf8String u)
        {
            return null;
        }

        var text = u.ToStringDecoded();
        var parts = SplitStruct(text, names, tuple) ?? throw Failed(text, target);
        var cells = new object?[parts.Length];
        for (var i = 0; i < cells.Length; i++)
        {
            cells[i] = parts[i] is { } p ? fields[i]([Utf8String.Of(p)]) : null;
        }

        return new StructuralRow(cells);
    }

    private static FormatException Failed(string text, string target) =>
        new($"Type VARCHAR with value '{text}' can't be cast to the destination type {target}");

    /// <summary>The texts of the elements of a list (null for a NULL one), or null when
    /// <paramref name="text"/> is not a list.</summary>
    public static List<string?>? SplitList(string text)
    {
        var pos = 0;
        var escaped = false;
        SkipBlanks(text, ref pos, ref escaped);
        if (pos == text.Length || text[pos] != '[')
        {
            return null;
        }

        pos++;
        SkipBlanks(text, ref pos, ref escaped);
        var values = new List<string?>();
        var seenValue = false;
        while (pos < text.Length)
        {
            int start = -1, end = -1;
            while (pos < text.Length && text[pos] != ',' && text[pos] != ']')
            {
                if (!Step(text, ref pos, ref escaped, ref start, ref end))
                {
                    return null;
                }
            }

            if (pos == text.Length)
            {
                return null;
            }

            if (text[pos] != ']' || start >= 0 || seenValue)
            {
                values.Add(start < 0 ? Value(text, 0, 0) : Value(text, start, end + 1));
                seenValue = true;
            }

            if (text[pos] == ']')
            {
                break;
            }

            pos++;
            SkipBlanks(text, ref pos, ref escaped);
        }

        pos++;
        SkipBlanks(text, ref pos, ref escaped);
        return pos == text.Length ? values : null;
    }

    /// <summary>The texts of the fields of a struct of <paramref name="names"/> (null for a NULL or an
    /// omitted field), or null when <paramref name="text"/> is not such a struct. A tuple (no names) reads
    /// only the positional form.</summary>
    public static string?[]? SplitStruct(string text, IReadOnlyList<string> names, bool tuple)
    {
        var pos = 0;
        var escaped = false;
        var fields = new string?[names.Count];
        SkipBlanks(text, ref pos, ref escaped);
        if (pos == text.Length || (text[pos] != '{' && text[pos] != '('))
        {
            return null;
        }

        var close = text[pos] == '{' ? '}' : ')';
        pos++;
        SkipBlanks(text, ref pos, ref escaped);
        if (pos == text.Length)
        {
            return null;
        }

        if (text[pos] == close)
        {
            pos++;
            SkipBlanks(text, ref pos, ref escaped);
            return pos == text.Length ? fields : null;
        }

        if (close == '}')
        {
            if (tuple)
            {
                return null;
            }

            var seen = new bool[names.Count];
            while (pos < text.Length)
            {
                int start = -1, end = -1;
                while (pos < text.Length && text[pos] != ':')
                {
                    var setEscaped = false;
                    if (escaped)
                    {
                        start = start < 0 ? pos : start;
                        end = pos;
                    }
                    else if (text[pos] is '"' or '\'')
                    {
                        start = start < 0 ? pos : start;
                        if (!SkipQuoted(text, ref pos, ref escaped))
                        {
                            return null;
                        }

                        end = pos;
                    }
                    else if (text[pos] == '\\')
                    {
                        start = start < 0 ? pos : start;
                        setEscaped = true;
                        end = pos;
                    }
                    else if (!IsBlank(text[pos]))
                    {
                        start = start < 0 ? pos : start;
                        end = pos;
                    }

                    escaped = setEscaped;
                    pos++;
                }

                if (pos == text.Length || start < 0 || IsNull(text, start, end + 1))
                {
                    return null;
                }

                var name = Unquote(text, start, end + 1, scopes: false);
                var index = -1;
                for (var i = 0; i < names.Count; i++)
                {
                    if (string.Equals(names[i], name, StringComparison.Ordinal))
                    {
                        index = i;
                        break;
                    }
                }

                if (index < 0 || seen[index])
                {
                    return null;
                }

                seen[index] = true;
                start = -1;
                pos++;
                SkipBlanks(text, ref pos, ref escaped);
                while (pos < text.Length && text[pos] != ',' && text[pos] != '}')
                {
                    if (!Step(text, ref pos, ref escaped, ref start, ref end))
                    {
                        return null;
                    }
                }

                if (pos == text.Length)
                {
                    return null;
                }

                fields[index] = start < 0 ? Value(text, 0, 0) : Value(text, start, end + 1);
                if (text[pos] == '}')
                {
                    break;
                }

                pos++;
                SkipBlanks(text, ref pos, ref escaped);
            }
        }
        else
        {
            var index = 0;
            while (pos < text.Length)
            {
                if (index == names.Count)
                {
                    return null;
                }

                int start = -1, end = -1;
                while (pos < text.Length && text[pos] != ',' && text[pos] != ')')
                {
                    if (!Step(text, ref pos, ref escaped, ref start, ref end))
                    {
                        return null;
                    }
                }

                if (pos == text.Length)
                {
                    return null;
                }

                fields[index] = start < 0 ? Value(text, 0, 0) : Value(text, start, end + 1);
                if (text[pos] == ')')
                {
                    break;
                }

                index++;
                pos++;
                SkipBlanks(text, ref pos, ref escaped);
                if (pos < text.Length && text[pos] == ')')
                {
                    break; // a trailing comma, as in (1,)
                }
            }
        }

        pos++;
        SkipBlanks(text, ref pos, ref escaped);
        return pos == text.Length ? fields : null;
    }

    private static bool IsBlank(char c) => c is ' ' or '\t' or '\n' or '\v' or '\f' or '\r';

    private static void SkipBlanks(string text, ref int pos, ref bool escaped)
    {
        while (pos < text.Length && IsBlank(text[pos]))
        {
            pos++;
            escaped = false;
        }
    }

    /// <summary>From an opening quote to its closing one (left on it); false when it never closes.</summary>
    private static bool SkipQuoted(string text, ref int pos, ref bool escaped)
    {
        var quote = text[pos];
        pos++;
        while (pos < text.Length)
        {
            var setEscaped = false;
            if (text[pos] == '\\')
            {
                setEscaped = !escaped;
            }
            else if (text[pos] == quote && !escaped)
            {
                return true;
            }

            escaped = setEscaped;
            pos++;
        }

        return false;
    }

    /// <summary>From an opening bracket to its closing one (left on it); false when it never closes.</summary>
    private static bool SkipToClose(string text, ref int pos, ref bool escaped)
    {
        var brackets = new Stack<char>();
        while (pos < text.Length)
        {
            var setEscaped = false;
            var c = text[pos];
            if (c is '"' or '\'')
            {
                if (!escaped && !SkipQuoted(text, ref pos, ref escaped))
                {
                    return false;
                }
            }
            else if (c == '{')
            {
                brackets.Push('}');
            }
            else if (c == '(')
            {
                brackets.Push(')');
            }
            else if (c == '[')
            {
                brackets.Push(']');
            }
            else if (brackets.Count > 0 && c == brackets.Peek())
            {
                brackets.Pop();
                if (brackets.Count == 0)
                {
                    return true;
                }
            }
            else if (c == '\\')
            {
                setEscaped = true;
            }

            escaped = setEscaped;
            pos++;
        }

        return false;
    }

    /// <summary>One step through a value: a quoted part, a bracketed part, an escape or a character,
    /// widening the value's span [start, end] over what is not blank.</summary>
    private static bool Step(string text, ref int pos, ref bool escaped, ref int start, ref int end)
    {
        var setEscaped = false;
        var c = text[pos];
        if (c is '"' or '\'')
        {
            start = start < 0 ? pos : start;
            if (!escaped && !SkipQuoted(text, ref pos, ref escaped))
            {
                return false;
            }

            end = pos;
        }
        else if (c is '{' or '(' or '[')
        {
            start = start < 0 ? pos : start;
            if (!SkipToClose(text, ref pos, ref escaped))
            {
                return false;
            }

            end = pos;
        }
        else if (c == '\\')
        {
            start = start < 0 ? pos : start;
            setEscaped = true;
            end = pos;
        }
        else if (!IsBlank(c))
        {
            start = start < 0 ? pos : start;
            end = pos;
        }

        escaped = setEscaped;
        pos++;
        return true;
    }

    private static bool IsNull(string text, int start, int end) =>
        end - start == 4 && string.Compare(text, start, "null", 0, 4, StringComparison.OrdinalIgnoreCase) == 0;

    private static string? Value(string text, int start, int end) =>
        IsNull(text, start, end) ? null : Unquote(text, start, end, scopes: true);

    /// <summary>The text of a value: quotes at its top level dropped and the escapes in them read, a nested
    /// list, struct or parenthesis kept as written (DuckDB's <c>HandleString</c>).</summary>
    private static string Unquote(string text, int start, int end, bool scopes)
    {
        var sb = new StringBuilder(end - start);
        var escaped = false;
        var quoted = false;
        var quote = '\0';
        var nesting = new Stack<char>();
        for (var i = start; i < end; i++)
        {
            var c = text[i];
            if (escaped)
            {
                sb.Append(c);
                escaped = false;
                continue;
            }

            if (c == '\\' && (quoted || (nesting.Count == 0 && i + 1 < end && text[i + 1] is '\'' or '"')))
            {
                escaped = true;
                if (nesting.Count > 0)
                {
                    sb.Append(c);
                }

                continue;
            }

            if (c is '\'' or '"')
            {
                if (quoted && c == quote)
                {
                    quoted = false;
                    if (nesting.Count == 0)
                    {
                        continue;
                    }
                }
                else if (!quoted)
                {
                    quoted = true;
                    quote = c;
                    if (nesting.Count == 0)
                    {
                        continue;
                    }
                }
            }

            if (!quoted && nesting.Count > 0 && c == nesting.Peek())
            {
                nesting.Pop();
            }

            if (!quoted && scopes && c is '[' or '{' or '(')
            {
                nesting.Push(c == '[' ? ']' : c == '{' ? '}' : ')');
            }

            sb.Append(c);
        }

        return sb.ToString();
    }
}
