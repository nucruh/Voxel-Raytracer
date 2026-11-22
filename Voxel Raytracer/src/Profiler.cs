using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;

public static class Profiler
{
    public class ProfileResult
    {
        public long ticks;
        public long executions;

        public double TotalMilliseconds =>
            Interlocked.Read(ref ticks) * 1000.0 / Stopwatch.Frequency;

        public double AverageMilliseconds =>
            Interlocked.Read(ref executions) == 0
                ? 0
                : TotalMilliseconds / Interlocked.Read(ref executions);
    }

    private static readonly ConcurrentDictionary<string, ProfileResult> results = new();

    public static ConcurrentDictionary<string, ProfileResult> Results => results;

    public static long Start()
    {
        return Stopwatch.GetTimestamp();
    }

    public static void End(string name, long start)
    {
        long elapsed = Stopwatch.GetTimestamp() - start;

        ProfileResult result = results.GetOrAdd(
            name,
            _ => new ProfileResult()
        );

        Interlocked.Add(ref result.ticks, elapsed);
        Interlocked.Increment(ref result.executions);
    }

    public static void OutputResults()
    {
        foreach (var pair in results)
        {
            Console.WriteLine(
                $"{pair.Key} : {pair.Value.TotalMilliseconds:F3} ms"
            );
        }
    }

    public static void OutputCpuUtilization(double totalTimeMs, int coreCount)
    {
        foreach (var pair in results)
        {
            double cpuWorkMs = pair.Value.TotalMilliseconds;

            double utilization =
                cpuWorkMs / (totalTimeMs * coreCount) * 100.0;

            Console.WriteLine(
                $"{pair.Key} : {cpuWorkMs:F3} ms, {utilization:F1}%"
            );
        }
    }

    public static void Reset()
    {
        results.Clear();
    }
}