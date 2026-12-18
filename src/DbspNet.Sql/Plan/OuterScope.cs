// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections.Generic;

namespace DbspNet.Sql.Plan;

/// <summary>
/// The columns a subquery sees outside itself: those of the query it is nested in (<see cref="Local"/>: that
/// query's FROM items, and the hidden columns laid on them so far), then what that query sees outside itself
/// (<see cref="Parent"/>), and so on out. A name the subquery does not bind itself is looked up level by level,
/// the nearest first, so a nearer name hides a farther one, as in SQL.
/// </summary>
/// <remarks>
/// A <see cref="ResolvedCorrelationRef"/> indexes <see cref="Columns"/>: all levels laid end to end, the nearest
/// first. To the query that made the scope, an index below <see cref="Local"/>'s count is a column of its own and
/// any other index one of its own correlation references (<see cref="Value"/>). So a subquery reads any level out,
/// and decorrelating it against the query that made the scope leaves each read of a farther level as a
/// correlation reference of that query, one level nearer the top, where the next decorrelation takes it.
/// </remarks>
internal sealed class OuterScope
{
    public OuterScope(Schema local, OuterScope? parent, Schema? ungrouped = null)
    {
        Local = local;
        Parent = parent;
        Ungrouped = ungrouped;
        Columns = parent is null ? local : local.Concat(parent.Columns);
    }

    /// <summary>The columns of the query the subquery is nested in.</summary>
    public Schema Local { get; }

    /// <summary>
    /// For a subquery in the select list or HAVING of a query that aggregates: that query's columns before the
    /// aggregation (<see cref="Local"/> holds its groups' keys and aggregates). A name only they bind is an error, as
    /// any column outside GROUP BY and the aggregates; it does not reach a level further out.
    /// </summary>
    public Schema? Ungrouped { get; }

    /// <summary>What that query sees outside itself, or null at the top.</summary>
    public OuterScope? Parent { get; }

    /// <summary>Every level's columns end to end, the nearest first: what a correlation reference indexes.</summary>
    public Schema Columns { get; }

    /// <summary>The levels, the nearest first, each with the index its first column has in <see cref="Columns"/>.</summary>
    public IEnumerable<(int Start, OuterScope Level)> Levels()
    {
        var start = 0;
        for (var level = this; level is not null; level = level.Parent)
        {
            yield return (start, level);
            start += level.Local.Count;
        }
    }

    /// <summary>
    /// The column of <see cref="Columns"/> at <paramref name="index"/> as the query that made the scope reads it:
    /// a column of its own, or a correlation reference to what it sees outside itself.
    /// </summary>
    public ResolvedExpression Value(int index) => index < Local.Count
        ? new ResolvedColumn(index, Local[index].Type)
        : new ResolvedCorrelationRef(index - Local.Count, Columns[index].Type);
}
