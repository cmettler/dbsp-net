// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Trampoline;
using DbspNet.Sql.Expressions;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Plan;

namespace DbspNet.Sql.Compiler;

/// <summary>
/// Compiles the runs of a trampoline (docs/design-trampoline.md, Runs) to a loop over local variables, one per column
/// of the rows in flight: a round of a row then builds no row and boxes no value but for what it leaves behind.
/// </summary>
/// <remarks>
/// What <see cref="TypedExpressionCompiler"/> does not know, it declines; the interpreted runs do the same.
/// </remarks>
internal static class TrampolineBurstCompiler
{
    private static readonly MethodInfo Column = typeof(StructuralRow).GetProperty("Item")!.GetMethod!;
    private static readonly MethodInfo Adopt = typeof(IRowCodec<StructuralRow>).GetMethod(nameof(IRowCodec<StructuralRow>.AdoptRow))!;
    private static readonly MethodInfo Result = typeof(ITrampolineGives<StructuralRow>).GetMethod(nameof(ITrampolineGives<StructuralRow>.Result))!;
    private static readonly MethodInfo InFlight = typeof(ITrampolineGives<StructuralRow>).GetMethod(nameof(ITrampolineGives<StructuralRow>.InFlight))!;

    /// <summary>The loop, compiled when it is first asked for; null when an expression or a type is not supported.</summary>
    /// <param name="flight">The columns of the rows in flight.</param>
    /// <param name="branches">What each branch sends for a row in flight. A row is at one of them; the others send
    /// nothing for it.</param>
    /// <param name="goesOn">The chain from a row sent to the row in flight it becomes.</param>
    /// <param name="results">The chains from a row sent to the results it gives.</param>
    /// <param name="codec">Builds the rows that leave the loop.</param>
    public static Func<TrampolineBurst<StructuralRow>>? TryCompile(
        Schema flight,
        IReadOnlyList<TrampolineBranch> branches,
        LogicalPlan goesOn,
        IReadOnlyList<LogicalPlan> results,
        IRowCodec<StructuralRow> codec)
    {
        var loop = new Loop(codec);
        return loop.Build(flight, branches, goesOn, results) is { } lambda ? lambda.Compile : null;
    }

    private sealed class Loop(IRowCodec<StructuralRow> codec)
    {
        private readonly List<ParameterExpression> _locals = [];
        private bool _unsupported;

        public Expression<TrampolineBurst<StructuralRow>>? Build(
            Schema flight, IReadOnlyList<TrampolineBranch> branches, LogicalPlan goesOn, IReadOnlyList<LogicalPlan> results)
        {
            var sentSchema = goesOn is { } g ? Source(g) : flight;
            if (Locals(flight, "c") is not { } row || Locals(sentSchema, "s") is not { } sent)
            {
                return null;
            }

            var start = Expression.Parameter(typeof(StructuralRow), "start");
            var rounds = Expression.Parameter(typeof(int), "rounds");
            var gives = Expression.Parameter(typeof(ITrampolineGives<StructuralRow>), "gives");
            var end = Expression.Label(typeof(StructuralRow), "end");
            var next = Expression.Label("next");
            var gone = Expression.Return(end, Expression.Constant(null, typeof(StructuralRow)));

            var round = new List<Expression>
            {
                Expression.IfThen(
                    Expression.LessThan(Expression.PreDecrementAssign(rounds), Expression.Constant(0)),
                    Expression.Return(end, Row(flight, row))),
            };

            // What becomes of a row sent.
            BlockExpression Arrive(Func<ParameterExpression[], Expression> on) => Expression.Block(
            [
                .. results.Select((r, i) => Chain(
                    r, sentSchema, sent, last => Expression.Call(gives, Result, Expression.Constant(i), Row(r.Schema, last)))),
                Chain(goesOn, sentSchema, sent, on),
            ]);

            // Branches of one row share the code behind them; one of several has it after each, and the first row that goes
            // on waits for the others.
            var one = branches.Where(b => !b.Forks).ToList();
            if (one.Count > 0)
            {
                var arrived = Expression.Label("arrived");
                var others = Expression.Label("others");
                round.AddRange(one.Select(b => Chain(b.Steps, flight, row, last => Expression.Block(Assign(sent, last), Expression.Goto(arrived)))));
                round.Add(Expression.Goto(others));
                round.Add(Expression.Label(arrived));
                round.Add(Arrive(last => Expression.Block(Assign(row, last), Expression.Goto(next))));
                round.Add(gone);
                round.Add(Expression.Label(others));
            }

            if (one.Count < branches.Count && Locals(flight, "n") is { } first)
            {
                var goes = Expression.Variable(typeof(bool), "goes");
                _locals.Add(goes);
                round.Add(Expression.Assign(goes, Expression.Constant(false)));
                round.AddRange(branches.Where(b => b.Forks).Select(b => Ways(b, flight, row, last => Expression.Block(
                    Assign(sent, last),
                    Arrive(on => Expression.IfThenElse(
                        goes,
                        Expression.Call(gives, InFlight, Row(flight, on), rounds),
                        Expression.Block(Expression.Assign(goes, Expression.Constant(true)), Assign(first, on))))))));
                round.Add(Expression.IfThen(goes, Expression.Block(Assign(row, first), Expression.Goto(next))));
            }

            round.Add(gone);
            if (_unsupported)
            {
                return null;
            }

            var body = new List<Expression>(row.Select((c, i) =>
                Expression.Assign(c, Expression.Convert(Expression.Call(start, Column, Expression.Constant(i)), c.Type))))
            {
                Expression.Loop(Expression.Block(round), null, next),
                Expression.Label(end, Expression.Constant(null, typeof(StructuralRow))),
            };
            return Expression.Lambda<TrampolineBurst<StructuralRow>>(
                Expression.Block(typeof(StructuralRow), _locals, body), start, rounds, gives);
        }

        // A branch over the columns `from` of a row, and what is done with each row it sends.
        private Expression Ways(TrampolineBranch branch, Schema schema, ParameterExpression[] from, Func<ParameterExpression[], Expression> then) =>
            Chain(branch.Steps, schema, from, row => branch.Forks
                ? Expression.Block(branch.Next.Select(way => Ways(way, branch.Steps.Schema, row, then)))
                : then(row));

        private static Schema Source(LogicalPlan chain) => chain switch
        {
            FilterPlan f => Source(f.Input),
            ProjectPlan p => Source(p.Input),
            _ => chain.Schema,
        };

        // A chain over the columns `from` of a row, and what is done with the row that comes out of it.
        private Expression Chain(LogicalPlan plan, Schema schema, ParameterExpression[] from, Func<ParameterExpression[], Expression> then)
        {
            switch (plan)
            {
                case FilterPlan f:
                    return Chain(f.Input, schema, from, row => Value(f.Predicate, f.Input.Schema, row) is { } holds
                        ? Expression.IfThen(holds.Type == typeof(bool) ? holds : Expression.Call(holds, "GetValueOrDefault", null), then(row))
                        : Expression.Empty());

                case ProjectPlan p:
                    return Chain(p.Input, schema, from, row =>
                    {
                        if (Locals(p.Schema, "t") is not { } to)
                        {
                            return Expression.Empty();
                        }

                        var assigned = new List<Expression>();
                        for (var i = 0; i < to.Length; i++)
                        {
                            if (Value(p.Projections[i].Expression, p.Input.Schema, row) is not { } value
                                || (TypedExpressionCompiler.IsNullable(value.Type) && !TypedExpressionCompiler.IsNullable(to[i].Type) && to[i].Type.IsValueType))
                            {
                                _unsupported = true;
                                return Expression.Empty();
                            }

                            assigned.Add(Expression.Assign(to[i], value.Type == to[i].Type ? value : Expression.Convert(value, to[i].Type)));
                        }

                        assigned.Add(then(to));
                        return Expression.Block(assigned);
                    });

                default:
                    return then(from);
            }
        }

        private Expression? Value(ResolvedExpression expression, Schema schema, ParameterExpression[] row)
        {
            if (TypedRowEmitter.EmitRowType(schema) is { } type)
            {
                var whole = Expression.Parameter(type, "row");
                if (TypedExpressionCompiler.TryBuildInto(expression, whole) is { } built)
                {
                    return new Columns(whole, row).Visit(built);
                }
            }

            _unsupported = true;
            return null;
        }

        private ParameterExpression[]? Locals(Schema schema, string name)
        {
            if (TypedRowEmitter.EmitRowType(schema) is not { } type)
            {
                _unsupported = true;
                return null;
            }

            var locals = new ParameterExpression[schema.Count];
            for (var i = 0; i < locals.Length; i++)
            {
                locals[i] = Expression.Variable(type.GetField("F" + i)!.FieldType, name + i);
            }

            _locals.AddRange(locals);
            return locals;
        }

        private static BlockExpression Assign(ParameterExpression[] to, ParameterExpression[] from) =>
            Expression.Block(to.Select((t, i) => Expression.Assign(t, from[i].Type == t.Type ? from[i] : Expression.Convert(from[i], t.Type))));

        private MethodCallExpression Row(Schema schema, ParameterExpression[] columns) => Expression.Call(
            Expression.Constant(codec, typeof(IRowCodec<StructuralRow>)),
            Adopt,
            Expression.Constant(schema),
            Expression.NewArrayInit(typeof(object), columns.Select(c => Expression.Convert(c, typeof(object)))));
    }

    // The columns of a row held in variables of their own.
    private sealed class Columns(ParameterExpression whole, ParameterExpression[] row) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node) =>
            node.Expression == whole ? row[int.Parse(node.Member.Name.AsSpan(1), System.Globalization.CultureInfo.InvariantCulture)] : base.VisitMember(node);
    }
}
