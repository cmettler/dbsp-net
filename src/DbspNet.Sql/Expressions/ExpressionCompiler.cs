// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;
using BinOp = DbspNet.Sql.Parser.Ast.BinaryOperator;
using UnOp = DbspNet.Sql.Parser.Ast.UnaryOperator;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// Compiles a resolved scalar expression to a <see cref="Func{T, TResult}"/>
/// that takes a positional <c>object?[]</c> row and returns the expression's
/// value (with SQL NULL represented as <c>null</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>NULL semantics.</b> Arithmetic and comparison operators propagate NULL
/// (any NULL operand → NULL result). Boolean <c>AND</c>/<c>OR</c>/<c>NOT</c>
/// follow SQL three-valued logic via <see cref="ThreeValuedLogic"/>.
/// <c>IS [NOT] NULL</c> always returns a definite TRUE/FALSE.
/// </para>
/// <para>
/// <b>Row layout.</b> Each row is an <c>object?[]</c> whose entries are
/// either <c>null</c> (SQL NULL) or a boxed CLR value whose runtime type
/// matches the resolver-assigned <see cref="SqlType"/> for that column.
/// The compiler unboxes by the <i>resolved</i> type, so a mismatch between
/// a row's actual boxed CLR type and its declared SQL type is a caller bug.
/// </para>
/// </remarks>
public static class ExpressionCompiler
{
    private static readonly MethodInfo AndMethod =
        typeof(ThreeValuedLogic).GetMethod(nameof(ThreeValuedLogic.And))!;
    private static readonly MethodInfo OrMethod =
        typeof(ThreeValuedLogic).GetMethod(nameof(ThreeValuedLogic.Or))!;
    private static readonly MethodInfo NotMethod =
        typeof(ThreeValuedLogic).GetMethod(nameof(ThreeValuedLogic.Not))!;
    private static readonly MethodInfo StringCompareOrdinalMethod =
        typeof(string).GetMethod(nameof(string.CompareOrdinal), [typeof(string), typeof(string)])!;

    private static readonly ConstantExpression NullObject =
        Expression.Constant(null, typeof(object));

    private static readonly MethodInfo RowIndexer =
        typeof(IReadOnlyList<object?>).GetProperty("Item")!.GetGetMethod()!;

    public static Func<IReadOnlyList<object?>, object?> CompileScalar(ResolvedExpression expr) =>
        BuildLambda(expr).Compile();

    /// <summary>The expression tree <see cref="CompileScalar"/> compiles (tests measure its size).</summary>
    internal static Expression<Func<IReadOnlyList<object?>, object?>> BuildLambda(ResolvedExpression expr)
    {
        ArgumentNullException.ThrowIfNull(expr);
        var row = Expression.Parameter(typeof(IReadOnlyList<object?>), "row");
        var body = Build(expr, new Scope(row));
        return Expression.Lambda<Func<IReadOnlyList<object?>, object?>>(body, row);
    }

    /// <summary>
    /// Compile a boolean expression for use at the edge of a WHERE / HAVING /
    /// JOIN ON pipeline: NULL coerces to FALSE, so the predicate is always
    /// a definite <c>bool</c>.
    /// </summary>
    public static Func<IReadOnlyList<object?>, bool> CompilePredicate(ResolvedExpression expr) =>
        CompilePredicate(expr, CompileScalar);

    /// <summary><see cref="CompilePredicate(ResolvedExpression)"/> over the scalar function <paramref name="compile"/>
    /// gives (the batch evaluator's, which keeps what it compiled).</summary>
    internal static Func<IReadOnlyList<object?>, bool> CompilePredicate(
        ResolvedExpression expr, Func<ResolvedExpression, Func<IReadOnlyList<object?>, object?>> compile)
    {
        ArgumentNullException.ThrowIfNull(expr);
        if (expr.Type is not SqlBooleanType)
        {
            throw new InvalidOperationException($"predicate must be BOOLEAN, got {expr.Type.Display}");
        }

        var f = compile(expr);
        return row => f(row) is bool b && b;
    }

    // ---- Expression-tree construction ----

    /// <summary>
    /// Bind <paramref name="operands"/> to locals, in order, and build <paramref name="body"/> over the
    /// locals. A builder that reads an operand twice (its NULL test, then its value) must read a local:
    /// an expression tree is emitted once per reference, so a reused operand doubles the code, and its
    /// evaluation, at every level of nesting. Nested arithmetic over CASE and NULLIF from the
    /// sqllogictest corpus overflowed the stack that way. A constant or a parameter is read as it is.
    /// Every operand is evaluated, left to right, as in the typed compiler's
    /// <c>TypedExpressionCompiler.PropagateBinary</c> and in Feldera's generated code.
    /// </summary>
    internal static Expression Once(Expression[] operands, Func<Expression[], Expression> body)
    {
        var refs = new Expression[operands.Length];
        var locals = new List<ParameterExpression>();
        var steps = new List<Expression>();
        for (var i = 0; i < operands.Length; i++)
        {
            if (operands[i] is ConstantExpression or ParameterExpression)
            {
                refs[i] = operands[i];
                continue;
            }

            var local = Expression.Variable(operands[i].Type, "v" + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            locals.Add(local);
            steps.Add(Expression.Assign(local, operands[i]));
            refs[i] = local;
        }

        var result = body(refs);
        if (locals.Count == 0)
        {
            return result;
        }

        steps.Add(result);
        return Expression.Block(result.Type, locals, steps);
    }

    /// <summary>One operand: <see cref="Once(Expression[], Func{Expression[], Expression})"/>.</summary>
    internal static Expression Once(Expression operand, Func<Expression, Expression> body) =>
        Once([operand], o => body(o[0]));

    private static Expression Build(ResolvedExpression expr, Scope scope) => expr switch
    {
        ResolvedLiteral lit => BuildLiteral(lit),
        ResolvedColumn col => BuildColumn(col, scope),
        ResolvedUnary un => BuildUnary(un, scope),
        ResolvedBinary bin => BuildBinary(bin, scope),
        ResolvedIsNull isn => BuildIsNull(isn, scope),
        ResolvedCast cast => BuildCast(cast, scope),
        ResolvedFunctionCall fn => BuildFunction(fn, scope),
        ResolvedInList il => BuildInList(il, scope),
        ResolvedCaseWhen ce => BuildCaseWhen(ce, scope),
        ResolvedLambda lambda => BuildLambdaValue(lambda, scope),
        ResolvedLambdaParameter p => scope.Parameter(p.Depth, p.Index),
        ResolvedCorrelationRef => throw new InvalidOperationException(
            "internal: ResolvedCorrelationRef reached ExpressionCompiler — " +
            "decorrelator should have rewritten every correlation reference"),
        _ => throw new InvalidOperationException($"unsupported expression: {expr.GetType().Name}"),
    };

    /// <summary>
    /// What an expression is built against: the row, and the parameters of each lambda around it
    /// (docs/design-lambdas.md), the innermost first. A lambda's body is built in a scope of its own parameters
    /// whose outer scope is the lambda's, so it reads the row and every parameter around it as a closure does.
    /// </summary>
    private sealed class Scope(ParameterExpression row, ParameterExpression[]? parameters = null, Scope? outer = null)
    {
        private readonly ParameterExpression[]? _parameters = parameters;
        private readonly Scope? _outer = outer;

        public ParameterExpression Row => row;

        public Scope Enter(ParameterExpression[] lambdaParameters) => new(row, lambdaParameters, this);

        /// <summary>The parameter <paramref name="index"/> of the lambda <paramref name="depth"/> levels out.</summary>
        public ParameterExpression Parameter(int depth, int index)
        {
            var scope = this;
            for (var d = 0; d < depth; d++)
            {
                scope = scope._outer ?? throw new InvalidOperationException("internal: a lambda parameter outside its lambda");
            }

            return scope._parameters?[index] ?? throw new InvalidOperationException("internal: a lambda parameter outside its lambda");
        }
    }

    /// <summary>
    /// A lambda as a delegate over its boxed parameters, <c>Func&lt;object?, …, object?&gt;</c>: an argument for
    /// the lambda function that takes it (<see cref="LambdaFunctions"/>), which calls it for each element.
    /// </summary>
    private static Expression BuildLambdaValue(ResolvedLambda lambda, Scope scope)
    {
        var parameters = new ParameterExpression[lambda.Parameters.Count];
        for (var i = 0; i < parameters.Length; i++)
        {
            parameters[i] = Expression.Parameter(typeof(object), "p" + i.ToString(CultureInfo.InvariantCulture));
        }

        var body = Build(lambda.Body, scope.Enter(parameters));
        if (body.Type != typeof(object))
        {
            body = Expression.Convert(body, typeof(object));
        }

        return Expression.Lambda(Expression.GetFuncType([.. parameters.Select(_ => typeof(object)), typeof(object)]), body, parameters);
    }

    private static readonly MethodInfo InListEvaluateMethod =
        typeof(InListRuntime).GetMethod(nameof(InListRuntime.Evaluate))!;

    private static Expression BuildInList(ResolvedInList il, Scope scope)
    {
        // Each value is evaluated up front and packed into an object?[].
        // The runtime helper does the search iteratively, so the C# stack
        // and the Linq.Expression tree both stay shallow regardless of N.
        var probeExpr = Build(il.Probe, scope);
        var valueExprs = new Expression[il.Values.Count];
        for (var i = 0; i < il.Values.Count; i++)
        {
            valueExprs[i] = Build(il.Values[i], scope);
        }

        var valuesArr = Expression.NewArrayInit(typeof(object), valueExprs);
        return Expression.Call(
            InListEvaluateMethod,
            probeExpr,
            valuesArr,
            Expression.Constant(il.IsNegated));
    }

    private static readonly MethodInfo CaseConditionIsTrueMethod =
        typeof(CaseRuntime).GetMethod(nameof(CaseRuntime.ConditionIsTrue))!;

    private static Expression BuildCaseWhen(ResolvedCaseWhen ce, Scope scope)
    {
        // Right-to-left fold into a nested conditional. Lazy by construction:
        // a non-taken arm's result subexpression sits in the false branch and
        // is never evaluated. An arm is taken iff its condition is a definite
        // TRUE (NULL / FALSE fall through — SQL three-valued semantics). Each
        // result has already been cast to the common type by the resolver, so
        // every branch of the conditional is typeof(object).
        Expression result = ce.ElseResult is null ? NullObject : Build(ce.ElseResult, scope);
        for (var i = ce.Whens.Count - 1; i >= 0; i--)
        {
            var cond = Build(ce.Whens[i].Condition, scope);
            var taken = Expression.Call(CaseConditionIsTrueMethod, cond);
            var branch = Build(ce.Whens[i].Result, scope);
            result = Expression.Condition(taken, branch, result);
        }

        return result;
    }

    private static Expression BuildLiteral(ResolvedLiteral lit)
    {
        if (lit.Value is null)
        {
            return NullObject;
        }

        return Expression.Constant(lit.Value, typeof(object));
    }

    private static Expression BuildColumn(ResolvedColumn col, Scope scope)
    {
        // row[col.Index] through the IReadOnlyList<object?> indexer.
        return Expression.Call(scope.Row, RowIndexer, Expression.Constant(col.Index));
    }

    private static Expression BuildIsNull(ResolvedIsNull isn, Scope scope)
    {
        var inner = Build(isn.Operand, scope);
        Expression test = Expression.Equal(inner, NullObject);
        if (isn.Negated)
        {
            test = Expression.Not(test);
        }

        return Expression.Convert(test, typeof(object));
    }

    private static Expression BuildUnary(ResolvedUnary un, Scope scope) =>
        Once(Build(un.Operand, scope), operand => BuildUnaryOver(un, operand));

    private static Expression BuildUnaryOver(ResolvedUnary un, Expression operand)
    {
        if (un.Operator == UnOp.Not)
        {
            var asBool = Expression.TypeAs(operand, typeof(bool?));
            var result = Expression.Call(NotMethod, asBool);
            return Expression.Convert(result, typeof(object));
        }

        // Unary negate on numeric.
        var clr = ClrOf(un.Type);
        var isNull = Expression.Equal(operand, NullObject);
        var unboxed = Expression.Convert(operand, clr);
        // Decimal128 has no unary minus operator, and Int128's wraps: negate through the runtime helpers.
        var neg = clr == typeof(Clast.DatabaseDecimal.Values.Decimal128)
            ? (Expression)Expression.Call(typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.Negate))!, unboxed)
            : clr == typeof(Int128)
                ? Expression.Call(typeof(HugeintRuntime).GetMethod(nameof(HugeintRuntime.Negate))!, unboxed)
                : Expression.NegateChecked(unboxed);
        return Expression.Condition(isNull, NullObject, Expression.Convert(neg, typeof(object)));
    }

    private static Expression BuildBinary(ResolvedBinary bin, Scope scope)
    {
        var l = Build(bin.Left, scope);
        var r = Build(bin.Right, scope);
        if (bin.NullOnArithmeticError)
        {
            // DIV_NULL: the operands are evaluated (Once) outside the handler.
            return Once([l, r], o => Expression.TryCatch(
                Expression.Convert(BuildBinaryOver(bin, o[0], o[1]), typeof(object)),
                Expression.Catch(typeof(ArithmeticException), NullObject)));
        }

        return bin.Operator is BinOp.And or BinOp.Or
            ? BuildBinaryOver(bin, l, r)
            : Once([l, r], o => BuildBinaryOver(bin, o[0], o[1]));
    }

    private static Expression BuildBinaryOver(ResolvedBinary bin, Expression l, Expression r)
    {
        switch (bin.Operator)
        {
            case BinOp.And:
                if (!RightMayRaise(bin))
                {
                    return Call3VL(AndMethod, l, r);
                }

                return ShortCircuit3VL(AndMethod, l, r, decides: false);
            case BinOp.Or:
                if (!RightMayRaise(bin))
                {
                    return Call3VL(OrMethod, l, r);
                }

                return ShortCircuit3VL(OrMethod, l, r, decides: true);
            case BinOp.Add:
            case BinOp.Subtract:
            case BinOp.Multiply:
            case BinOp.Divide:
            case BinOp.Modulo:
                if (IsTemporalOrInterval(bin.Left.Type) || IsTemporalOrInterval(bin.Right.Type))
                {
                    return BuildTemporalArith(bin, l, r);
                }

                return NullPropagatingNumericOp(
                    bin.Operator, l, r, bin.Left.Type, bin.Right.Type, bin.Type, bin.DecimalDivisionTowardZero, bin.DuckDbDivision);
            case BinOp.Equal:
            case BinOp.NotEqual:
            case BinOp.Less:
            case BinOp.LessEqual:
            case BinOp.Greater:
            case BinOp.GreaterEqual:
                return NullPropagatingCompareOp(
                    bin.Operator, l, r, bin.Left.Type, bin.Right.Type);
            default:
                throw new InvalidOperationException($"unhandled binary operator {bin.Operator}");
        }
    }

    /// <summary>
    /// DuckDB's <c>//</c> (a <see cref="BinOp.Divide"/>) or <c>%</c> of two operands of one type (INTEGER, BIGINT,
    /// HUGEINT, REAL or DOUBLE), unboxed, through <see cref="DuckDbDivision"/>; <paramref name="expression"/> is the
    /// text its division-by-zero error names. Shared by both compilers.
    /// </summary>
    internal static Expression DuckDbDivisionCall(BinOp op, Expression l, Expression r, string expression) =>
        Expression.Call(
            typeof(DuckDbDivision).GetMethod(
                op == BinOp.Divide ? nameof(DuckDbDivision.Divide) : nameof(DuckDbDivision.Remainder),
                [l.Type, r.Type, typeof(string)])
                ?? throw new InvalidOperationException($"DuckDB's {op} of {l.Type.Name}"),
            l,
            r,
            Expression.Constant(expression));

    /// <summary>
    /// A DOUBLE/REAL divisor with -0.0 mapped to +0.0 (<see cref="SqlCasts.CanonicalZero(double)"/>),
    /// so <c>1/x</c> is +Infinity for both zeros. Row equality makes the two zeros one value and a
    /// Z-set keeps whichever it saw first, so a quotient that told them apart would depend on
    /// arrival order (#23). Integer divisors are returned unchanged. Shared by both compilers.
    /// </summary>
    internal static Expression CanonicalDivisor(Expression divisor) =>
        divisor.Type == typeof(double) || divisor.Type == typeof(float)
            ? Expression.Call(typeof(SqlCasts).GetMethod(nameof(SqlCasts.CanonicalZero), new[] { divisor.Type })!, divisor)
            : divisor;

    /// <summary>
    /// Whether the right operand of an AND or an OR may raise a data error (<see cref="Optimizer.PlanOptimizer.MayRaise"/>),
    /// so that it is read only where the left does not decide the result (<see cref="ShortCircuit3VL"/>). One that cannot
    /// raise gives the same result read always, and the plain call (<see cref="Call3VL"/>) is less code: a local and a
    /// branch per AND and OR made a predicate of hundreds of them (sqllogictest's) about 1.5 times as slow to JIT. Both
    /// compilers ask this.
    /// </summary>
    internal static bool RightMayRaise(ResolvedBinary bin) => Optimizer.PlanOptimizer.MayRaise(bin.Right);

    /// <summary>
    /// AND (<paramref name="decides"/> FALSE) or OR (TRUE) in three-valued logic, the right operand evaluated only where
    /// the left does not decide the result, as DuckDB evaluates it: a guard on the left keeps an error on the right from
    /// being raised (<c>len(l) &gt; 0 AND list_reduce(l, …) &gt; 0</c>). The typed compiler does the same.
    /// </summary>
    private static Expression ShortCircuit3VL(MethodInfo method, Expression l, Expression r, bool decides) =>
        Once(Expression.TypeAs(l, typeof(bool?)), left => Expression.Condition(
            Expression.Equal(left, Expression.Constant(decides, typeof(bool?))),
            Expression.Constant(decides, typeof(object)),
            Expression.Convert(Expression.Call(method, left, Expression.TypeAs(r, typeof(bool?))), typeof(object))));

    private static Expression Call3VL(MethodInfo method, Expression l, Expression r)
    {
        var lQ = Expression.TypeAs(l, typeof(bool?));
        var rQ = Expression.TypeAs(r, typeof(bool?));
        var call = Expression.Call(method, lQ, rQ);
        return Expression.Convert(call, typeof(object));
    }

    private static Expression NullPropagatingNumericOp(
        BinOp op, Expression l, Expression r,
        SqlType leftType, SqlType rightType, SqlType resultType, bool decimalDivisionTowardZero, string? duckDbDivision)
    {
        var isNull = Expression.OrElse(
            Expression.Equal(l, NullObject),
            Expression.Equal(r, NullObject));

        Expression compute;
        if (op == BinOp.Modulo && resultType is SqlDecimalType && (leftType is SqlHugeintType || rightType is SqlHugeintType))
        {
            // A HUGEINT and a DECIMAL of scale 0 (Resolver.HugeintWithDecimal): exact in Int128, as DuckDB's, where
            // the decimal kernel would hold the HUGEINT to 38 digits.
            Expression IntegerOf(Expression e, SqlType t) => t is SqlHugeintType
                ? Expression.Convert(e, typeof(Int128))
                : Expression.PropertyOrField(Expression.Convert(e, typeof(Clast.DatabaseDecimal.Values.Decimal128)), nameof(Clast.DatabaseDecimal.Values.Decimal128.Mantissa));
            compute = duckDbDivision is null
                ? Expression.Call(
                    typeof(HugeintRuntime).GetMethod(nameof(HugeintRuntime.RemainderAsDecimal))!,
                    IntegerOf(l, leftType),
                    IntegerOf(r, rightType))
                : Expression.Call(
                    typeof(DuckDbDivision).GetMethod(nameof(DuckDbDivision.RemainderAsDecimal))!,
                    IntegerOf(l, leftType),
                    IntegerOf(r, rightType),
                    Expression.Constant(duckDbDivision));
        }
        else if (resultType is SqlDecimalType decResult)
        {
            // Decimal arithmetic dispatches to a kernel with operand and
            // result DecimalType baked in as constants. The kernel handles
            // cross-scale rescaling internally via ScaleHelper.
            compute = EmitDecimalBinaryOp(op, l, leftType, r, rightType, decResult, decimalDivisionTowardZero, duckDbDivision);
        }
        else if (duckDbDivision is not null)
        {
            // DuckDB's // and % (ResolvedBinary.DuckDbDivision): both operands have the result's type.
            var clr = resultType.ClrType;
            compute = DuckDbDivisionCall(op, Expression.Convert(l, clr), Expression.Convert(r, clr), duckDbDivision);
        }
        else if (resultType is SqlHugeintType)
        {
            // Int128's own operators wrap: HugeintRuntime raises DuckDB's overflow errors. Both operands have
            // been cast to HUGEINT by the resolver.
            var name = op switch
            {
                BinOp.Add => nameof(HugeintRuntime.Add),
                BinOp.Subtract => nameof(HugeintRuntime.Subtract),
                BinOp.Multiply => nameof(HugeintRuntime.Multiply),
                BinOp.Divide => nameof(HugeintRuntime.Divide),
                BinOp.Modulo => nameof(HugeintRuntime.Modulo),
                _ => throw new InvalidOperationException(),
            };
            compute = Expression.Call(
                typeof(HugeintRuntime).GetMethod(name)!,
                Expression.Convert(l, typeof(Int128)),
                Expression.Convert(r, typeof(Int128)));
        }
        else
        {
            var clr = ClrOf(resultType);
            var lv = Expression.Convert(l, clr);
            var rv = Expression.Convert(r, clr);
            compute = op switch
            {
                BinOp.Add => Expression.AddChecked(lv, rv),
                BinOp.Subtract => Expression.SubtractChecked(lv, rv),
                BinOp.Multiply => Expression.MultiplyChecked(lv, rv),
                BinOp.Divide => Expression.Divide(lv, CanonicalDivisor(rv)),
                BinOp.Modulo => Expression.Modulo(lv, rv),
                _ => throw new InvalidOperationException(),
            };
        }

        return Expression.Condition(
            isNull,
            NullObject,
            Expression.Convert(compute, typeof(object)));
    }

    /// <summary>
    /// Build a NULL-propagating date/time/interval arithmetic op. Operands are
    /// boxed <c>object</c>; the computed value is a temporal/interval struct
    /// re-boxed to <c>object</c>. Dispatch on the resolved operand types
    /// (which the resolver has already validated).
    /// </summary>
    private static Expression BuildTemporalArith(ResolvedBinary bin, Expression l, Expression r)
    {
        var isNull = Expression.OrElse(
            Expression.Equal(l, NullObject),
            Expression.Equal(r, NullObject));
        var compute = EmitTemporalCompute(bin.Operator, l, bin.Left.Type, r, bin.Right.Type, bin.Type, bin.DuckDbDivision);
        return Expression.Condition(isNull, NullObject, Expression.Convert(compute, typeof(object)));
    }

    private static Expression EmitTemporalCompute(
        BinOp op, Expression l, SqlType lt, Expression r, SqlType rt, SqlType result, string? duckDbDivision)
    {
        var lInterval = lt is SqlIntervalType;
        var rInterval = rt is SqlIntervalType;
        var lTemporal = lt is SqlDateType or SqlTimeType or SqlTimestampType;
        var rTemporal = rt is SqlDateType or SqlTimeType or SqlTimestampType;

        Expression Temporal(Expression e, SqlType t) => Expression.Convert(e, ClrOf(t));
        Expression Iv(Expression e) => Expression.Convert(e, typeof(Interval));
        Expression ToDouble(Expression e, SqlType t) => t is SqlHugeintType
            ? Expression.Call(typeof(HugeintRuntime).GetMethod(nameof(HugeintRuntime.ToDouble))!, Expression.Convert(e, typeof(Int128)))
            : Expression.Convert(Expression.Convert(e, ClrOf(t)), typeof(double));

        // DuckDB's DATE arithmetic (SqlDialect.DuckDb), which the result type says: DATE ± INTERVAL a TIMESTAMP,
        // DATE ± INTEGER a DATE, DATE - DATE a BIGINT.
        if (TemporalArithmetic.DuckDbDateMethod(op, lt, rt, result) is { } duckDb)
        {
            var dateFirst = lt is SqlDateType;
            var (date, other, otherType) = dateFirst ? (l, r, rt) : (r, l, lt);
            return CallTemporal(
                duckDb, Expression.Convert(date, typeof(Date32)), otherType is SqlIntervalType ? Iv(other) : Expression.Convert(other, ClrOf(otherType)));
        }

        switch (op)
        {
            case BinOp.Add:
                if (lTemporal && rInterval) return AddTo(lt, Temporal(l, lt), Iv(r), sub: false);
                if (lInterval && rTemporal) return AddTo(rt, Temporal(r, rt), Iv(l), sub: false);
                if (lInterval && rInterval) return CallTemporal(nameof(TemporalArithmetic.AddIntervals), Iv(l), Iv(r));
                break;
            case BinOp.Subtract:
                if (lTemporal && rInterval) return AddTo(lt, Temporal(l, lt), Iv(r), sub: true);
                if (lTemporal && rTemporal) return Diff(lt, Temporal(l, lt), Temporal(r, rt));
                if (lInterval && rInterval) return CallTemporal(nameof(TemporalArithmetic.SubIntervals), Iv(l), Iv(r));
                break;
            case BinOp.Multiply:
                if (lInterval) return CallTemporal(nameof(TemporalArithmetic.MulInterval), Iv(l), ToDouble(r, rt));
                if (rInterval) return CallTemporal(nameof(TemporalArithmetic.MulInterval), Iv(r), ToDouble(l, lt));
                break;
            case BinOp.Divide:
                if (lInterval && duckDbDivision is not null) return DuckDbIntervalDivision(Iv(l), ToDouble(r, rt), duckDbDivision);
                if (lInterval) return CallTemporal(nameof(TemporalArithmetic.DivInterval), Iv(l), ToDouble(r, rt));
                break;
        }

        throw new InvalidOperationException(
            $"unsupported temporal arithmetic {lt.Display} {op} {rt.Display}");
    }

    private static Expression AddTo(SqlType temporal, Expression t, Expression iv, bool sub)
    {
        var name = temporal switch
        {
            SqlDateType => sub ? nameof(TemporalArithmetic.SubFromDate) : nameof(TemporalArithmetic.AddToDate),
            SqlTimeType => sub ? nameof(TemporalArithmetic.SubFromTime) : nameof(TemporalArithmetic.AddToTime),
            SqlTimestampType => sub ? nameof(TemporalArithmetic.SubFromTimestamp) : nameof(TemporalArithmetic.AddToTimestamp),
            _ => throw new InvalidOperationException(),
        };
        return CallTemporal(name, t, iv);
    }

    private static Expression Diff(SqlType temporal, Expression a, Expression b)
    {
        var name = temporal switch
        {
            SqlDateType => nameof(TemporalArithmetic.DiffDates),
            SqlTimeType => nameof(TemporalArithmetic.DiffTimes),
            SqlTimestampType => nameof(TemporalArithmetic.DiffTimestamps),
            _ => throw new InvalidOperationException(),
        };
        return CallTemporal(name, a, b);
    }

    private static Expression CallTemporal(string method, params Expression[] args) =>
        Expression.Call(typeof(TemporalArithmetic).GetMethod(method)!, args);

    /// <summary>DuckDB's INTERVAL / n (<see cref="DuckDbDivision.DivideInterval"/>). Shared by both compilers.</summary>
    internal static Expression DuckDbIntervalDivision(Expression interval, Expression divisor, string expression) =>
        Expression.Call(typeof(DuckDbDivision).GetMethod(nameof(DuckDbDivision.DivideInterval))!, interval, divisor, Expression.Constant(expression));

    /// <summary>
    /// Convert a boxed numeric operand expression to a typed
    /// <see cref="Clast.DatabaseDecimal.Values.Decimal128"/> expression, returning
    /// the operand's <see cref="Clast.DatabaseDecimal.DecimalType"/> for the
    /// kernel. Integer source types are promoted to scale-0 decimals (matches
    /// the resolver's <c>CombineDecimal</c> rule of treating INT as
    /// <c>DECIMAL(38, 0)</c>).
    /// </summary>
    private static (Expression Value, Clast.DatabaseDecimal.DecimalType Type) ToDecimalOperand(
        Expression boxedValue, SqlType srcType)
    {
        if (srcType is SqlDecimalType d)
        {
            var unboxed = Expression.Convert(boxedValue, typeof(Clast.DatabaseDecimal.Values.Decimal128));
            return (unboxed, Clast.DatabaseDecimal.DecimalType.Numeric(d.Precision, d.Scale));
        }

        if (srcType is SqlIntegerType)
        {
            var unboxed = Expression.Convert(boxedValue, typeof(int));
            var promote = Expression.Call(
                typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.FromInt32))!,
                unboxed);
            return (promote, Clast.DatabaseDecimal.DecimalType.Numeric(38, 0));
        }

        if (srcType is SqlBigintType)
        {
            var unboxed = Expression.Convert(boxedValue, typeof(long));
            var promote = Expression.Call(
                typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.FromInt64))!,
                unboxed);
            return (promote, Clast.DatabaseDecimal.DecimalType.Numeric(38, 0));
        }

        if (srcType is SqlHugeintType)
        {
            // Its mantissa as is: the kernel's result type check raises past 38 digits.
            var unboxed = Expression.Convert(boxedValue, typeof(Int128));
            var promote = Expression.Call(
                typeof(HugeintRuntime).GetMethod(nameof(HugeintRuntime.ToDecimal))!,
                unboxed);
            return (promote, Clast.DatabaseDecimal.DecimalType.Numeric(38, 0));
        }

        throw new InvalidOperationException(
            $"cannot promote {srcType.Display} to Decimal128 in arithmetic context");
    }

    private static Expression EmitDecimalBinaryOp(
        BinOp op, Expression l, SqlType leftType, Expression r, SqlType rightType,
        SqlDecimalType resultDec, bool divisionTowardZero, string? duckDbDivision)
    {
        var (lExpr, lType) = ToDecimalOperand(l, leftType);
        var (rExpr, rType) = ToDecimalOperand(r, rightType);
        var resultType = Clast.DatabaseDecimal.DecimalType.Numeric(resultDec.Precision, resultDec.Scale);
        if (duckDbDivision is not null)
        {
            // DuckDB's remainder of DECIMALs: its zero divisor raises DuckDB's error.
            return Expression.Call(
                typeof(DuckDbDivision).GetMethod(nameof(DuckDbDivision.Remainder), [typeof(Clast.DatabaseDecimal.Values.Decimal128), typeof(Clast.DatabaseDecimal.DecimalType), typeof(Clast.DatabaseDecimal.Values.Decimal128), typeof(Clast.DatabaseDecimal.DecimalType), typeof(Clast.DatabaseDecimal.DecimalType), typeof(string)])!,
                lExpr,
                Expression.Constant(lType),
                rExpr,
                Expression.Constant(rType),
                Expression.Constant(resultType),
                Expression.Constant(duckDbDivision));
        }

        var methodName = op switch
        {
            BinOp.Add => nameof(DecimalRuntime.Add),
            BinOp.Subtract => nameof(DecimalRuntime.Subtract),
            BinOp.Multiply => nameof(DecimalRuntime.Multiply),
            // SqlDialect.Feldera truncates the quotient (see ResolvedBinary.DecimalDivisionTowardZero).
            BinOp.Divide => divisionTowardZero ? nameof(DecimalRuntime.DivideTowardZero) : nameof(DecimalRuntime.Divide),
            BinOp.Modulo => nameof(DecimalRuntime.Modulus),
            _ => throw new InvalidOperationException(),
        };
        var method = typeof(DecimalRuntime).GetMethod(methodName)!;

        return Expression.Call(
            method,
            lExpr,
            Expression.Constant(lType),
            rExpr,
            Expression.Constant(rType),
            Expression.Constant(resultType));
    }

    private static Expression NullPropagatingCompareOp(
        BinOp op, Expression l, Expression r, SqlType leftType, SqlType rightType)
    {
        var isNull = Expression.OrElse(
            Expression.Equal(l, NullObject),
            Expression.Equal(r, NullObject));

        Expression compute;
        if (leftType is SqlStructType or SqlListType || rightType is SqlStructType or SqlListType)
        {
            // STRUCT values in DuckDB's order (SqlValueOrder): field by field, a NULL field equal to a
            // NULL field and above every value. Both sides have the common struct type.
            var cmp = Expression.Call(
                typeof(DbspNet.Core.Collections.SqlValueOrder).GetMethod(
                    nameof(DbspNet.Core.Collections.SqlValueOrder.Compare), [typeof(object), typeof(object)])!,
                l, r);
            var zero = Expression.Constant(0);
            compute = op switch
            {
                BinOp.Equal => Expression.Equal(cmp, zero),
                BinOp.NotEqual => Expression.NotEqual(cmp, zero),
                BinOp.Less => Expression.LessThan(cmp, zero),
                BinOp.LessEqual => Expression.LessThanOrEqual(cmp, zero),
                BinOp.Greater => Expression.GreaterThan(cmp, zero),
                BinOp.GreaterEqual => Expression.GreaterThanOrEqual(cmp, zero),
                _ => throw new InvalidOperationException(),
            };
        }
        else if (leftType is SqlDecimalType || rightType is SqlDecimalType)
        {
            // Decimal comparison: rescale operands to common scale before
            // comparing Int128 mantissas. Mixed-type comparisons (e.g.
            // INT vs DECIMAL) get the integer side promoted to scale 0.
            var (lExpr, lType) = ToDecimalOperand(l, leftType);
            var (rExpr, rType) = ToDecimalOperand(r, rightType);
            var cmp = Expression.Call(
                typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.Compare))!,
                lExpr,
                Expression.Constant(lType),
                rExpr,
                Expression.Constant(rType));
            var zero = Expression.Constant(0);
            compute = op switch
            {
                BinOp.Equal => Expression.Equal(cmp, zero),
                BinOp.NotEqual => Expression.NotEqual(cmp, zero),
                BinOp.Less => Expression.LessThan(cmp, zero),
                BinOp.LessEqual => Expression.LessThanOrEqual(cmp, zero),
                BinOp.Greater => Expression.GreaterThan(cmp, zero),
                BinOp.GreaterEqual => Expression.GreaterThanOrEqual(cmp, zero),
                _ => throw new InvalidOperationException(),
            };
        }
        else
        {
            // Operand types match for non-decimal comparisons (resolver
            // promotes both sides to a common type, but for primitives the
            // common type is the operand type, so leftType / rightType
            // are interchangeable here).
            var clr = ClrOf(leftType);
            var lv = Expression.Convert(l, clr);
            var rv = Expression.Convert(r, clr);
            if (clr == typeof(string) || clr == typeof(bool) || clr == typeof(double) || clr == typeof(float))
            {
                // bool has no ordering operators; FALSE < TRUE, as bool.CompareTo orders them.
                // DOUBLE and REAL compare in SQL order (SqlValueOrder): NaN equals NaN and is above
                // every other value, as in Feldera and DuckDB, where IEEE operators make it unordered.
                var cmp = clr == typeof(bool)
                    ? Expression.Call(lv, typeof(bool).GetMethod(nameof(bool.CompareTo), [typeof(bool)])!, rv)
                    : clr == typeof(string)
                        ? Expression.Call(StringCompareOrdinalMethod, lv, rv)
                        : Expression.Call(typeof(DbspNet.Core.Collections.SqlValueOrder).GetMethod(nameof(DbspNet.Core.Collections.SqlValueOrder.Compare), [clr, clr])!, lv, rv);
                var zero = Expression.Constant(0);
                compute = op switch
                {
                    BinOp.Equal => Expression.Equal(cmp, zero),
                    BinOp.NotEqual => Expression.NotEqual(cmp, zero),
                    BinOp.Less => Expression.LessThan(cmp, zero),
                    BinOp.LessEqual => Expression.LessThanOrEqual(cmp, zero),
                    BinOp.Greater => Expression.GreaterThan(cmp, zero),
                    BinOp.GreaterEqual => Expression.GreaterThanOrEqual(cmp, zero),
                    _ => throw new InvalidOperationException(),
                };
            }
            else
            {
                compute = op switch
                {
                    BinOp.Equal => Expression.Equal(lv, rv),
                    BinOp.NotEqual => Expression.NotEqual(lv, rv),
                    BinOp.Less => Expression.LessThan(lv, rv),
                    BinOp.LessEqual => Expression.LessThanOrEqual(lv, rv),
                    BinOp.Greater => Expression.GreaterThan(lv, rv),
                    BinOp.GreaterEqual => Expression.GreaterThanOrEqual(lv, rv),
                    _ => throw new InvalidOperationException(),
                };
            }
        }

        return Expression.Condition(
            isNull,
            NullObject,
            Expression.Convert(compute, typeof(object)));
    }

    private static Expression BuildCast(ResolvedCast cast, Scope scope)
    {
        var operand = Build(cast.Operand, scope);
        if (!cast.Safe) return Once(operand, o => BuildCastValue(cast, o));

        // Evaluate the operand once, outside the conversion's error handler.
        var input = Expression.Variable(typeof(object), "castInput");
        return Expression.Block([input], Expression.Assign(input, operand),
            Expression.TryCatch(BuildCastValue(cast, input),
                Expression.Catch(typeof(FormatException), NullObject),
                Expression.Catch(typeof(OverflowException), NullObject),
                Expression.Catch(typeof(ArgumentException), NullObject)));
    }

    /// <summary>Whether a cast of a value of <paramref name="from"/> to <paramref name="to"/> builds: the resolver refuses
    /// one that does not where it is written (<c>Resolver.CastOf</c>, 2026-12-21), rather than the compile failing.</summary>
    internal static bool CastBuilds(SqlType from, SqlType to)
    {
        try
        {
            _ = CastValue(new ResolvedCast(new ResolvedColumn(0, from), to), Expression.Parameter(typeof(object), "value"));
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary><paramref name="cast"/> applied to an already-built operand (only the cast's
    /// operand <em>type</em> is read).</summary>
    internal static Expression CastValue(ResolvedCast cast, Expression operand) =>
        cast.Operand.Type == cast.Type && cast.NarrowIntegerBits == 0 && cast.NestedNarrowing is null ? operand : BuildCastValue(cast, operand);

    /// <summary>
    /// A STRUCT cast to a STRUCT, its fields mapped as DuckDB maps them (<see cref="SqlStructType.CastMapping"/>:
    /// by name, or by position to or from a TUPLE): each field of the new struct the old one's field cast to its
    /// type, as a scalar cast over a one-column row, or NULL where the old one has none; a NULL struct stays NULL.
    /// </summary>
    private static Expression BuildStructCast(ResolvedCast cast, Expression operand)
    {
        var from = (SqlStructType)cast.Operand.Type;
        var to = (SqlStructType)cast.Type;
        var sources = from.CastMapping(to, out var error)
            ?? throw new InvalidOperationException($"unsupported CAST from {from.Display} to {to.Display}: {error}");
        var fields = new Func<IReadOnlyList<object?>, object?>?[to.Fields.Count];
        for (var i = 0; i < fields.Length; i++)
        {
            if (sources[i] < 0)
            {
                continue;
            }

            var source = from.Fields[sources[i]].Type;
            var target = to.Fields[i].Type;
            var part = NestedNarrowingText.Field(cast.NestedNarrowing, i);
            fields[i] = source.WithNullable(true) == target.WithNullable(true) && part is null
                ? null
                : CompileScalar(Inner(cast, new ResolvedColumn(0, source), target, part));
        }

        return Expression.Call(
            typeof(StructValues).GetMethod(nameof(StructValues.Cast))!,
            operand, Expression.Constant(sources), Expression.Constant(fields));
    }

    /// <summary>The cast of a part of a value <paramref name="outer"/> casts (a field, an element), built when
    /// <paramref name="outer"/> is compiled: as safe as it, and stamped with its dialect's rules, which the
    /// resolver took from the dialect in force then (now another may be), and with the range check of the part
    /// (<paramref name="narrowing"/>, its share of <see cref="ResolvedCast.NestedNarrowing"/>; 2026-12-21).</summary>
    private static ResolvedCast Inner(ResolvedCast outer, ResolvedExpression operand, SqlType target, string? narrowing) =>
        new(operand, target, outer.Safe)
        {
            NumericEpochMillis = outer.NumericEpochMillis,
            StrictIntegerText = outer.StrictIntegerText,
            DuckDbText = outer.DuckDbText,
            NarrowIntegerBits = NestedNarrowingText.Bits(narrowing),
            NestedNarrowing = NestedNarrowingText.Nested(narrowing),
        };

    /// <summary>
    /// A VARCHAR cast to a LIST or a STRUCT, read as DuckDB reads one (<see cref="NestedText"/>): each element's
    /// or field's text cast from VARCHAR to its type, as the cast is, so a TRY_CAST makes only the element or
    /// field it fails on NULL, as in DuckDB (<c>TRY_CAST('[1, x]' AS INT[])</c> is <c>[1, NULL]</c>).
    /// </summary>
    private static Expression BuildTextToNestedCast(ResolvedCast cast, Expression operand)
    {
        var text = new SqlVarcharType(null, true);
        if (cast.Type is SqlListType list)
        {
            var element = CompileScalar(Inner(cast, new ResolvedColumn(0, text), list.Element.WithNullable(true), NestedNarrowingText.Element(cast.NestedNarrowing)));
            return Expression.Call(
                typeof(NestedText).GetMethod(nameof(NestedText.ToList))!,
                operand, Expression.Constant(element), Expression.Constant(cast.Type.WithNullable(false).Display));
        }

        var to = (SqlStructType)cast.Type;
        var fields = to.Fields
            .Select((f, i) => CompileScalar(Inner(cast, new ResolvedColumn(0, text), f.Type, NestedNarrowingText.Field(cast.NestedNarrowing, i))))
            .ToArray();
        return Expression.Call(
            typeof(NestedText).GetMethod(nameof(NestedText.ToStruct))!,
            operand,
            Expression.Constant(to.Fields.Select(f => f.Name).ToArray()),
            Expression.Constant(to.IsTuple),
            Expression.Constant(fields),
            Expression.Constant(cast.Type.WithNullable(false).Display));
    }

    /// <summary>A LIST or a STRUCT cast to VARCHAR, DuckDB's text of it (<see cref="NestedToText"/>; the resolver allows
    /// it under <see cref="SqlDialect.DuckDb"/>): each scalar part cast to VARCHAR as the cast is.</summary>
    private static Expression BuildNestedToTextCast(ResolvedCast cast, Expression operand)
    {
        var text = new SqlVarcharType(null, true);
        var writer = new NestedToText(
            cast.Operand.Type, part => CompileScalar(Inner(cast, new ResolvedColumn(0, part.WithNullable(true)), text, null)));
        return Expression.Call(Expression.Constant(writer), typeof(NestedToText).GetMethod(nameof(NestedToText.Text))!, operand);
    }

    /// <summary>A LIST cast to a LIST (the resolver allows no other): each element cast to the new element
    /// type; a NULL list stays NULL.</summary>
    private static Expression BuildListCast(ResolvedCast cast, Expression operand)
    {
        var from = ((SqlListType)cast.Operand.Type).Element;
        var to = ((SqlListType)cast.Type).Element;
        var element = CompileScalar(Inner(cast, new ResolvedColumn(0, from), to, NestedNarrowingText.Element(cast.NestedNarrowing)));
        return Expression.Call(
            typeof(ListValues).GetMethod(nameof(ListValues.Cast))!, operand, Expression.Constant(element));
    }

    private static Expression BuildCastValue(ResolvedCast cast, Expression operand)
    {
        // Under DuckDB's dialect a cast to an integer that fails raises DuckDB's error, which names the value as it was
        // before the cast (SqlCasts.DuckDbIntegerCastFailure): the operand is read once, outside the handler, so an
        // error of its own is not renamed.
        if (SqlCasts.DuckDbIntegerCastBits(cast) is not 0 and var bits)
        {
            var input = Expression.Variable(typeof(object), "castOperand");
            return Expression.Block(
                typeof(object),
                [input],
                Expression.Assign(input, operand),
                SqlCasts.WithDuckDbIntegerCastError(cast, BuildCheckedCastValue(cast, input), input, bits));
        }

        return BuildCheckedCastValue(cast, operand);
    }

    /// <summary><see cref="BuildCastValueCore"/> and the range check of a SMALLINT, TINYINT or UBIGINT.</summary>
    private static Expression BuildCheckedCastValue(ResolvedCast cast, Expression operand)
    {
        var value = BuildCastValueCore(cast, operand);
        return cast.NarrowIntegerBits switch
        {
            0 => value,
            64 => Expression.Call(typeof(SqlCasts).GetMethod(nameof(SqlCasts.CheckUbigintBoxed))!,
                value, Expression.Constant(SqlCasts.UbigintSource(cast.Operand.Type))),
            _ => cast.DuckDbText
                ? Expression.Call(typeof(SqlCasts).GetMethod(nameof(SqlCasts.CheckNarrowDuckDbBoxed))!,
                    value, Expression.Constant(cast.NarrowIntegerBits), Expression.Constant(SqlCasts.UbigintSource(cast.Operand.Type)))
                : Expression.Call(typeof(SqlCasts).GetMethod(nameof(SqlCasts.CheckNarrowBoxed))!,
                    value, Expression.Constant(cast.NarrowIntegerBits)),
        };
    }

    private static Expression BuildCastValueCore(ResolvedCast cast, Expression operand)
    {
        if (cast.Operand.Type is SqlNullType)
        {
            return NullObject;
        }

        if (cast.Type is SqlStructType or SqlListType && cast.Operand.Type is SqlVarcharType)
        {
            return BuildTextToNestedCast(cast, operand);
        }

        if (cast.Type is SqlVarcharType && cast.Operand.Type is SqlStructType or SqlListType)
        {
            return BuildNestedToTextCast(cast, operand);
        }

        if (cast.Type is SqlStructType || cast.Operand.Type is SqlStructType)
        {
            return BuildStructCast(cast, operand);
        }

        if (cast.Type is SqlListType || cast.Operand.Type is SqlListType)
        {
            return BuildListCast(cast, operand);
        }
        var srcClr = ClrOf(cast.Operand.Type);
        var dstClr = ClrOf(cast.Type);

        // Decimal carries scale in the SqlType, not the ClrType — same
        // ClrType alone is not enough to short-circuit. Branch into the
        // decimal-aware paths first, then fall through to primitive logic.
        if (cast.Type is SqlDecimalType targetDec)
        {
            return BuildCastToDecimal(operand, cast.Operand.Type, targetDec);
        }

        if (cast.Operand.Type is SqlDecimalType sourceDec)
        {
            return BuildCastFromDecimal(operand, sourceDec, cast.Type, dstClr);
        }

        if (cast.Type is SqlHugeintType || cast.Operand.Type is SqlHugeintType)
        {
            return BuildHugeintCast(cast, operand);
        }

        if (srcClr == dstClr)
        {
            return operand;
        }

        var isNull = Expression.Equal(operand, NullObject);

        Expression converted;
        if (IsNumeric(srcClr) && IsNumeric(dstClr))
        {
            var unboxed = Expression.Convert(operand, srcClr);
            var widened = SqlCasts.ConvertNumeric(unboxed, dstClr);
            converted = Expression.Convert(widened, typeof(object));
        }
        else if (IsNumeric(srcClr) && dstClr == typeof(bool))
        {
            converted = Expression.Convert(Expression.NotEqual(
                Expression.Convert(operand, srcClr), Expression.Default(srcClr)), typeof(object));
        }
        else if (srcClr == typeof(bool) && dstClr == typeof(Utf8String))
        {
            var unboxed = Expression.Convert(operand, typeof(bool));
            converted = Expression.Convert(
                Expression.Call(SqlCasts.BoolToText(cast.DuckDbText), unboxed), typeof(object));
        }
        else if (srcClr == typeof(bool) && IsNumeric(dstClr))
        {
            // CAST(boolean AS a number): 1 or 0, as DuckDB and PostgreSQL's integers give them.
            var unboxed = Expression.Convert(operand, typeof(bool));
            var oneOrZero = Expression.Condition(unboxed, Expression.Constant(1), Expression.Constant(0));
            converted = Expression.Convert(SqlCasts.ConvertNumeric(oneOrZero, dstClr), typeof(object));
        }
        else if (srcClr == typeof(Utf8String) && dstClr == typeof(bool))
        {
            var unboxed = Expression.Convert(operand, typeof(Utf8String));
            converted = Expression.Convert(
                Expression.Call(typeof(SqlCasts).GetMethod(nameof(SqlCasts.ParseBoolUtf8))!, unboxed), typeof(object));
        }
        else if (IsNumeric(srcClr) && dstClr == typeof(Utf8String))
        {
            var unboxed = Expression.Convert(operand, srcClr);
            // Use invariant culture so CAST(1.5 AS VARCHAR) is locale-stable. Formatted straight to
            // UTF-8 where SqlCasts has the overload; through a string otherwise.
            Expression toUtf8;
            if (cast.DuckDbText && SqlCasts.DuckDbFloatText(srcClr) is { } duckDb)
            {
                toUtf8 = Expression.Call(duckDb, unboxed);
            }
            else if (typeof(SqlCasts).GetMethod(nameof(SqlCasts.NumericToUtf8), [srcClr]) is { } direct)
            {
                toUtf8 = Expression.Call(direct, unboxed);
            }
            else
            {
                var method = typeof(SqlCasts).GetMethod(nameof(SqlCasts.NumericToString), [srcClr])
                    ?? throw new InvalidOperationException($"no string cast for {srcClr}");
                toUtf8 = Expression.Call(
                    typeof(Utf8String).GetMethod(nameof(Utf8String.Of), [typeof(string)])!,
                    Expression.Call(method, unboxed));
            }

            converted = Expression.Convert(toUtf8, typeof(object));
        }
        else if (srcClr == typeof(Utf8String) && IsNumeric(dstClr))
        {
            // Parsed from the UTF-8 bytes (SqlCasts.Parse*Utf8), with no .NET string in between.
            var unboxed = Expression.Convert(operand, typeof(Utf8String));
            var method = SqlCasts.Utf8ToNumericParser(dstClr, cast.StrictIntegerText, cast.DuckDbText)
                ?? throw new InvalidOperationException($"no string-to-{dstClr} parser");
            converted = Expression.Convert(Expression.Call(method, unboxed), typeof(object));
        }
        else if (srcClr == typeof(Utf8String) && dstClr == typeof(Date32))
        {
            var unboxed = Expression.Convert(operand, typeof(Utf8String));
            converted = Expression.Convert(
                Expression.Call(typeof(SqlCasts).GetMethod(nameof(SqlCasts.ParseDateUtf8))!, unboxed), typeof(object));
        }
        else if (srcClr == typeof(Utf8String) && IsTemporal(dstClr))
        {
            var unboxed = Expression.Convert(operand, typeof(Utf8String));
            var asString = Expression.Call(unboxed,
                typeof(Utf8String).GetMethod(nameof(Utf8String.ToStringDecoded))!);
            var method = dstClr switch
            {
                var t when t == typeof(Date32) => typeof(Date32).GetMethod(nameof(Date32.Parse), [typeof(string)])!,
                var t when t == typeof(Time64) => typeof(Time64).GetMethod(nameof(Time64.Parse), [typeof(string)])!,
                var t when t == typeof(Timestamp) => typeof(Timestamp).GetMethod(
                    cast.DuckDbText ? nameof(Timestamp.ParseDuckDb) : nameof(Timestamp.Parse), [typeof(string)])!,
                _ => throw new InvalidOperationException($"no string-to-{dstClr} parser"),
            };
            converted = Expression.Convert(Expression.Call(method, asString), typeof(object));
        }
        else if (IsTemporal(srcClr) && dstClr == typeof(Utf8String))
        {
            var unboxed = Expression.Convert(operand, srcClr);
            converted = Expression.Convert(SqlCasts.TemporalToUtf8(unboxed, srcClr, cast.DuckDbText), typeof(object));
        }
        else if (srcClr == typeof(Utf8String) && cast.Type is SqlIntervalType targetInterval)
        {
            var unboxed = Expression.Convert(operand, typeof(Utf8String));
            var asString = Expression.Call(unboxed,
                typeof(Utf8String).GetMethod(nameof(Utf8String.ToStringDecoded))!);
            var parse = Expression.Call(
                typeof(Interval).GetMethod(nameof(Interval.Parse), [typeof(string), typeof(IntervalQualifier)])!,
                asString,
                Expression.Constant(targetInterval.Qualifier));
            converted = Expression.Convert(parse, typeof(object));
        }
        else if (srcClr == typeof(Interval) && dstClr == typeof(Utf8String))
        {
            var unboxed = Expression.Convert(operand, typeof(Interval));
            converted = Expression.Convert(SqlCasts.TemporalToUtf8(unboxed, typeof(Interval), cast.DuckDbText), typeof(object));
        }
        else if (srcClr == typeof(Timestamp) && dstClr == typeof(Date32))
        {
            // CAST(timestamp AS date): discard the time-of-day (floor to the day).
            var unboxed = Expression.Convert(operand, typeof(Timestamp));
            var toDate = Expression.Call(
                typeof(Date32).GetMethod(nameof(Date32.FromTimestamp), [typeof(Timestamp)])!, unboxed);
            converted = Expression.Convert(toDate, typeof(object));
        }
        else if (srcClr == typeof(Date32) && dstClr == typeof(Timestamp))
        {
            // CAST(date AS timestamp): midnight (00:00:00) of that day.
            var unboxed = Expression.Convert(operand, typeof(Date32));
            var toTs = Expression.Call(
                typeof(Timestamp).GetMethod(nameof(Timestamp.FromDate), [typeof(Date32)])!, unboxed);
            converted = Expression.Convert(toTs, typeof(object));
        }
        else if (IsNumeric(srcClr) && dstClr == typeof(Timestamp))
        {
            // CAST(numeric AS timestamp): MICROSECONDS since the Unix epoch by default
            // (Timestamp's native unit); MILLISECONDS under SqlDialect.Feldera, which
            // ivm-bench needs: cdc_dsn reaches effective_timestamp through this cast (#6).
            // Spark/Hive read SECONDS. SQL leaves the unit to the implementation.
            var toTs = SqlCasts.NumericToTimestamp(
                Expression.Convert(operand, srcClr), cast.NumericEpochMillis);
            converted = Expression.Convert(toTs, typeof(object));
        }
        else
        {
            throw new InvalidOperationException(
                $"unsupported CAST from {cast.Operand.Type.Display} to {cast.Type.Display}");
        }

        return Expression.Condition(isNull, NullObject, converted);
    }

    /// <summary>
    /// A cast to or from HUGEINT other than with a DECIMAL (<see cref="BuildCastToDecimal"/>,
    /// <see cref="BuildCastFromDecimal"/>), through <see cref="HugeintRuntime"/>: to an INTEGER or BIGINT
    /// range-checked; from a DOUBLE or REAL rounded half to even and range-checked; to and from BOOLEAN as an
    /// integer's; to text its digits; from text as BIGINT's text is read in the dialect
    /// (<see cref="ResolvedCast.StrictIntegerText"/>). Any other pair is refused, as for BIGINT.
    /// </summary>
    private static Expression BuildHugeintCast(ResolvedCast cast, Expression operand)
    {
        var from = cast.Operand.Type;
        var to = cast.Type;
        if (from is SqlHugeintType && to is SqlHugeintType)
        {
            return operand;
        }

        (string Method, Type Input)? conversion = to is SqlHugeintType
            ? from switch
            {
                SqlIntegerType => (nameof(HugeintRuntime.FromInt32), typeof(int)),
                SqlBigintType => (nameof(HugeintRuntime.FromInt64), typeof(long)),
                SqlDoubleType => (nameof(HugeintRuntime.FromDouble), typeof(double)),
                SqlRealType => (nameof(HugeintRuntime.FromSingle), typeof(float)),
                SqlBooleanType => (nameof(HugeintRuntime.FromBoolean), typeof(bool)),
                SqlVarcharType => (cast.StrictIntegerText ? nameof(HugeintRuntime.ParseUtf8Strict) : nameof(HugeintRuntime.ParseUtf8), typeof(Utf8String)),
                _ => null,
            }
            : to switch
            {
                SqlIntegerType => (nameof(HugeintRuntime.ToInt32), typeof(Int128)),
                SqlBigintType => (nameof(HugeintRuntime.ToInt64), typeof(Int128)),
                SqlDoubleType => (nameof(HugeintRuntime.ToDouble), typeof(Int128)),
                SqlRealType => (nameof(HugeintRuntime.ToSingle), typeof(Int128)),
                SqlBooleanType => (nameof(HugeintRuntime.ToBoolean), typeof(Int128)),
                SqlVarcharType => (nameof(HugeintRuntime.ToUtf8), typeof(Int128)),
                _ => null,
            };
        if (conversion is not { } c)
        {
            throw new InvalidOperationException($"unsupported CAST from {from.Display} to {to.Display}");
        }

        var converted = Expression.Call(
            typeof(HugeintRuntime).GetMethod(c.Method, [c.Input])!, Expression.Convert(operand, c.Input));
        return Expression.Condition(
            Expression.Equal(operand, NullObject), NullObject, Expression.Convert(converted, typeof(object)));
    }

    private static Expression BuildFunction(ResolvedFunctionCall fn, Scope scope)
    {
        return ScalarFunctionRegistry.BuildStructural(fn, arg => Build(arg, scope));
    }

    /// <summary>
    /// Cast any source type to <see cref="SqlDecimalType"/>. Branches on
    /// the source kind: decimal-to-decimal rescales; integer-to-decimal
    /// promotes the integer with scale-up; string-to-decimal parses via
    /// <c>DecimalText</c> using the target's declared precision/scale.
    /// </summary>
    private static Expression BuildCastToDecimal(
        Expression operand, SqlType srcType, SqlDecimalType target)
    {
        var isNull = Expression.Equal(operand, NullObject);
        var targetType = Clast.DatabaseDecimal.DecimalType.Numeric(target.Precision, target.Scale);

        Expression converted;
        if (srcType is SqlDecimalType srcDec)
        {
            converted = Expression.Convert(Expression.Call(
                typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.RescaleChecked))!,
                Expression.Convert(operand, typeof(Clast.DatabaseDecimal.Values.Decimal128)),
                Expression.Constant(srcDec.Scale), Expression.Constant(targetType)), typeof(object));
        }
        else if (srcType is SqlIntegerType or SqlBigintType or SqlBooleanType)
        {
            // A BOOLEAN is 1 or 0, as in DuckDB.
            var unboxed = srcType is SqlBooleanType
                ? Expression.Condition(Expression.Convert(operand, typeof(bool)), Expression.Constant(1), Expression.Constant(0))
                : (Expression)Expression.Convert(operand, ClrOf(srcType));
            var asInt128 = Expression.Convert(unboxed, typeof(Int128));
            converted = Expression.Convert(Expression.Call(
                typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.RescaleChecked))!,
                Expression.New(typeof(Clast.DatabaseDecimal.Values.Decimal128).GetConstructor([typeof(Int128)])!, asInt128),
                Expression.Constant(0), Expression.Constant(targetType)), typeof(object));
        }
        else if (srcType is SqlHugeintType)
        {
            // Its digits at scale 0, rescaled to the target's scale; past the precision an overflow.
            var asDecimal = Expression.Call(
                typeof(HugeintRuntime).GetMethod(nameof(HugeintRuntime.ToDecimal))!,
                Expression.Convert(operand, typeof(Int128)));
            converted = Expression.Convert(Expression.Call(
                typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.RescaleChecked))!,
                asDecimal, Expression.Constant(0), Expression.Constant(targetType)), typeof(object));
        }
        else if (srcType is SqlDoubleType or SqlRealType)
        {
            // Scale by 10^scale and round half away from zero.
            var unboxed = Expression.Convert(operand, ClrOf(srcType));
            var asDouble = srcType is SqlRealType
                ? (Expression)Expression.Convert(unboxed, typeof(double))
                : unboxed;
            var fromDouble = Expression.Call(
                typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.FromDouble))!,
                asDouble,
                Expression.Constant(targetType));
            converted = Expression.Convert(fromDouble, typeof(object));
        }
        else if (srcType is SqlVarcharType)
        {
            // Parse via DecimalText, applying the target type's scale and
            // precision (scale-up / banker's rounding handled inside).
            var unboxed = Expression.Convert(operand, typeof(Utf8String));
            var parse = Expression.Call(
                typeof(SqlCasts).GetMethod(nameof(SqlCasts.ParseDecimal128Utf8))!,
                unboxed,
                Expression.Constant(targetType),
                Expression.Constant(Clast.DatabaseDecimal.DecimalRounding.HalfUp));
            converted = Expression.Convert(parse, typeof(object));
        }
        else
        {
            throw new InvalidOperationException(
                $"unsupported CAST from {srcType.Display} to {target.Display}");
        }

        return Expression.Condition(isNull, NullObject, converted);
    }

    /// <summary>
    /// Cast a <see cref="SqlDecimalType"/> source to a non-decimal target.
    /// Decimal → string preserves the source scale; integer targets round
    /// half away from zero, while floating-point targets preserve the fraction.
    /// </summary>
    private static Expression BuildCastFromDecimal(
        Expression operand, SqlDecimalType src, SqlType dstType, Type dstClr)
    {
        var isNull = Expression.Equal(operand, NullObject);
        var sourceType = Clast.DatabaseDecimal.DecimalType.Numeric(src.Precision, src.Scale);
        var unboxed = Expression.Convert(operand, typeof(Clast.DatabaseDecimal.Values.Decimal128));

        Expression converted;
        if (dstType is SqlVarcharType)
        {
            var text = Expression.Call(
                typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.ToUtf8))!,
                unboxed,
                Expression.Constant(sourceType));
            converted = Expression.Convert(text, typeof(object));
        }
        else if (dstClr == typeof(float) || dstClr == typeof(double))
        {
            // Float targets keep the fractional part: the value nearest the decimal's, rounded once
            // (DecimalRuntime.ToDouble, ToSingle). Rescaling to scale 0 here would drop the fraction and
            // make CAST(60.78 AS DOUBLE) = 61; a REAL made through a DOUBLE would round twice.
            var cast = Expression.Call(
                typeof(DecimalRuntime).GetMethod(dstClr == typeof(float) ? nameof(DecimalRuntime.ToSingle) : nameof(DecimalRuntime.ToDouble))!,
                unboxed,
                Expression.Constant(src.Scale));
            converted = Expression.Convert(cast, typeof(object));
        }
        else if (dstType is SqlHugeintType)
        {
            // Rounded half away from zero, as to BIGINT; every DECIMAL(38, s) fits.
            var cast = Expression.Call(
                typeof(HugeintRuntime).GetMethod(nameof(HugeintRuntime.FromDecimal))!,
                unboxed,
                Expression.Constant(src.Scale));
            converted = Expression.Convert(cast, typeof(object));
        }
        else if (dstClr == typeof(int) || dstClr == typeof(long))
        {
            var cast = Expression.Call(
                typeof(DecimalRuntime).GetMethod(dstClr == typeof(int)
                    ? nameof(DecimalRuntime.ToInt32) : nameof(DecimalRuntime.ToInt64))!,
                unboxed,
                Expression.Constant(src.Scale));
            converted = Expression.Convert(cast, typeof(object));
        }
        else if (dstType is SqlBooleanType)
        {
            // As DuckDB: a nonzero value is true.
            converted = Expression.Convert(
                Expression.NotEqual(Expression.PropertyOrField(unboxed, nameof(Clast.DatabaseDecimal.Values.Decimal128.Mantissa)), Expression.Constant(Int128.Zero)),
                typeof(object));
        }
        else
        {
            throw new InvalidOperationException(
                $"unsupported CAST from {src.Display} to {dstType.Display}");
        }

        return Expression.Condition(isNull, NullObject, converted);
    }

    // ---- Type helpers ----

    private static Type ClrOf(SqlType t) => t switch
    {
        SqlIntegerType => typeof(int),
        SqlBigintType => typeof(long),
        SqlHugeintType => typeof(Int128),
        SqlRealType => typeof(float),
        SqlDoubleType => typeof(double),
        SqlDecimalType => typeof(Clast.DatabaseDecimal.Values.Decimal128),
        SqlVarcharType => typeof(Utf8String),
        SqlBooleanType => typeof(bool),
        SqlDateType => typeof(Date32),
        SqlTimeType => typeof(Time64),
        SqlTimestampType => typeof(Timestamp),
        SqlIntervalType => typeof(Interval),
        _ => throw new InvalidOperationException($"no CLR mapping for {t.Display}"),
    };

    private static bool IsNumeric(Type t) =>
        t == typeof(int) || t == typeof(long) || t == typeof(float)
        || t == typeof(double) || t == typeof(decimal);

    private static bool IsTemporal(Type t) =>
        t == typeof(Date32) || t == typeof(Time64) || t == typeof(Timestamp);

    private static bool IsTemporalOrInterval(SqlType t) =>
        t is SqlDateType or SqlTimeType or SqlTimestampType or SqlIntervalType;
}

/// <summary>SQL CAST helpers shared by the structural and typed expression compilers.</summary>
internal static class SqlCasts
{
    public static Expression ConvertNumeric(Expression operand, Type target)
    {
        if ((operand.Type == typeof(float) || operand.Type == typeof(double))
            && (target == typeof(int) || target == typeof(long)))
        {
            operand = Expression.Call(typeof(SqlCasts).GetMethod(nameof(RoundIntegralCast), [operand.Type])!, operand);
        }
        if (operand.Type == typeof(double) && target == typeof(float))
        {
            return Expression.Call(typeof(SqlCasts).GetMethod(nameof(DoubleToSingleChecked))!, operand);
        }
        return Expression.ConvertChecked(operand, target);
    }

    /// <summary>
    /// <c>CAST(numeric AS TIMESTAMP)</c> over an already-unboxed numeric
    /// <paramref name="value"/>. By default the number is microseconds since the epoch
    /// (<see cref="Timestamp"/>'s native unit; a fraction truncates toward zero). With
    /// <paramref name="epochMillis"/> (<see cref="DbspNet.Sql.TypeSystem.SqlDialect.Feldera"/>)
    /// it is milliseconds, and floating-point values round half-even to the microsecond, as
    /// Feldera's sqllib does. Either way a result outside 0001-01-01 to 9999-12-31, or a NaN
    /// or infinity, is an <see cref="OverflowException"/> (<see cref="TemporalRange"/>).
    /// Shared by both expression compilers.
    /// </summary>
    public static Expression NumericToTimestamp(Expression value, bool epochMillis)
    {
        var integral = value.Type == typeof(int) || value.Type == typeof(long)
            || value.Type == typeof(short) || value.Type == typeof(sbyte) || value.Type == typeof(byte);
        var method = (integral, epochMillis) switch
        {
            (true, true) => nameof(TimestampFromEpochMillis),
            (false, true) => nameof(TimestampFromFloatEpochMillis),
            (true, false) => nameof(TimestampFromEpochMicros),
            (false, false) => nameof(TimestampFromFloatEpochMicros),
        };
        return Expression.Call(typeof(SqlCasts).GetMethod(method)!,
            Expression.Convert(value, integral ? typeof(long) : typeof(double)));
    }

    public static Timestamp TimestampFromEpochMillis(long millis) =>
        millis is >= TemporalRange.MinMicros / 1000 and <= TemporalRange.MaxMicros / 1000
            ? new(millis * 1000)
            : throw TemporalRange.TimestampOutOfRange(millis > 0 ? long.MaxValue : long.MinValue);

    public static Timestamp TimestampFromFloatEpochMillis(double millis)
    {
        var micros = Math.Round(millis * 1000.0, MidpointRounding.ToEven);
        if (!(micros >= TemporalRange.MinMicros && micros <= TemporalRange.MaxMicros))
        {
            throw new OverflowException($"{millis} milliseconds is out of range for TIMESTAMP");
        }

        // (double)MaxMicros rounds up, so the comparison admits one value past the range: check again
        // on the integer.
        return TemporalRange.Check(new Timestamp((long)micros));
    }

    public static Timestamp TimestampFromEpochMicros(long micros) => TemporalRange.Check(new Timestamp(micros));

    public static Timestamp TimestampFromFloatEpochMicros(double micros)
    {
        var whole = Math.Truncate(micros);
        if (!(whole >= TemporalRange.MinMicros && whole <= TemporalRange.MaxMicros))
        {
            throw new OverflowException($"{micros} microseconds is out of range for TIMESTAMP");
        }

        return TemporalRange.Check(new Timestamp((long)whole));  // as TimestampFromFloatEpochMillis
    }

    public static double RoundIntegralCast(double value) => Math.Round(value, MidpointRounding.ToEven);

    public static float RoundIntegralCast(float value) => MathF.Round(value, MidpointRounding.ToEven);

    public static float DoubleToSingleChecked(double value)
    {
        var result = (float)value;
        if (double.IsFinite(value) && float.IsInfinity(result))
        {
            throw new OverflowException("finite DOUBLE exceeds REAL range");
        }
        return result;
    }

    /// <summary>The VARCHAR-to-<paramref name="dstClr"/> parser: <c>Parse*Utf8</c>, or for an
    /// integer under <see cref="ResolvedCast.StrictIntegerText"/> the strict one. Null when there
    /// is none.</summary>
    internal static System.Reflection.MethodInfo? Utf8ToNumericParser(Type dstClr, bool strictInteger, bool duckDb = false) => dstClr switch
    {
        var t when t == typeof(int) => typeof(SqlCasts).GetMethod(
            strictInteger ? nameof(ParseInt32Utf8Strict) : nameof(ParseInt32Utf8))!,
        var t when t == typeof(long) => typeof(SqlCasts).GetMethod(
            strictInteger ? nameof(ParseInt64Utf8Strict) : nameof(ParseInt64Utf8))!,
        var t when t == typeof(float) => typeof(SqlCasts).GetMethod(duckDb ? nameof(ParseSingleUtf8DuckDb) : nameof(ParseSingleUtf8))!,
        var t when t == typeof(double) => typeof(SqlCasts).GetMethod(duckDb ? nameof(ParseDoubleUtf8DuckDb) : nameof(ParseDoubleUtf8))!,
        _ => null,
    };

    /// <summary>The range check of a CAST to SMALLINT (16 bits) or TINYINT (8), which are stored
    /// as INTEGER (<see cref="ResolvedCast.NarrowIntegerBits"/>).</summary>
    public static int CheckNarrow(int value, int bits) =>
        bits switch
        {
            16 when value is < short.MinValue or > short.MaxValue => throw new OverflowException(
                $"value {value} is out of range for SMALLINT"),
            8 when value is < sbyte.MinValue or > sbyte.MaxValue => throw new OverflowException(
                $"value {value} is out of range for TINYINT"),
            _ => value,
        };

    /// <summary><see cref="CheckNarrow"/> over a boxed value (the structural compiler); NULL
    /// passes.</summary>
    public static object? CheckNarrowBoxed(object? value, int bits) =>
        value is int i ? CheckNarrow(i, bits) : value;

    /// <summary><see cref="CheckNarrow"/> with DuckDB's message (<see cref="ResolvedCast.DuckDbText"/>), naming the
    /// cast's source type as <see cref="CheckUbigint"/> does: <c>Type INT32 with value 300 can't be cast because the
    /// value is out of range for the destination type INT8</c>.</summary>
    public static int CheckNarrowDuckDb(int value, int bits, string source) =>
        bits switch
        {
            16 when value is < short.MinValue or > short.MaxValue => throw new OverflowException(
                $"Type {source} with value {value} can't be cast because the value is out of range for the destination type INT16"),
            8 when value is < sbyte.MinValue or > sbyte.MaxValue => throw new OverflowException(
                $"Type {source} with value {value} can't be cast because the value is out of range for the destination type INT8"),
            _ => value,
        };

    /// <summary>
    /// The width of the integer whose failed cast raises DuckDB's error (<see cref="DuckDbIntegerCastFailure"/>): 8, 16,
    /// 32 or 64 for a strict cast under <see cref="SqlDialect.DuckDb"/> (<see cref="ResolvedCast.DuckDbText"/>) to a
    /// TINYINT, SMALLINT, INTEGER or BIGINT from a value that may not fit it (a wider integer, a DOUBLE, a REAL, a DECIMAL,
    /// a VARCHAR); 0 for every other cast.
    /// </summary>
    internal static int DuckDbIntegerCastBits(ResolvedCast cast)
    {
        if (!cast.DuckDbText || cast.Safe)
        {
            return 0;
        }

        var bits = (cast.Type, cast.NarrowIntegerBits) switch
        {
            (SqlIntegerType, 8 or 16) => cast.NarrowIntegerBits,
            (SqlIntegerType, 0) => 32,
            (SqlBigintType, 0) => 64,
            _ => 0,
        };
        return cast.Operand.Type switch
        {
            SqlIntegerType => bits is 8 or 16 ? bits : 0,
            SqlBigintType => bits is 64 ? 0 : bits,
            SqlHugeintType or SqlDoubleType or SqlRealType or SqlDecimalType or SqlVarcharType => bits,
            _ => 0,
        };
    }

    /// <summary><paramref name="value"/>, the cast of <paramref name="operand"/> (read before it), with an
    /// <see cref="OverflowException"/> (and from a VARCHAR a <see cref="FormatException"/>) raised as DuckDB's error for
    /// a cast to the integer of <paramref name="bits"/> bits (<see cref="DuckDbIntegerCastFailure"/>). Both compilers.</summary>
    internal static Expression WithDuckDbIntegerCastError(ResolvedCast cast, Expression value, Expression operand, int bits)
    {
        Expression Rethrow(ParameterExpression error) => Expression.Throw(
            Expression.Call(
                typeof(SqlCasts).GetMethod(nameof(DuckDbIntegerCastFailure))!,
                error, Expression.Convert(operand, typeof(object)), Expression.Constant(UbigintSource(cast.Operand.Type)),
                Expression.Constant(bits), Expression.Constant(cast.Operand.Type is SqlDecimalType d ? d.Scale : 0)),
            value.Type);

        var overflow = Expression.Parameter(typeof(OverflowException), "overflow");
        var format = Expression.Parameter(typeof(FormatException), "format");
        return cast.Operand.Type is SqlVarcharType
            ? Expression.TryCatch(value, Expression.Catch(overflow, Rethrow(overflow)), Expression.Catch(format, Rethrow(format)))
            : Expression.TryCatch(value, Expression.Catch(overflow, Rethrow(overflow)));
    }

    /// <summary>
    /// DuckDB 2.0.1's error for a value of <paramref name="source"/> (<see cref="UbigintSource"/>'s name) that does not cast
    /// to the integer of <paramref name="bits"/> bits, of the kind of <paramref name="error"/> (an overflow, or a VARCHAR
    /// that is no number): <c>Type INT64 with value 5000000000 can't be cast because the value is out of range for the
    /// destination type INT16</c>, a DOUBLE or REAL by its text (<c>300.7</c>, <c>3000000000.0</c>, <c>nan</c>), a DECIMAL
    /// rounded to the integer DuckDB failed to fit (<c>Failed to cast decimal value 1001 to type INT8</c>), a VARCHAR as it
    /// is (<c>Could not convert string '100000' to INT16</c>). DuckDB adds <c>when casting from source column x</c> where
    /// the operand is a column; DbspNet's message leaves that out, as its other DuckDB messages do.
    /// </summary>
    public static Exception DuckDbIntegerCastFailure(Exception error, object? value, string source, int bits, int scale)
    {
        var target = "INT" + bits.ToString(CultureInfo.InvariantCulture);
        var message = value switch
        {
            Utf8String text => $"Could not convert string '{text.ToStringDecoded()}' to {target}",
            Clast.DatabaseDecimal.Values.Decimal128 d => $"Failed to cast decimal value {DecimalRuntime.RoundToInteger(d, scale).ToString(CultureInfo.InvariantCulture)} to type {target}",
            double v => OutOfRange(source, DuckDbDoubleText(v), target),
            float v => OutOfRange(source, DuckDbRealText(v), target),
            IFormattable v => OutOfRange(source, v.ToString(null, CultureInfo.InvariantCulture), target),
            _ => error.Message,
        };
        return error is FormatException ? new FormatException(message, error) : new OverflowException(message, error);

        static string OutOfRange(string source, string value, string target) =>
            $"Type {source} with value {value} can't be cast because the value is out of range for the destination type {target}";
    }

    private static string DuckDbDoubleText(double v)
    {
        Span<byte> buffer = stackalloc byte[64];
        return System.Text.Encoding.ASCII.GetString(buffer[..FloatText.FormatDuckDb(v, buffer)]);
    }

    private static string DuckDbRealText(float v)
    {
        Span<byte> buffer = stackalloc byte[64];
        return System.Text.Encoding.ASCII.GetString(buffer[..FloatText.FormatDuckDb(v, buffer)]);
    }

    /// <summary><see cref="CheckNarrowDuckDb"/> over a boxed value; NULL passes.</summary>
    public static object? CheckNarrowDuckDbBoxed(object? value, int bits, string source) =>
        value is int i ? CheckNarrowDuckDb(i, bits, source) : value;

    /// <summary>The range check of a CAST to UBIGINT, which is stored as HUGEINT
    /// (<see cref="ResolvedCast.NarrowIntegerBits"/> 64): 0 to 2^64 - 1, else DuckDB's error for a value of
    /// <paramref name="source"/> (<see cref="UbigintSource"/>). A DOUBLE's and a VARCHAR's message name the integer
    /// the value became, where DuckDB's names the value. Structural only, as every HUGEINT expression is.</summary>
    public static Int128 CheckUbigint(Int128 value, string source) =>
        value >= 0 && value <= ulong.MaxValue ? value
        : throw new OverflowException(source switch
        {
            "DECIMAL" => $"Failed to cast decimal value {value} to type UINT64",
            "VARCHAR" => $"Could not convert string '{value}' to UINT64",
            _ => $"Type {source} with value {value} can't be cast because the value is out of range for the destination type UINT64",
        });

    /// <summary><see cref="CheckUbigint"/> over a boxed value (the structural compiler); NULL passes.</summary>
    public static object? CheckUbigintBoxed(object? value, string source) =>
        value is Int128 h ? CheckUbigint(h, source) : value;

    /// <summary>DuckDB's name of a cast's source type in its error, as <see cref="CheckUbigint"/> writes it.</summary>
    public static string UbigintSource(SqlType type) => type switch
    {
        SqlIntegerType => "INT32",
        SqlBigintType => "INT64",
        SqlHugeintType => "INT128",
        SqlRealType => "FLOAT",
        SqlDoubleType => "DOUBLE",
        SqlDecimalType => "DECIMAL",
        SqlVarcharType => "VARCHAR",
        SqlBooleanType => "BOOL",
        _ => type.Name,
    };

    /// <summary>CAST(varchar AS INTEGER) as Feldera reads it (<see cref="ResolvedCast.StrictIntegerText"/>):
    /// ASCII whitespace and control characters around an optionally signed run of decimal digits.
    /// Anything else is a <see cref="FormatException"/>; a value past the type is an
    /// <see cref="OverflowException"/>.</summary>
    public static int ParseInt32Utf8Strict(Utf8String s)
    {
        var v = ParseIntegerStrict(s.Span);
        return v >= int.MinValue && v <= int.MaxValue
            ? (int)v
            : throw new OverflowException($"'{s.ToStringDecoded()}' is out of range for INTEGER");
    }

    /// <summary>CAST(varchar AS BIGINT) as Feldera reads it; see <see cref="ParseInt32Utf8Strict"/>.</summary>
    public static long ParseInt64Utf8Strict(Utf8String s)
    {
        var v = ParseIntegerStrict(s.Span);
        return v >= long.MinValue && v <= long.MaxValue
            ? (long)v
            : throw new OverflowException($"'{s.ToStringDecoded()}' is out of range for BIGINT");
    }

    private static Int128 ParseIntegerStrict(ReadOnlySpan<byte> b)
    {
        // Feldera's sqllib trims every code point at or below U+0020, then Rust's integer parse.
        var start = 0;
        var end = b.Length;
        while (start < end && b[start] <= 0x20) start++;
        while (end > start && b[end - 1] <= 0x20) end--;
        var text = b[start..end];
        var negative = false;
        if (text.Length > 0 && text[0] is (byte)'+' or (byte)'-')
        {
            negative = text[0] == (byte)'-';
            text = text[1..];
        }

        if (text.Length == 0)
        {
            throw new FormatException("invalid integer input");
        }

        Int128 value = 0;
        foreach (var d in text)
        {
            if (d is < (byte)'0' or > (byte)'9')
            {
                throw new FormatException("invalid integer input");
            }

            // Past 20 digits the value has left every integer type; stop before Int128 would.
            if (value > long.MaxValue)
            {
                throw new OverflowException("integer input exceeds BIGINT range");
            }

            value = (value * 10) + (d - '0');
        }

        return negative ? -value : value;
    }

    public static int ParseInt32(string s) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value : checked((int)ParseRoundedInteger(s));

    public static long ParseInt64(string s) =>
        long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value : checked((long)ParseRoundedInteger(s));

    private static Int128 ParseRoundedInteger(string source)
    {
        var text = source.Trim();
        if (text.Length == 0) throw new FormatException("empty integer input");
        var negative = text[0] == '-';
        if (text[0] is '-' or '+') text = text[1..];
        var exponent = 0;
        var e = text.IndexOfAny(['e', 'E']);
        if (e >= 0)
        {
            // Match the reference integer parser's signed 16-bit exponent.
            if (!short.TryParse(text.AsSpan(e + 1), NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out var parsedExponent))
                throw new FormatException("invalid or excessive integer exponent");
            exponent = parsedExponent;
            text = text[..e];
        }
        var dot = text.IndexOf('.');
        if (dot != text.LastIndexOf('.')) throw new FormatException("invalid integer input");
        var digits = text.Replace(".", "");
        if (digits.Length == 0 || digits.Any(c => c is < '0' or > '9'))
            throw new FormatException("invalid integer input");
        // The reference accumulates the integer part in BIGINT before applying an exponent.
        var integerPart = dot < 0 ? text : text[..dot];
        if (integerPart.Length != 0 && !long.TryParse((negative ? "-" : "") + integerPart,
                NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
            throw new OverflowException("integer significand exceeds BIGINT range");
        var significant = digits.TrimStart('0');
        var point = (long)(dot < 0 ? text.Length : dot) + exponent - (digits.Length - significant.Length);
        if (significant.Length == 0 || point < 0) return 0;
        if (point > 19) throw new OverflowException("integer input exceeds BIGINT range");
        // Round the exact decimal digits, avoiding DOUBLE/DECIMAL precision loss.
        var whole = point == 0 ? "0" : point >= significant.Length
            ? significant + new string('0', (int)point - significant.Length)
            : significant[..(int)point];
        var value = Int128.Parse(whole, CultureInfo.InvariantCulture);
        if (point < significant.Length && significant[(int)point] >= '5') value++;
        return negative ? -value : value;
    }

    public static float ParseSingle(string s) => float.Parse(s, CultureInfo.InvariantCulture);

    // VARCHAR casts parse the UTF-8 bytes directly with the same NumberStyles the string parsers
    // default to, and fall back to the string path whenever the fast parse fails, so every value it
    // accepts and every error it raises (rounded integers, exponents, overflow, FormatException) stays
    // the string path's. Invalid UTF-8 fails both ways: the string path sees U+FFFD, this one a byte
    // at or above 0x80, neither of which is a digit, sign or separator.
    public static int ParseInt32Utf8(Utf8String s) =>
        int.TryParse(s.Span, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value : ParseInt32(s.ToStringDecoded());

    public static long ParseInt64Utf8(Utf8String s) =>
        long.TryParse(s.Span, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value : ParseInt64(s.ToStringDecoded());

    public static float ParseSingleUtf8(Utf8String s) =>
        float.TryParse(s.Span, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var value)
            ? value : ParseSingle(s.ToStringDecoded());

    public static double ParseDoubleUtf8(Utf8String s) =>
        double.TryParse(s.Span, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var value)
            ? value : ParseDouble(s.ToStringDecoded());

    /// <summary>A DOUBLE's text as DuckDB reads it (<see cref="SqlDialect.DuckDb"/>, 2026-12-21): also <c>inf</c>,
    /// <c>infinity</c> and <c>nan</c>, signed or not, in any case, with white space around.</summary>
    public static double ParseDoubleUtf8DuckDb(Utf8String s) =>
        DuckDbSpecialFloat(s) ?? ParseDoubleUtf8(s);

    /// <inheritdoc cref="ParseDoubleUtf8DuckDb"/>
    public static float ParseSingleUtf8DuckDb(Utf8String s) =>
        DuckDbSpecialFloat(s) is { } special ? (float)special : ParseSingleUtf8(s);

    private static double? DuckDbSpecialFloat(Utf8String s)
    {
        var text = s.ToStringDecoded().Trim();
        var negative = text.StartsWith('-');
        var word = text.TrimStart('+', '-');
        if (text.Length - word.Length > 1)
        {
            return null;
        }

        return word.ToLowerInvariant() switch
        {
            "inf" or "infinity" => negative ? double.NegativeInfinity : double.PositiveInfinity,
            "nan" => double.NaN,
            _ => null,
        };
    }

    /// <summary>CAST(varchar AS DECIMAL) straight from the UTF-8 bytes. Since Clast.DatabaseDecimal 0.4.0
    /// the library's UTF-8 overload decodes (not byte-widens) into a bounded buffer, which is what this
    /// method used to do by hand.
    /// The library reports a number too large for the type as a <see cref="FormatException"/>; a
    /// well-formed number that fails is rethrown as the <see cref="OverflowException"/> it is. Well-formed
    /// is the library's own grammar (<see cref="IsPlainDecimalText"/>), decided without DOUBLE, whose
    /// range would call a long run of digits malformed. Exponents (<c>1e1</c>) are not in that grammar:
    /// a format error, where Feldera parses them (docs/skipped.md).</summary>
    public static Clast.DatabaseDecimal.Values.Decimal128 ParseDecimal128Utf8(
        Utf8String s, Clast.DatabaseDecimal.DecimalType type, Clast.DatabaseDecimal.DecimalRounding rounding)
    {
        try
        {
            return Clast.DatabaseDecimal.Text.DecimalText.ParseDecimal128(s.Span, type, rounding);
        }
        catch (FormatException e) when (IsPlainDecimalText(s.Span))
        {
            throw new OverflowException(
                $"The value does not fit NUMERIC({type.Precision},{type.Scale}).", e);
        }
    }

    /// <summary>[ws] [+|-] digits [. [digits]] [ws], or [+|-] . digits: a number in plain decimal notation,
    /// of any length. The whitespace is the library's own (any Unicode white space, NBSP too). Only
    /// called on the error path.</summary>
    internal static bool IsPlainDecimalText(ReadOnlySpan<byte> utf8)
    {
        var text = System.Text.Encoding.UTF8.GetString(utf8).AsSpan().Trim();
        if (text.Length > 0 && (text[0] == '+' || text[0] == '-'))
        {
            text = text[1..];
        }

        var digits = 0;
        var point = false;
        foreach (var b in text)
        {
            if (b is >= '0' and <= '9')
            {
                digits++;
            }
            else if (b == '.' && !point)
            {
                point = true;
            }
            else
            {
                return false;
            }
        }

        return digits > 0;
    }

    // Number / boolean -> VARCHAR, formatted straight to UTF-8 bytes. The invariant-culture default
    // format is the same text NumericToString produces; the string path stays as the fallback.
    public static Utf8String NumericToUtf8(int v)
    {
        Span<byte> buf = stackalloc byte[16];
        return v.TryFormat(buf, out var n, default, CultureInfo.InvariantCulture)
            ? Utf8String.FromBytes(buf[..n].ToArray()) : Utf8String.Of(NumericToString(v));
    }

    public static Utf8String NumericToUtf8(long v)
    {
        Span<byte> buf = stackalloc byte[24];
        return v.TryFormat(buf, out var n, default, CultureInfo.InvariantCulture)
            ? Utf8String.FromBytes(buf[..n].ToArray()) : Utf8String.Of(NumericToString(v));
    }

    /// <summary>REAL → VARCHAR as Feldera writes it (<see cref="FloatText"/>).</summary>
    public static Utf8String NumericToUtf8(float v)
    {
        Span<byte> buf = stackalloc byte[FloatText.MaxLength];
        return Utf8String.FromBytes(buf[..FloatText.Format(v, buf)].ToArray());
    }

    /// <summary>DOUBLE → VARCHAR as Feldera writes it (<see cref="FloatText"/>).</summary>
    public static Utf8String NumericToUtf8(double v)
    {
        Span<byte> buf = stackalloc byte[FloatText.MaxLength];
        return Utf8String.FromBytes(buf[..FloatText.Format(v, buf)].ToArray());
    }

    /// <summary>DOUBLE → VARCHAR as DuckDB writes it (<see cref="FloatText.FormatDuckDb(double, Span{byte})"/>).</summary>
    public static Utf8String DuckDbDoubleToUtf8(double v)
    {
        Span<byte> buf = stackalloc byte[FloatText.MaxLength];
        return Utf8String.FromBytes(buf[..FloatText.FormatDuckDb(v, buf)].ToArray());
    }

    /// <summary>REAL → VARCHAR as DuckDB writes it.</summary>
    public static Utf8String DuckDbRealToUtf8(float v)
    {
        Span<byte> buf = stackalloc byte[FloatText.MaxLength];
        return Utf8String.FromBytes(buf[..FloatText.FormatDuckDb(v, buf)].ToArray());
    }

    /// <summary>
    /// CAST(x AS VARCHAR) of a DATE, TIME, TIMESTAMP or INTERVAL (<paramref name="operand"/>, of
    /// <paramref name="clr"/>): the value's own text, or under <see cref="SqlDialect.DuckDb"/> DuckDB's for a TIME and
    /// an INTERVAL (<see cref="DuckDbTimeText"/>, <see cref="DuckDbIntervalText"/>). A DATE's and a TIMESTAMP's text
    /// is DuckDB's in every dialect.
    /// </summary>
    internal static Expression TemporalToUtf8(Expression operand, Type clr, bool duckDb)
    {
        if (duckDb && (clr == typeof(Time64) || clr == typeof(Interval)))
        {
            return Expression.Call(
                typeof(SqlCasts).GetMethod(clr == typeof(Time64) ? nameof(DuckDbTimeToUtf8) : nameof(DuckDbIntervalToUtf8))!,
                operand);
        }

        return Expression.Call(
            typeof(Utf8String).GetMethod(nameof(Utf8String.Of), [typeof(string)])!,
            Expression.Call(operand, clr.GetMethod(nameof(object.ToString), Type.EmptyTypes)!));
    }

    /// <summary>TIME → VARCHAR as DuckDB writes it.</summary>
    public static Utf8String DuckDbTimeToUtf8(Time64 v) => Utf8String.Of(DuckDbTimeText(v.Microseconds));

    /// <summary>INTERVAL → VARCHAR as DuckDB writes it.</summary>
    public static Utf8String DuckDbIntervalToUtf8(Interval v) => Utf8String.Of(DuckDbIntervalText(v));

    /// <summary>A time of day as DuckDB writes it (<c>TimeToStringCast</c>): <c>HH:MM:SS</c>, then the microseconds
    /// without their trailing zeros where there are any (<c>10:00:00</c>, <c>01:30:00.5</c>).</summary>
    public static string DuckDbTimeText(long micros) =>
        string.Create(CultureInfo.InvariantCulture, $"{micros / Interval.MicrosPerHour:00}:{micros / Interval.MicrosPerMinute % 60:00}:{micros / Interval.MicrosPerSecond % 60:00}")
        + Fraction(micros % Interval.MicrosPerSecond);

    private static string Fraction(long micros) =>
        micros == 0 ? "" : "." + micros.ToString("000000", CultureInfo.InvariantCulture).TrimEnd('0');

    /// <summary>
    /// An INTERVAL as DuckDB writes it (<c>IntervalToStringCast::Format</c>): years and months, days, then the time as
    /// <c>HH:MM:SS[.ffffff]</c> with its own sign (<c>1 year 2 months</c>, <c>1 day 01:00:00</c>, <c>-1 day -01:00:00</c>,
    /// <c>00:01:30</c>; <c>00:00:00</c> for none). DuckDB keeps days apart from microseconds; a DbspNet day-time
    /// interval is microseconds only, so its whole days are written as days (<c>INTERVAL '25' HOUR</c> is
    /// <c>1 day 01:00:00</c> here, <c>25:00:00</c> in DuckDB).
    /// </summary>
    public static string DuckDbIntervalText(Interval v)
    {
        var parts = new List<string>(4);
        if (v.Months != 0)
        {
            Unit(parts, v.Months / 12, "year");
            Unit(parts, v.Months % 12, "month");
        }

        Unit(parts, v.Micros / Interval.MicrosPerDay, "day");
        var micros = v.Micros % Interval.MicrosPerDay;
        if (micros != 0)
        {
            var sign = micros < 0 ? "-" : "";
            var m = Math.Abs(micros);
            parts.Add(sign + string.Create(CultureInfo.InvariantCulture, $"{m / Interval.MicrosPerHour:00}:{m / Interval.MicrosPerMinute % 60:00}:{m / Interval.MicrosPerSecond % 60:00}")
                + Fraction(m % Interval.MicrosPerSecond));
        }

        return parts.Count == 0 ? "00:00:00" : string.Join(" ", parts);

        static void Unit(List<string> parts, long value, string name)
        {
            if (value != 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{value} {name}") + (value is 1 or -1 ? "" : "s"));
            }
        }
    }

    /// <summary>The method that writes a value of <paramref name="clr"/> as DuckDB does, for a DOUBLE or a REAL;
    /// null for any other type, whose text is the same in every dialect.</summary>
    internal static MethodInfo? DuckDbFloatText(Type clr) =>
        clr == typeof(double) ? typeof(SqlCasts).GetMethod(nameof(DuckDbDoubleToUtf8))
        : clr == typeof(float) ? typeof(SqlCasts).GetMethod(nameof(DuckDbRealToUtf8))
        : null;

    /// <summary>CAST(boolean AS VARCHAR) in the dialect: <c>true</c> and <c>false</c> as DuckDB writes them, or
    /// <see cref="BoolToUtf8"/>.</summary>
    internal static MethodInfo BoolToText(bool duckDb) =>
        typeof(SqlCasts).GetMethod(duckDb ? nameof(DuckDbBoolToUtf8) : nameof(BoolToUtf8))!;

    /// <summary>CAST(boolean AS VARCHAR) as DuckDB writes it: <c>true</c>, <c>false</c>.</summary>
    public static Utf8String DuckDbBoolToUtf8(bool v) => Utf8String.FromBytes(v ? "true"u8.ToArray() : "false"u8.ToArray());

    /// <summary>CAST(boolean AS VARCHAR): <c>TRUE</c> / <c>FALSE</c>, as Calcite and Feldera spell them
    /// (Feldera's <c>cast_to_s_b</c>), not .NET's <c>True</c>.</summary>
    public static Utf8String BoolToUtf8(bool v) => Utf8String.FromBytes(v ? "TRUE"u8.ToArray() : "FALSE"u8.ToArray());

    /// <summary>CAST(varchar AS BOOLEAN), DuckDB's words in any case: <c>true t yes y 1</c> are true,
    /// <c>false f no n 0</c> false; nothing else, blanks around them included.</summary>
    public static bool ParseBoolUtf8(Utf8String s)
    {
        var b = s.Span;
        if (IsWord(b, "true"u8) || IsWord(b, "t"u8) || IsWord(b, "yes"u8) || IsWord(b, "y"u8) || IsWord(b, "1"u8))
        {
            return true;
        }

        if (IsWord(b, "false"u8) || IsWord(b, "f"u8) || IsWord(b, "no"u8) || IsWord(b, "n"u8) || IsWord(b, "0"u8))
        {
            return false;
        }

        throw new FormatException($"Could not convert string '{s.ToStringDecoded()}' to BOOL");
    }

    private static bool IsWord(ReadOnlySpan<byte> text, ReadOnlySpan<byte> word) =>
        text.Length == word.Length && System.Text.Ascii.EqualsIgnoreCase(text, word);

    /// <summary>CAST(varchar AS DATE): the strict <c>yyyy-MM-dd</c> form read from the bytes; anything
    /// else (or an impossible date) goes to <see cref="Date32.Parse"/>, which decides.</summary>
    public static Date32 ParseDateUtf8(Utf8String s)
    {
        var b = s.Span;
        if (b.Length == 10 && b[4] == (byte)'-' && b[7] == (byte)'-'
            && TryDigits(b[..4], out var year) && TryDigits(b.Slice(5, 2), out var month) && TryDigits(b.Slice(8, 2), out var day)
            && year >= 1 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month))
        {
            return Date32.FromDateOnly(new DateOnly(year, month, day));
        }

        return Date32.Parse(s.ToStringDecoded());

        static bool TryDigits(ReadOnlySpan<byte> digits, out int value)
        {
            value = 0;
            foreach (var d in digits)
            {
                if (d is < (byte)'0' or > (byte)'9')
                {
                    return false;
                }

                value = (value * 10) + (d - '0');
            }

            return true;
        }
    }

    public static double ParseDouble(string s) => double.Parse(s, CultureInfo.InvariantCulture);

    public static decimal ParseDecimal(string s) => decimal.Parse(s, CultureInfo.InvariantCulture);

    public static string NumericToString(int v) => v.ToString(CultureInfo.InvariantCulture);

    public static string NumericToString(long v) => v.ToString(CultureInfo.InvariantCulture);

    public static string NumericToString(float v) => FloatText.ToText(v);

    public static string NumericToString(double v) => FloatText.ToText(v);

    /// <summary>
    /// -0.0 as 0.0 for text. Row equality makes -0.0 and 0.0 one value (StructuralRowHash.Canonical,
    /// as Feldera's F64), and a Z-set keeps whichever representative it saw first, so text that
    /// told them apart would depend on arrival order: incremental ≠ batch, W=1 ≠ W=N. Equal values
    /// must render equally.
    /// </summary>
    public static double CanonicalZero(double v) => v == 0.0 ? 0.0 : v;

    /// <inheritdoc cref="CanonicalZero(double)"/>
    public static float CanonicalZero(float v) => v == 0f ? 0f : v;

    /// <summary>
    /// <c>SIGN</c> of a DOUBLE: -1.0, 0.0 or 1.0, and NaN for NaN (Feldera's <c>sign_d</c>;
    /// <see cref="Math.Sign(double)"/> throws on NaN). Both zeros give 0.0: they are one
    /// value under row equality, so their results must be equal too.
    /// </summary>
    public static double Sign(double v) => v > 0.0 ? 1.0 : v < 0.0 ? -1.0 : v == 0.0 ? 0.0 : v;

    /// <inheritdoc cref="Sign(double)"/>
    public static float Sign(float v) => v > 0f ? 1f : v < 0f ? -1f : v == 0f ? 0f : v;

    /// <summary><c>SIGN</c> of an INTEGER, in its own type.</summary>
    public static int Sign(int v) => Math.Sign(v);

    /// <summary><c>SIGN</c> of a BIGINT, in its own type.</summary>
    public static long Sign(long v) => Math.Sign(v);

    /// <summary>SIGN of a HUGEINT, in its type (as BIGINT's is in BIGINT; DuckDB's is a TINYINT).</summary>
    public static Int128 Sign(Int128 v) => Int128.Sign(v);

    /// <summary>DuckDB's <c>SIGN</c> (<see cref="SqlDialect.DuckDb"/>): -1, 0 or 1 as its TINYINT, which DbspNet holds as
    /// an INTEGER; NaN and both zeros 0.</summary>
    public static int DuckDbSign(double v) => v > 0.0 ? 1 : v < 0.0 ? -1 : 0;

    /// <inheritdoc cref="DuckDbSign(double)"/>
    public static int DuckDbSign(float v) => DuckDbSign((double)v);

    /// <inheritdoc cref="DuckDbSign(double)"/>
    public static int DuckDbSign(int v) => Math.Sign(v);

    /// <inheritdoc cref="DuckDbSign(double)"/>
    public static int DuckDbSign(long v) => Math.Sign(v);

    /// <inheritdoc cref="DuckDbSign(double)"/>
    public static int DuckDbSign(Int128 v) => Int128.Sign(v);

    /// <inheritdoc cref="DuckDbSign(double)"/>
    public static int DuckDbSign(Clast.DatabaseDecimal.Values.Decimal128 v) => Int128.Sign(v.Mantissa);

    public static string NumericToString(decimal v) => v.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Runtime helper for <c>probe [NOT] IN (v1, ..., vN)</c>. Compiles to a
/// single call from the expression tree — the iteration is here, not in the
/// generated Linq.Expression, so the tree depth stays constant in the list
/// size.
/// </summary>
/// <remarks>
/// SQL three-valued NULL semantics:
/// <list type="bullet">
///   <item>Probe is NULL → result is NULL.</item>
///   <item>Match found on a non-NULL value → TRUE (or FALSE if negated).</item>
///   <item>No match and at least one value is NULL → NULL.</item>
///   <item>No match and no NULL values → FALSE (or TRUE if negated).</item>
/// </list>
/// The resolver has cast probe and every value to the same comparable CLR
/// type, so <see cref="object.Equals(object)"/> performs value equality.
/// </remarks>
internal static class CaseRuntime
{
    /// <summary>
    /// A CASE WHEN arm is taken iff its condition evaluates to a definite
    /// TRUE. A NULL (SQL UNKNOWN) or FALSE condition falls through to the
    /// next arm / ELSE — matching SQL three-valued semantics.
    /// </summary>
    public static bool ConditionIsTrue(object? condition) => condition is bool b && b;
}

internal static class InListRuntime
{
    public static object? Evaluate(object? probe, object?[] values, bool isNegated)
    {
        if (probe is null)
        {
            return null;
        }

        var hasNull = false;
        for (var i = 0; i < values.Length; i++)
        {
            var v = values[i];
            if (v is null)
            {
                hasNull = true;
                continue;
            }

            if (probe.Equals(v))
            {
                return !isNegated;
            }
        }

        return hasNull ? null : (object?)isNegated;
    }
}
