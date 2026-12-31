// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Diagnostics;
using System.Globalization;
using DbspNet.Core.Circuit;

namespace DbspNet.Benchmarks;

/// <summary>
/// What it costs that workers meet (docs/design-trampoline.md, Small ticks on one thread): a barrier that all reach at
/// once, one that all but one reach early, by how early that is, and an empty step of a parallel circuit, whose
/// workers were parked. <c>dotnet run -c Release -- rendezvous [W,W,..]</c>
/// </summary>
internal static class RendezvousBenchmark
{
    public static int Run(string[] args)
    {
        var workers = (args.Length > 1 ? args[1] : "2,4,8,12").Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray();
        double[] works = [0, 5, 20, 100, 500];
        Console.WriteLine($"{"W",3}" + string.Concat(works.Select(w => $"{$"after {w} µs",16}")) + $"{"empty step",14}{"after 2 ms",14}");
        foreach (var w in workers)
        {
            var cells = works.Select(work => Median(5, () => Meeting(w, work)));
            Console.WriteLine($"{w,3}" + string.Concat(cells.Select(c => string.Create(CultureInfo.InvariantCulture, $"{c,13:F1} µs")))
                + string.Create(CultureInfo.InvariantCulture, $"{Median(3, () => EmptyStep(w, 0)),11:F1} µs{Median(3, () => EmptyStep(w, 2)),11:F1} µs"));
        }

        return 0;
    }

    private static double Median(int runs, Func<double> of) => Enumerable.Range(0, runs).Select(_ => of()).Order().ElementAt(runs / 2);

    // One thread works for so long before each meeting while the others wait there: what a round takes beyond the work.
    private static double Meeting(int workers, double workUs)
    {
        var rounds = workUs == 0 ? 20_000 : (int)Math.Clamp(100_000 / workUs, 100, 5_000);
        using var barrier = new Barrier(workers);
        var work = (long)(workUs * Stopwatch.Frequency / 1e6);
        double took = 0;
        var threads = Enumerable.Range(0, workers).Select(w => new Thread(() =>
        {
            barrier.SignalAndWait();
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < rounds; i++)
            {
                if (w == 0 && work > 0)
                {
                    var until = Stopwatch.GetTimestamp() + work;
                    while (Stopwatch.GetTimestamp() < until)
                    {
                    }
                }

                barrier.SignalAndWait();
            }

            if (w == 0)
            {
                took = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        return (took / rounds) - workUs;
    }

    private static double EmptyStep(int workers, int pauseMs)
    {
        using var circuit = ParallelCircuit.Build(workers, _ => { });
        circuit.Together = null; // the workers', not this thread's
        var steps = new List<double>();
        for (var i = 0; i < (pauseMs == 0 ? 2_000 : 100); i++)
        {
            if (pauseMs > 0)
            {
                Thread.Sleep(pauseMs);
            }

            var start = Stopwatch.GetTimestamp();
            circuit.Step();
            steps.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
        }

        steps.Sort();
        return steps[steps.Count / 2];
    }
}
