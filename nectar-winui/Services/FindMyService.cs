using System.Net.Http;

namespace Nectar.WinUI.Services;

/// <summary>
/// On-demand Find My client backed by the user's BlueBubbles macOS server.
/// Never polls in the background when the Find My window is closed, never persists
/// location history to disk, and never fabricates devices.
/// </summary>
public sealed class FindMyService
{
    private static readonly HttpClient FetchHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }) { Timeout = FindMyProtocol.FetchRequestTimeout };

    private static readonly HttpClient RefreshHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }) { Timeout = FindMyProtocol.RefreshRequestTimeout };

    public async Task<FindMyFetchResult> FetchDevicesAsync(CancellationToken ct = default)
    {
        string url = App.BlueBubbles.ServerUrl;
        string pwd = App.BlueBubbles.Password;
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(pwd))
        {
            return new FindMyFetchResult(
                Ok: false,
                Devices: [],
                Items: [],
                StatusMessage: "Configure BlueBubbles server URL & password in Settings first.",
                Capability: new FindMyCapabilityStatus(
                    false,
                    "BlueBubbles not configured",
                    "Find My reuses your existing BlueBubbles Mac server credentials. Configure BlueBubbles in Settings or open iCloud Find My."),
                FetchedAt: DateTimeOffset.Now);
        }

        try
        {
            string endpoint = $"{url.TrimEnd('/')}/api/v1/icloud/findmy/devices?password={Uri.EscapeDataString(pwd)}";
            using var resp = await FetchHttp.GetAsync(endpoint, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                var cap = FindMyProtocol.EvaluateCapabilityError((int)resp.StatusCode, body);
                return new FindMyFetchResult(
                    Ok: false,
                    Devices: [],
                    Items: [],
                    StatusMessage: cap.Headline,
                    Capability: cap,
                    FetchedAt: DateTimeOffset.Now);
            }

            var (devices, items) = FindMyProtocol.ParseDevicesJson(body);
            string summary = devices.Count + items.Count > 0
                ? $"Loaded {devices.Count} device(s) and {items.Count} item(s)"
                : "Connected — no Find My devices returned by server";

            return new FindMyFetchResult(
                Ok: true,
                Devices: devices,
                Items: items,
                StatusMessage: summary,
                Capability: new FindMyCapabilityStatus(true, "Find My Connected", string.Empty),
                FetchedAt: DateTimeOffset.Now);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new FindMyFetchResult(
                Ok: false,
                Devices: [],
                Items: [],
                StatusMessage: "Find My request timed out.",
                Capability: new FindMyCapabilityStatus(
                    false,
                    "Server timed out",
                    "Your Mac server did not respond in time. Verify Tailscale connectivity or use iCloud Find My."),
                FetchedAt: DateTimeOffset.Now);
        }
        catch (Exception ex)
        {
            string clean = ReliabilityHelpers.RedactDiagnosticsText(ex.Message);
            return new FindMyFetchResult(
                Ok: false,
                Devices: [],
                Items: [],
                StatusMessage: $"Find My error: {clean}",
                Capability: new FindMyCapabilityStatus(
                    false,
                    "Unable to reach BlueBubbles Find My endpoint",
                    clean),
                FetchedAt: DateTimeOffset.Now);
        }
    }

    /// <summary>
    /// Triggers a live location refresh on the Mac server with a dedicated 45-second timeout,
    /// then parses the returned snapshot (or falls back to GET devices if refresh returns empty).
    /// </summary>
    public async Task<FindMyFetchResult> RefreshDevicesAsync(CancellationToken ct = default)
    {
        string url = App.BlueBubbles.ServerUrl;
        string pwd = App.BlueBubbles.Password;
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(pwd))
        {
            return await FetchDevicesAsync(ct);
        }

        try
        {
            string endpoint = $"{url.TrimEnd('/')}/api/v1/icloud/findmy/devices/refresh?password={Uri.EscapeDataString(pwd)}";
            using var resp = await RefreshHttp.PostAsync(endpoint, content: null, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                var cap = FindMyProtocol.EvaluateCapabilityError((int)resp.StatusCode, body);
                return new FindMyFetchResult(
                    Ok: false,
                    Devices: [],
                    Items: [],
                    StatusMessage: cap.Headline,
                    Capability: cap,
                    FetchedAt: DateTimeOffset.Now);
            }

            var (devices, items) = FindMyProtocol.ParseDevicesJson(body);
            if (devices.Count == 0 && items.Count == 0)
            {
                return await FetchDevicesAsync(ct);
            }

            return new FindMyFetchResult(
                Ok: true,
                Devices: devices,
                Items: items,
                StatusMessage: $"Refreshed {devices.Count} device(s) and {items.Count} item(s)",
                Capability: new FindMyCapabilityStatus(true, "Find My Refreshed", string.Empty),
                FetchedAt: DateTimeOffset.Now);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new FindMyFetchResult(
                Ok: false,
                Devices: [],
                Items: [],
                StatusMessage: "Live Find My refresh timed out after 45s.",
                Capability: new FindMyCapabilityStatus(
                    false,
                    "Live refresh timed out (45s)",
                    "macOS Find My did not finish refreshing within 45 seconds. Try again or open iCloud Find My directly."),
                FetchedAt: DateTimeOffset.Now);
        }
        catch (Exception ex)
        {
            string clean = ReliabilityHelpers.RedactDiagnosticsText(ex.Message);
            return new FindMyFetchResult(
                Ok: false,
                Devices: [],
                Items: [],
                StatusMessage: $"Refresh failed: {clean}",
                Capability: new FindMyCapabilityStatus(
                    false,
                    "Live refresh failed",
                    clean),
                FetchedAt: DateTimeOffset.Now);
        }
    }
}
