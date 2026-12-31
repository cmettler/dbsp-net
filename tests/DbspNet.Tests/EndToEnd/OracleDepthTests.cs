// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Configuration;

namespace DbspNet.Tests.EndToEnd;

/// <summary>The oracle tests' depth (<see cref="OracleDepth"/>): a quarter of each test's iterations, at least two, unless
/// <c>DBSPNET_ORACLE_DEPTH</c> says how many times the full count.</summary>
public class OracleDepthTests
{
    [Fact]
    public void Iterations_AreAQuarter_OrTheSettingsMultipleOfTheFullDepth()
    {
        if (DbspNetSettings.Current.OracleDepth is { } n)
        {
            Assert.Equal(25 * n, OracleDepth.Iterations(25));
            return;
        }

        Assert.Equal(7, OracleDepth.Iterations(25));
        Assert.Equal(2, OracleDepth.Iterations(8));
        Assert.Equal(2, OracleDepth.Iterations(1));
        Assert.Equal(125, OracleDepth.Iterations(500));
    }

    [Theory]
    [InlineData("1", 25)]
    [InlineData("2", 50)]
    public void TheSetting_MultipliesTheFullDepth(string value, long iterations)
    {
        var settings = DbspNetSettings.FromVariables(new System.Collections.Hashtable { ["DBSPNET_ORACLE_DEPTH"] = value });
        Assert.Equal(iterations, 25 * settings.OracleDepth!.Value);
    }
}
