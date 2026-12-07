using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace WindControl;

internal sealed class HostLoad
{
    public double? Cpu { get; set; }
    public double? Memory { get; set; }
    public double? Gpu { get; set; }
    public long At { get; set; }
}

internal sealed class HostMetrics : IDisposable
{
    private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
    private readonly Task sampling;
    internal volatile HostLoad Current;

    internal HostMetrics()
    {
        var stop = lifetime.Token;
        sampling = Task.Run(() => Sample(stop));
    }

    private async Task Sample(CancellationToken stop)
    {
        var gpu = new Dictionary<string, PerformanceCounter>(StringComparer.Ordinal);
        DateTime discoverGpuAt = DateTime.MinValue;
        ulong previousIdle = 0, previousTotal = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                DateTime now = DateTime.UtcNow;
                if (now >= discoverGpuAt)
                {
                    discoverGpuAt = now.AddSeconds(45);
                    RefreshGpu(gpu);
                }
                double? cpu = null;
                if (GetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
                {
                    ulong total = kernel + user;
                    if (previousTotal > 0 && total > previousTotal && idle >= previousIdle)
                        cpu = Limit(1 - (idle - previousIdle) / (double)(total - previousTotal));
                    previousTotal = total;
                    previousIdle = idle;
                }
                var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
                double? ram = GlobalMemoryStatusEx(ref memory) && memory.Physical > 0
                    ? Limit(1 - memory.Available / (double)memory.Physical) : (double?)null;
                Current = new HostLoad { Cpu = cpu, Memory = ram, Gpu = ReadGpu(gpu), At = new DateTimeOffset(now).ToUnixTimeMilliseconds() };
                await Task.Delay(2500, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { foreach (var counter in gpu.Values) counter.Dispose(); }
    }

    private static double Limit(double level) => Math.Max(0, Math.Min(1, level));

    private static void RefreshGpu(Dictionary<string, PerformanceCounter> counters)
    {
        try
        {
            if (!PerformanceCounterCategory.Exists("GPU Engine")) return;
            var names = new PerformanceCounterCategory("GPU Engine").GetInstanceNames()
                .Where(name => name.Contains("_luid_") && name.Contains("_engtype_")).Take(128).ToArray();
            foreach (string vanished in counters.Keys.Except(names).ToArray())
            {
                counters[vanished].Dispose();
                counters.Remove(vanished);
            }
            foreach (string name in names.Where(name => !counters.ContainsKey(name)))
            {
                var counter = new PerformanceCounter("GPU Engine", "Utilization Percentage", name, true);
                try { counter.NextValue(); counters.Add(name, counter); }
                catch (Exception ex) when (CounterError(ex)) { counter.Dispose(); }
            }
        }
        catch (Exception ex) when (CounterError(ex)) { }
    }

    private static double? ReadGpu(Dictionary<string, PerformanceCounter> counters)
    {
        if (counters.Count == 0) return null;
        var engines = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var pair in counters)
        {
            string engine = pair.Key.Substring(pair.Key.IndexOf("_luid_", StringComparison.Ordinal));
            try
            {
                var usage = pair.Value.NextValue();
                if (float.IsNaN(usage) || float.IsInfinity(usage)) continue;
                engines.TryGetValue(engine, out double combined);
                engines[engine] = combined + usage * .01;
            }
            catch (Exception ex) when (CounterError(ex)) { }
        }
        return engines.Count == 0 ? (double?)null : Limit(engines.Values.Max());
    }

    private static bool CounterError(Exception ex) => ex is InvalidOperationException || ex is UnauthorizedAccessException ||
        ex is System.Security.SecurityException || ex is System.ComponentModel.Win32Exception || ex is ArgumentException;

    public void Dispose()
    {
        lifetime.Cancel();
        _ = sampling.ContinueWith(_ => lifetime.Dispose(), TaskScheduler.Default);
    }

    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        internal uint Length, Usage;
        internal ulong Physical, Available, Page, PageAvailable, Virtual, VirtualAvailable, Extended;
    }
}
