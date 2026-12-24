// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using DbspNet.Core.IO;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Compiler;

/// <summary>
/// A number for what a plan computes: the same for the same query in every process, and another one, but for a collision, when
/// anything changes that a row can tell, be it a constant (docs/design-trampoline.md, Checkpoints).
/// </summary>
/// <remarks>
/// Every public property of a plan and of its expressions counts, found by reflection, so that none added later is forgotten. Not
/// the names of columns and CTEs, by which nothing is found any more once a query is resolved. A plan that is there twice, or that
/// leads back into itself through a loop, is written once and then named by its number.
/// </remarks>
internal sealed class PlanDigest
{
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> PropertiesOf = new();

    private readonly StringBuilder _text = new();
    private readonly Dictionary<object, int> _written = new(ReferenceEqualityComparer.Instance);

    private PlanDigest()
    {
    }

    /// <summary>The digest of <paramref name="parts"/>, in their order: plans, and what else matters.</summary>
    public static string Of(params IEnumerable<object?> parts)
    {
        var digest = new PlanDigest();
        foreach (var part in parts)
        {
            digest.Write(part);
        }

        return ContentChecksum.Of(Encoding.UTF8.GetBytes(digest._text.ToString())).ToString("x16", CultureInfo.InvariantCulture);
    }

    private void Write(object? value)
    {
        switch (value)
        {
            case null:
                _text.Append('~');
                break;
            case string s:
                _text.Append(CultureInfo.InvariantCulture, $"'{s.Length}:{s}");
                break;
            case double or float:
                // Each NaN and either zero for itself.
                _text.Append(CultureInfo.InvariantCulture, $"d{BitConverter.DoubleToInt64Bits(Convert.ToDouble(value, CultureInfo.InvariantCulture))}");
                break;
            case Utf8String text:
                // By its bytes, which need not be text.
                Write(text.Memory);
                break;
            case ReadOnlyMemory<byte> bytes:
                _text.Append(CultureInfo.InvariantCulture, $"x{Convert.ToHexString(bytes.Span)},");
                break;
            case Type:
                // The .NET type of a SQL type, which follows from it.
                break;
            case Enum or bool or char:
                _text.Append(value).Append(',');
                break;
            case CteRef c:
                WriteOnce(c, () => Write(c.Plan));
                break;
            case SchemaColumn c:
                Write(c.Type);
                Write(c.Lateness);
                break;
            case ProjectionItem p:
                Write(p.Expression);
                break;
            case DateTime or DateTimeOffset or DateOnly or TimeOnly:
                // In full: by itself such a value leaves out the parts of a second.
                _text.Append(CultureInfo.InvariantCulture, $"{value.GetType().Name} {value:O},");
                break;
            case IFormattable f:
                _text.Append(value.GetType().Name).Append(' ').Append(f.ToString(null, CultureInfo.InvariantCulture)).Append(',');
                break;
            case IDictionary d:
                WriteAll(d.Keys.Cast<object>().OrderBy(k => Convert.ToString(k, CultureInfo.InvariantCulture), StringComparer.Ordinal).SelectMany(k => new[] { k, d[k] }));
                break;
            case IEnumerable e:
                WriteAll(e.Cast<object?>());
                break;
            case LogicalPlan or RecursiveLoop:
                WriteOnce(value, () => WriteProperties(value));
                break;
            default:
                if (value.GetType().Assembly == typeof(LogicalPlan).Assembly || value.GetType().Assembly == typeof(ContentChecksum).Assembly)
                {
                    WriteProperties(value);
                }
                else
                {
                    // A value of a type that is not ours, as a DECIMAL's.
                    Write(value.ToString());
                }

                break;
        }
    }

    private void WriteAll(IEnumerable<object?> items)
    {
        _text.Append('[');
        foreach (var item in items)
        {
            Write(item);
        }

        _text.Append(']');
    }

    private void WriteOnce(object value, Action write)
    {
        if (_written.TryGetValue(value, out var at))
        {
            _text.Append(CultureInfo.InvariantCulture, $"#{at},");
            return;
        }

        _written.Add(value, _written.Count);
        write();
    }

    private void WriteProperties(object value)
    {
        var type = value.GetType();
        _text.Append(type.Name).Append('(');
        foreach (var property in PropertiesOf.GetOrAdd(type, static t => [.. t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0).OrderBy(p => p.Name, StringComparer.Ordinal)]))
        {
            Write(property.GetValue(value));
        }

        _text.Append(')');
    }
}
