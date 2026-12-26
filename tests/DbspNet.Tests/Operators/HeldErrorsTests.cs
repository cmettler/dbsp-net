// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Runtime.ExceptionServices;
using DbspNet.Core.Operators.Trampoline;

namespace DbspNet.Tests.Operators;

/// <summary><see cref="HeldErrors"/>: an error counts by its row's weight at a place, over all workers.</summary>
public class HeldErrorsTests
{
    private static HeldErrors Holding(params (int Place, string Row, int Weight)[] errors)
    {
        var held = new HeldErrors();
        foreach (var (place, row, weight) in errors)
        {
            held.Add(place, row, weight, ExceptionDispatchInfo.Capture(new ArithmeticException($"{row} at {place}")));
        }

        return held;
    }

    [Fact]
    public void WhatWasTakenBack_IsNoError()
    {
        HeldErrors.ThrowIfAny([null, Holding(), Holding((0, "a", 2), (1, "b", 1), (0, "a", -1), (0, "a", -1), (1, "b", -1))]);
        HeldErrors.ThrowIfAny([Holding((0, "a", 2)), Holding((1, "b", 1)), Holding((0, "a", -2), (1, "b", -1))]);
    }

    [Theory]
    [InlineData(0, "a", 1)]
    [InlineData(1, "a", -2)]
    [InlineData(0, "b", -2)]
    [InlineData(0, "a", -1)]
    public void WhatIsLeft_IsThrown_AndForgotten(int place, string row, int weight)
    {
        HeldErrors[] workers = [Holding((0, "a", 2)), Holding((place, row, weight))];
        Assert.Throws<ArithmeticException>(() => HeldErrors.ThrowIfAny(workers));
        HeldErrors.ThrowIfAny(workers);
    }
}
