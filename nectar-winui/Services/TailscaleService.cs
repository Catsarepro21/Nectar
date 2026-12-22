using System.Diagnostics;
using System.Text.Json;

namespace Nectar.WinUI.Services;

public sealed record TailscalePeer(
    string HostName,
    string DnsName,
    string IpAddress,
    string Os,
    bool Online,
    bool IsSelf);

/// <summary>
/// Lazily queries `tailscale status --json` strictly when invoked from Spotlight (`ts`),
/// with a short in-memory cache (15s) and zero background polling.
/// </summary>
public static class TailscaleService
{
    private static readonly object CacheLock = new();
    private static DateTime _lastFetchUtc = DateTime.MinValue;
    private static IReadOnlyList<TailscalePeer> _cached = Array.Empty<TailscalePeer>();

    public static IReadOnlyList<TailscalePeer> GetPeers(string? filter = null, int maxResults = 8)
    {
        IReadOnlyList<TailscalePeer> peers;
        lock (CacheLock)
        {
            if ((DateTime.UtcNow - _lastFetchUtc).TotalSeconds < 15 && _cached.Count > 0)
            {
                peers = _cached;
            }
            else
            {
                peers = QueryTailscaleCli();
                _cached = peers;
                _lastFetchUtc = DateTime.UtcNow;
            }
        }

        string q = (filter ?? string.Empty).Trim();
        return peers
            .Where(p => string.IsNullOrEmpty(q) ||
                        p.HostName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        p.DnsName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        p.IpAddress.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        p.Os.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.Online)
            .ThenBy(p => p.IsSelf)
            .ThenBy(p => p.HostName, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToList();
    }

    private static IReadOnlyList<TailscalePeer> QueryTailscaleCli()
    {
        try
        {
            var psi = new ProcessStartInfo("tailscale", "status --json")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return Array.Empty<TailscalePeer>();
            string output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(1500) || proc.ExitCode != 0)
                return Array.Empty<TailscalePeer>();
            return ParseStatusJson(output);
        }
        catch
        {
            return Array.Empty<TailscalePeer>();
        }
    }

    public static IReadOnlyList<TailscalePeer> ParseStatusJson(string json)
    {
        var peers = new List<TailscalePeer>();
        if (string.IsNullOrWhiteSpace(json)) return peers;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("Self", out var selfEl) && selfEl.ValueKind == JsonValueKind.Object)
            {
                var selfPeer = ReadPeer(selfEl, isSelf: true);
                if (selfPeer is not null) peers.Add(selfPeer);
            }

            if (root.TryGetProperty("Peer", out var peerMap) && peerMap.ValueKind == JsonValueKind.Object)
            {
                foreach (var kv in peerMap.EnumerateObject())
                {
                    if (kv.Value.ValueKind == JsonValueKind.Object)
                    {
                        var peer = ReadPeer(kv.Value, isSelf: false);
                        if (peer is not null) peers.Add(peer);
                    }
                }
            }
        }
        catch
        {
            // Ignore invalid JSON
        }

        return peers;
    }

    private static TailscalePeer? ReadPeer(JsonElement el, bool isSelf)
    {
        string host = el.TryGetProperty("HostName", out var h) && h.ValueKind == JsonValueKind.String
            ? (h.GetString() ?? string.Empty).Trim()
            : string.Empty;
        string dns = el.TryGetProperty("DNSName", out var d) && d.ValueKind == JsonValueKind.String
            ? (d.GetString() ?? string.Empty).Trim().TrimEnd('.')
            : string.Empty;
        string os = el.TryGetProperty("OS", out var o) && o.ValueKind == JsonValueKind.String
            ? (o.GetString() ?? string.Empty).Trim()
            : string.Empty;
        bool online = isSelf || (el.TryGetProperty("Online", out var on) && on.ValueKind == JsonValueKind.True);

        string ip = string.Empty;
        if (el.TryGetProperty("TailscaleIPs", out var ips) && ips.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in ips.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string candidate = item.GetString() ?? string.Empty;
                    if (candidate.Contains('.'))
                    {
                        ip = candidate;
                        break;
                    }
                    if (string.IsNullOrEmpty(ip)) ip = candidate;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(host) && string.IsNullOrWhiteSpace(ip))
            return null;

        return new TailscalePeer(
            string.IsNullOrWhiteSpace(host) ? ip : host,
            dns,
            ip,
            os,
            online,
            isSelf);
    }
}
