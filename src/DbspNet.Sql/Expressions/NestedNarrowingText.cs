// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using DbspNet.Sql.Plan;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// Reads <see cref="ResolvedCast.NestedNarrowing"/>, the range checks inside a cast to a LIST or a STRUCT (2026-12-21):
/// <c>[e]</c> a list whose element's check is <c>e</c>, <c>{f1,f2}</c> a struct's fields', a number a scalar's
/// <see cref="ResolvedCast.NarrowIntegerBits"/>. A part of null has no check.
/// </summary>
internal static class NestedNarrowingText
{
    /// <summary>The part of a list's element, or null.</summary>
    public static string? Element(string? narrowing) =>
        narrowing is ['[', .., ']'] ? narrowing[1..^1] : null;

    /// <summary>The part of a struct's field <paramref name="index"/> (in the target's order), or null.</summary>
    public static string? Field(string? narrowing, int index)
    {
        if (narrowing is not ['{', .., '}'])
        {
            return null;
        }

        var depth = 0;
        var field = 0;
        var start = 1;
        for (var i = 1; i < narrowing.Length - 1; i++)
        {
            switch (narrowing[i])
            {
                case '[' or '{':
                    depth++;
                    break;
                case ']' or '}':
                    depth--;
                    break;
                case ',' when depth == 0:
                    if (field == index)
                    {
                        return narrowing[start..i];
                    }

                    field++;
                    start = i + 1;
                    break;
            }
        }

        return field == index ? narrowing[start..^1] : null;
    }

    /// <summary>The <see cref="ResolvedCast.NarrowIntegerBits"/> of a scalar part, 0 for a nested or a missing one.</summary>
    public static int Bits(string? part) =>
        part is null or ['[', ..] or ['{', ..] ? 0 : int.Parse(part, CultureInfo.InvariantCulture);

    /// <summary>The <see cref="ResolvedCast.NestedNarrowing"/> of a nested part, null for a scalar one or one without
    /// a check.</summary>
    public static string? Nested(string? part) =>
        part is ['[', ..] or ['{', ..] && part.Any(c => c is >= '1' and <= '9') ? part : null;
}
