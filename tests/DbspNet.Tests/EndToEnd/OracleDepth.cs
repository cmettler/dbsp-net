// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Configuration;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// How deep the oracle property tests go (docs/ci.md, "Oracle tests"): the classes that compare DbspNet with DuckDB
/// 2.0.1 over random histories (<c>*DuckDbTests</c>), the recursion shapes of <see cref="RecursiveCtePbtTests"/> and the
/// trampolines (<c>Trampoline*PbtTests</c>).
/// They carry <c>[Trait("Category", OracleDepth.Category)]</c>. PR CI runs a quarter of each test's iterations (at
/// least two), with CsCheck's random seeds as before; <c>DBSPNET_ORACLE_DEPTH=n</c> runs n times the full count: the
/// nightly <c>random-programs</c> job's shard 5 sets 2, the weekly mutation run 1, so a mutant meets the depth its
/// tests were written at. A failure prints CsCheck's seed; <c>CsCheck_Seed=&lt;seed&gt;</c> replays it at either
/// depth.
/// </summary>
internal static class OracleDepth
{
    /// <summary>The tests' trait value: <c>Category=Oracles</c>.</summary>
    public const string Category = "Oracles";

    /// <summary>The iterations to run of a test whose full depth is <paramref name="full"/>.</summary>
    public static long Iterations(long full) =>
        DbspNetSettings.Current.OracleDepth is { } n ? full * n : Math.Max(2, (full + 3) / 4);
}
