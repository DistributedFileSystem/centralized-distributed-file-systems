using System.Net;
using Dfs.Shared.Messages;

namespace Dfs.MetadataServer.Handlers;

/// <summary>
/// Selects replica locations for chunks across distinct Data Server hosts (laptops)
/// so that multiple replicas of a chunk are never placed on the same machine.
/// </summary>
public static class ChunkPlacement
{
    /// <summary>
    /// Extracts a normalized host identifier from a <c>host:port</c> (or <c>[ipv6]:port</c>) address.
    /// </summary>
    public static string ExtractHost(string address)
    {
        var trimmed = address.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.Empty;
        }

        string rawHost;
        if (trimmed.StartsWith('['))
        {
            var closeIdx = trimmed.IndexOf(']');
            rawHost = closeIdx > 1 ? trimmed[1..closeIdx] : trimmed.Trim('[', ']');
        }
        else
        {
            var firstColon = trimmed.IndexOf(':');
            var lastColon = trimmed.LastIndexOf(':');
            if (lastColon > 0 && firstColon == lastColon)
            {
                // Standard host:port
                rawHost = trimmed[..lastColon];
            }
            else if (lastColon > 0 && IPAddress.TryParse(trimmed, out _))
            {
                // Bare IPv6 address without port
                rawHost = trimmed;
            }
            else
            {
                rawHost = lastColon > 0 ? trimmed[..lastColon] : trimmed;
            }
        }

        rawHost = rawHost.Trim();
        if (IPAddress.TryParse(rawHost, out var ip))
        {
            if (IPAddress.IsLoopback(ip))
            {
                return "localhost";
            }
            return ip.ToString();
        }

        if (string.Equals(rawHost, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return "localhost";
        }

        return rawHost.ToLowerInvariant();
    }

    /// <summary>
    /// Returns the placement domain key for a Data Server address.
    /// When <paramref name="allowSameHostReplicas"/> is false, uses the normalized host so
    /// multiple processes on the same laptop share one placement domain.
    /// </summary>
    public static string GetPlacementDomain(string address, bool allowSameHostReplicas) =>
        allowSameHostReplicas ? address.Trim() : ExtractHost(address);

    /// <summary>
    /// Deduplicates alive Data Servers by endpoint address, keeping the entry with highest free bytes.
    /// </summary>
    public static IReadOnlyList<DataServerInfo> GetAliveServers(IReadOnlyList<DataServerInfo> allServers) =>
        allServers
            .Where(s => s.Status == DataServerStatus.Alive)
            .GroupBy(s => s.Address, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(s => s.FreeBytes).ThenBy(s => s.NodeId, StringComparer.Ordinal).First())
            .ToList();

    /// <summary>
    /// Counts the number of distinct placement domains among alive Data Servers.
    /// </summary>
    public static int CountDistinctDomains(IReadOnlyList<DataServerInfo> aliveServers, bool allowSameHostReplicas) =>
        aliveServers
            .Select(s => GetPlacementDomain(s.Address, allowSameHostReplicas))
            .Where(domain => !string.IsNullOrEmpty(domain))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

    /// <summary>
    /// Selects up to <paramref name="replicationFactor"/> Data Server addresses from distinct placement domains
    /// with at least <paramref name="requiredBytes"/> free capacity, ordered by highest remaining free bytes.
    /// </summary>
    /// <summary>
    /// Calculates usable cluster capacity in bytes for a heterogeneous cluster with replication factor
    /// <paramref name="replicationFactor"/> and fault tolerance of <paramref name="faultToleranceNodes"/> simultaneous node failures.
    /// </summary>
    public static long CalculateUsableClusterBytes(
        IReadOnlyList<DataServerInfo> aliveServers,
        int replicationFactor,
        int faultToleranceNodes = 1)
    {
        if (aliveServers is null || aliveServers.Count == 0 || replicationFactor < 1 || faultToleranceNodes < 0)
        {
            return 0L;
        }

        if (aliveServers.Count - faultToleranceNodes < replicationFactor)
        {
            return 0L;
        }

        var sorted = aliveServers
            .Select(s => Math.Max(0L, s.FreeBytes > 0 ? s.FreeBytes : s.CapacityBytes))
            .OrderByDescending(b => b)
            .Skip(faultToleranceNodes)
            .ToArray();

        if (sorted.Length < replicationFactor)
        {
            return 0L;
        }

        long totalSum = 0;
        foreach (var b in sorted)
        {
            totalSum += b;
        }

        if (replicationFactor == 1)
        {
            return totalSum;
        }

        var maxNode = sorted[0];
        var withoutMaxSum = totalSum - maxNode;
        return Math.Min(totalSum / replicationFactor, withoutMaxSum / (replicationFactor - 1));
    }

    public static string[] SelectReplicas(
        IReadOnlyList<DataServerInfo> aliveServers,
        IReadOnlyDictionary<string, long> remainingFreeBytes,
        long requiredBytes,
        int replicationFactor,
        bool allowSameHostReplicas)
    {
        static double FreeRatio(DataServerInfo server, long freeBytes) =>
            server.CapacityBytes > 0 ? (double)freeBytes / server.CapacityBytes : -1.0;

        return aliveServers
            .Select(s => (Server: s, FreeBytes: remainingFreeBytes.GetValueOrDefault(s.Address, 0L)))
            .Where(x => x.FreeBytes >= requiredBytes)
            .GroupBy(x => GetPlacementDomain(x.Server.Address, allowSameHostReplicas), StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(x => FreeRatio(x.Server, x.FreeBytes))
                .ThenByDescending(x => x.FreeBytes)
                .ThenBy(x => x.Server.Address, StringComparer.OrdinalIgnoreCase)
                .First())
            .OrderByDescending(x => FreeRatio(x.Server, x.FreeBytes))
            .ThenByDescending(x => x.FreeBytes)
            .ThenBy(x => x.Server.Address, StringComparer.OrdinalIgnoreCase)
            .Take(replicationFactor)
            .Select(x => x.Server.Address)
            .ToArray();
    }
}
