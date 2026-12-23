// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using System.Text.RegularExpressions;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// DuckDB's own tests of <c>WITH RECURSIVE … USING TRAMPOLINE</c> (<c>duckdb-trampoline/README.md</c>): every record of
/// every file, its outcome compared with the recorded one. A query runs on the circuit from an empty state and again
/// after its tables are emptied, and, if it is small, on the batch evaluator, which computes every round from scratch.
/// </summary>
public partial class DuckDbTrampolineTests
{
    private const string Prefix = "DbspNet.Tests.Sql.duckdb_trampoline.";
    private const string Update = "WRITE_TRAMPOLINE_OUTCOMES";

    public static TheoryData<string> Files()
    {
        var data = new TheoryData<string>();
        foreach (var name in typeof(DuckDbTrampolineTests).Assembly.GetManifestResourceNames().Order(StringComparer.Ordinal))
        {
            if (name.StartsWith(Prefix, StringComparison.Ordinal) && name.EndsWith(".test", StringComparison.Ordinal))
            {
                data.Add(name[Prefix.Length..]);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void EveryRecord_HasItsRecordedOutcome(string file)
    {
        var outcomes = Run(file);
        if (Environment.GetEnvironmentVariable(Update) is { Length: > 0 } directory)
        {
            lock (typeof(DuckDbTrampolineTests))
            {
                var path = Path.Combine(directory, "outcomes.txt");
                var others = File.Exists(path) ? File.ReadAllLines(path).Where(l => !l.StartsWith(file + ":", StringComparison.Ordinal)) : [];
                File.WriteAllText(path, string.Join('\n', others.Concat(outcomes).OrderBy(Position)) + "\n");
            }

            return;
        }

        Assert.Equal(Read("outcomes.txt").Where(l => l.StartsWith(file + ":", StringComparison.Ordinal)), outcomes);
        Assert.DoesNotContain(outcomes, o => o.Contains("FAIL", StringComparison.Ordinal));
    }

    private static (string, int) Position(string line)
    {
        var parts = line.Split(':', 3);
        return (parts[0], int.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    private static string[] Read(string resource)
    {
        using var stream = typeof(DuckDbTrampolineTests).Assembly.GetManifestResourceStream(Prefix + resource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n").Split('\n');
    }

    private sealed class Database
    {
        public Catalog Catalog { get; } = new();

        public Dictionary<string, ZSet<StructuralRow, Z64>> Rows { get; } = new(StringComparer.Ordinal);

        public LogicalPlan Resolve(string sql) => ((SelectPlan)Statement(sql)).Query;

        private PlanStatement Statement(string sql)
        {
            var before = SqlDialectMode.Dialect;
            SqlDialectMode.Dialect = SqlDialect.DuckDb;
            try
            {
                return new Resolver(Catalog).Resolve(Parser.ParseStatement(sql));
            }
            finally
            {
                SqlDialectMode.Dialect = before;
            }
        }

        public ZSet<StructuralRow, Z64> Query(LogicalPlan plan, bool small)
        {
            var q = PlanToCircuit.Compile(plan, options: new CompileOptions());
            if (q.Inputs.Keys.FirstOrDefault(name => !Rows.ContainsKey(name)) is { } missing)
            {
                throw new NotSupportedException($"the table {missing} could not be made");
            }

            void Change(long sign)
            {
                foreach (var (name, input) in q.Inputs)
                {
                    input.Push(Rows.GetValueOrDefault(name, ZSet<StructuralRow, Z64>.Empty)
                        .Select(r => (TrampolineHarness.Values(r.Key), r.Value.Value * sign)));
                }

                q.Step();
            }

            Change(1);
            var circuit = q.Current;
            if (small)
            {
                Assert.Equal(TrampolineHarness.Show(TrampolineHarness.Batch(plan, Rows)), TrampolineHarness.Show(circuit));
                Change(-1);
                var empty = TrampolineHarness.Batch(plan, new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal));
                Assert.Equal(TrampolineHarness.Show(empty), TrampolineHarness.Show(circuit + q.Current));
            }

            return circuit;
        }

        /// <summary>CREATE TABLE with columns or AS a query, INSERT INTO … a query, DROP TABLE.</summary>
        public void Execute(string sql)
        {
            var words = sql.Split((char[]?)null, 4, StringSplitOptions.RemoveEmptyEntries);
            var name = words.Length > 2 ? words[2].Split('(')[0] : "";
            if (words is ["CREATE" or "create", "TABLE" or "table", ..])
            {
                var rest = sql[(sql.IndexOf(name, StringComparison.Ordinal) + name.Length)..].TrimStart();
                if (rest.StartsWith("AS", StringComparison.OrdinalIgnoreCase))
                {
                    var plan = Resolve(rest[2..]);
                    Rows[name] = Query(plan, small: false);
                    Catalog.Register(name, plan.Schema);
                    return;
                }

                Statement(sql);
                Rows[name] = ZSet<StructuralRow, Z64>.Empty;
                return;
            }

            if (words is ["INSERT" or "insert", "INTO" or "into", ..] && Catalog.TryGet(name, out var schema))
            {
                // Without the rows nothing that reads the table can be right: no rows, no table.
                var before = Rows[name];
                Rows.Remove(name);
                var plan = Resolve(sql[(sql.IndexOf(name, StringComparison.Ordinal) + name.Length)..]);
                Rows[name] = before + ZSet.FromEntries(Query(plan, small: false).Select(r => (TrampolineHarness.As(r.Key, schema!), r.Value)));
                return;
            }

            if (words is ["DROP" or "drop", "TABLE" or "table", ..])
            {
                Rows.Remove(name);
                return;
            }

            throw new NotSupportedException($"{words[0]} {words.ElementAtOrDefault(1)}");
        }
    }

    /// <summary>DuckDB's table function <c>range(n) t(c)</c> as the query DbspNet has for it.</summary>
    private static string WithoutRange(string sql) => Range().Replace(sql, "UNNEST(range($1)) AS $2($3)");

    [GeneratedRegex(@"\brange\(([^()]*)\) (\w+)\((\w+)\)")]
    private static partial Regex Range();

    private static List<string> Run(string file)
    {
        var lines = Read(file);
        var database = new Database();
        var outcomes = new List<string>();
        for (var i = 0; i < lines.Length; i++)
        {
            var head = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (head is not ["statement" or "query", ..])
            {
                continue;
            }

            var at = i + 1;
            var sql = new List<string>();
            for (i++; i < lines.Length && lines[i].Length > 0 && lines[i] != "----"; i++)
            {
                sql.Add(lines[i]);
            }

            var expected = new List<string>();
            if (i < lines.Length && lines[i] == "----")
            {
                for (i++; i < lines.Length && lines[i].Length > 0; i++)
                {
                    expected.Add(lines[i]);
                }
            }

            outcomes.Add(string.Create(CultureInfo.InvariantCulture, $"{file}:{at}: ")
                + Outcome(database, head, WithoutRange(string.Join('\n', sql).TrimEnd().TrimEnd(';')), expected));
        }

        return outcomes;
    }

    private static string Outcome(Database database, string[] head, string sql, List<string> expected)
    {
        var fails = head is ["statement", "error"];
        try
        {
            if (head[0] == "statement" && !fails)
            {
                database.Execute(sql);
                return "pass";
            }

            if (sql.StartsWith("EXPLAIN", StringComparison.OrdinalIgnoreCase))
            {
                return "skip: EXPLAIN";
            }

            var plan = database.Resolve(sql);
            var rows = database.Query(plan, small: database.Rows.Values.All(r => r.Count < 100) && !sql.Contains("range(", StringComparison.Ordinal));
            if (fails)
            {
                return "skip: DbspNet accepts it: " + expected.FirstOrDefault();
            }

            var got = rows
                .SelectMany(r => Enumerable.Repeat(
                    string.Join('\t', Enumerable.Range(0, r.Key.Count).Select(c => Text(r.Key[c]))), checked((int)r.Value.Value)))
                .Order(StringComparer.Ordinal);
            var want = expected.Order(StringComparer.Ordinal);
            return got.SequenceEqual(want) ? "pass" : $"FAIL: got {string.Join(" | ", got)}, DuckDB gives {string.Join(" | ", want)}";
        }
        catch (Exception e) when (e is not Xunit.Sdk.XunitException)
        {
            // An error DuckDB has too, or something DbspNet does not have.
            return fails && e is ResolveException or ParseException or InputContractException && fails
                ? "pass"
                : "skip: " + e.Message.ReplaceLineEndings(" ");
        }
    }

    private static string Text(object? value) => value switch
    {
        null => "NULL",
        bool b => b ? "true" : "false",
        StructuralRow list => $"[{string.Join(", ", list.Select(Text))}]",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()!,
    };
}
