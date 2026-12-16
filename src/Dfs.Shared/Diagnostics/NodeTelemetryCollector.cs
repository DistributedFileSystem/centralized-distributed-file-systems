using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using Dfs.Shared.Messages;

namespace Dfs.Shared.Diagnostics;

/// <summary>
/// Thread-safe, zero-dependency process & container telemetry collector
/// (CPU %, cgroup-aware RAM, Network RX/TX B/s, active ops, error count, and sanitized log ring buffer).
/// </summary>
public sealed partial class NodeMetricsCollector
{
    public static NodeMetricsCollector Shared { get; } = new();

    private const int MaxLogEntries = 25;
    private readonly object _sync = new();
    private readonly Queue<string> _logs = new(MaxLogEntries + 1);
    private readonly DateTime _startedUtc = DateTime.UtcNow;

    private TimeSpan _lastCpuTime;
    private DateTime _lastSampleUtc;
    private long _lastNetRxBytes;
    private long _lastNetTxBytes;
    private bool _hasNetBaseline;

    private int _activeRequests;
    private long _errorCount;

    [GeneratedRegex(@"(?i)(token|password|secret|session)\s*=\s*\S+", RegexOptions.Compiled)]
    private static partial Regex SensitivePattern();

    public NodeMetricsCollector()
    {
        try
        {
            _lastCpuTime = Process.GetCurrentProcess().TotalProcessorTime;
        }
        catch
        {
            _lastCpuTime = TimeSpan.Zero;
        }

        _lastSampleUtc = DateTime.UtcNow;
        if (TryReadNetworkTotals(out var rx, out var tx))
        {
            _lastNetRxBytes = rx;
            _lastNetTxBytes = tx;
            _hasNetBaseline = true;
        }
    }

    public void IncrementActive() => Interlocked.Increment(ref _activeRequests);

    public void DecrementActive()
    {
        var value = Interlocked.Decrement(ref _activeRequests);
        if (value < 0) Interlocked.Exchange(ref _activeRequests, 0);
    }

    public void IncrementError() => Interlocked.Increment(ref _errorCount);

    public void RecordLog(string level, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;

        var sanitized = SensitivePattern().Replace(message.Trim(), "$1=[REDACTED]");
        if (sanitized.Length > 220)
        {
            sanitized = sanitized[..217] + "...";
        }

        var line = $"[{DateTime.UtcNow:HH:mm:ss}] [{level.ToUpperInvariant()}] {sanitized}";
        lock (_sync)
        {
            if (_logs.Count >= MaxLogEntries)
            {
                _logs.Dequeue();
            }
            _logs.Enqueue(line);
        }
    }

    public NodeTelemetry Capture()
    {
        var now = DateTime.UtcNow;
        double cpuPercent = 0;
        long ramUsed = 0;
        long ramTotal = 0;
        long rxPerSec = 0;
        long txPerSec = 0;
        List<string> logsSnapshot;

        lock (_sync)
        {
            var elapsedSec = Math.Max(0.1, (now - _lastSampleUtc).TotalSeconds);

            try
            {
                using var proc = Process.GetCurrentProcess();
                var currentCpu = proc.TotalProcessorTime;
                var cpuDeltaMs = (currentCpu - _lastCpuTime).TotalMilliseconds;
                var cores = Math.Max(1, Environment.ProcessorCount);
                cpuPercent = Math.Clamp(cpuDeltaMs / (elapsedSec * 1000.0 * cores) * 100.0, 0.0, 100.0);
                _lastCpuTime = currentCpu;
                ramUsed = proc.WorkingSet64;
            }
            catch
            {
                cpuPercent = 0;
            }

            try
            {
                var gcMem = GC.GetGCMemoryInfo();
                ramTotal = gcMem.TotalAvailableMemoryBytes > 0
                    ? gcMem.TotalAvailableMemoryBytes
                    : Math.Max(ramUsed, 1);
            }
            catch
            {
                ramTotal = Math.Max(ramUsed, 1);
            }

            if (TryReadNetworkTotals(out var rx, out var tx))
            {
                if (_hasNetBaseline && elapsedSec > 0)
                {
                    var dRx = Math.Max(0L, rx - _lastNetRxBytes);
                    var dTx = Math.Max(0L, tx - _lastNetTxBytes);
                    rxPerSec = (long)(dRx / elapsedSec);
                    txPerSec = (long)(dTx / elapsedSec);
                }
                _lastNetRxBytes = rx;
                _lastNetTxBytes = tx;
                _hasNetBaseline = true;
            }

            _lastSampleUtc = now;
            logsSnapshot = [.. _logs];
        }

        var uptime = Math.Max(0L, (long)(now - _startedUtc).TotalSeconds);
        return new NodeTelemetry(
            Math.Round(cpuPercent, 1),
            ramUsed,
            ramTotal,
            rxPerSec,
            txPerSec,
            uptime,
            Math.Max(0, Volatile.Read(ref _activeRequests)),
            Volatile.Read(ref _errorCount),
            now,
            new ValueList<string>(logsSnapshot));
    }

    private static bool TryReadNetworkTotals(out long rxBytes, out long txBytes)
    {
        rxBytes = 0;
        txBytes = 0;
        try
        {
            var nics = NetworkInterface.GetAllNetworkInterfaces();
            long nonLoopRx = 0, nonLoopTx = 0, anyRx = 0, anyTx = 0;
            var hasNonLoop = false;

            foreach (var nic in nics)
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                var stats = nic.GetIPStatistics();
                anyRx += stats.BytesReceived;
                anyTx += stats.BytesSent;
                if (nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                {
                    nonLoopRx += stats.BytesReceived;
                    nonLoopTx += stats.BytesSent;
                    hasNonLoop = true;
                }
            }

            rxBytes = hasNonLoop ? nonLoopRx : anyRx;
            txBytes = hasNonLoop ? nonLoopTx : anyTx;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
