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
                    "Find My reuses your existing BlueBubbles Mac server credentials. Configure BlueBubbles in Settings or open iCloud Find My.",
                    FindMyProtocol.ICloudFindMyUrl,
                    FindMyResponseState.AuthFailed),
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
                return new FindMyFetchResult(false, [], [], cap.Headline, cap, DateTimeOffset.Now);
            }

            return BuildResultFromParsedBody(body);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new FindMyFetchResult(
                false, [], [],
                "Find My request timed out.",
                new FindMyCapabilityStatus(
                    false,
                    "Server timed out",
                    "Your Mac server did not respond in time. Verify Tailscale connectivity or use iCloud Find My.",
                    FindMyProtocol.ICloudFindMyUrl,
                    FindMyResponseState.NetworkError),
                DateTimeOffset.Now);
        }
        catch (Exception ex)
        {
            string clean = ReliabilityHelpers.RedactDiagnosticsText(ex.Message);
            return new FindMyFetchResult(
                false, [], [],
                $"Find My error: {clean}",
                new FindMyCapabilityStatus(
                    false,
                    "Unable to reach BlueBubbles Find My endpoint",
                    clean,
                    FindMyProtocol.ICloudFindMyUrl,
                    FindMyResponseState.NetworkError),
                DateTimeOffset.Now);
        }
    }

    /// <summary>
    /// Triggers a live location refresh on the Mac server with a dedicated 45-second timeout,
    /// then parses the returned snapshot (distinguishing data:null cache failures from empty lists).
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
                return new FindMyFetchResult(false, [], [], cap.Headline, cap, DateTimeOffset.Now);
            }

            var parsed = FindMyProtocol.ParseDevicesResponse(body);
            if (parsed.State == FindMyResponseState.DataNullUnavailable)
            {
                // Some BlueBubbles versions return data:null on refresh even when GET has cached data; try GET once
                var fallback = await FetchDevicesAsync(ct);
                if (fallback.Ok && (fallback.Devices.Count > 0 || fallback.Items.Count > 0))
                {
                    return fallback;
                }
                return BuildResultFromParsed(parsed);
            }

            return BuildResultFromParsed(parsed);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new FindMyFetchResult(
                false, [], [],
                "Live Find My refresh timed out after 45s.",
                new FindMyCapabilityStatus(
                    false,
                    "Live refresh timed out (45s)",
                    "macOS Find My did not finish refreshing within 45 seconds. Try again or open iCloud Find My directly.",
                    FindMyProtocol.ICloudFindMyUrl,
                    FindMyResponseState.NetworkError),
                DateTimeOffset.Now);
        }
        catch (Exception ex)
        {
            string clean = ReliabilityHelpers.RedactDiagnosticsText(ex.Message);
            return new FindMyFetchResult(
                false, [], [],
                $"Refresh failed: {clean}",
                new FindMyCapabilityStatus(
                    false,
                    "Live refresh failed",
                    clean,
                    FindMyProtocol.ICloudFindMyUrl,
                    FindMyResponseState.NetworkError),
                DateTimeOffset.Now);
        }
    }

    private static FindMyFetchResult BuildResultFromParsedBody(string body) =>
        BuildResultFromParsed(FindMyProtocol.ParseDevicesResponse(body));

    private static FindMyFetchResult BuildResultFromParsed(FindMyParsedResponse parsed)
    {
        if (parsed.State == FindMyResponseState.DataNullUnavailable)
        {
            return new FindMyFetchResult(
                Ok: false,
                Devices: [],
                Items: [],
                StatusMessage: "Mac Find My cache unavailable (data: null)",
                Capability: new FindMyCapabilityStatus(
                    false,
                    "Mac Find My data unavailable",
                    $"{parsed.Diagnostic} On macOS Sonoma 14.x, open the Find My app on your Mac and verify BlueBubbles Full Disk Access / Private API permissions, or use iCloud Find My.",
                    FindMyProtocol.ICloudFindMyUrl,
                    FindMyResponseState.DataNullUnavailable),
                FetchedAt: DateTimeOffset.Now);
        }

        return new FindMyFetchResult(
            Ok: true,
            Devices: parsed.Devices,
            Items: parsed.Items,
            StatusMessage: parsed.Diagnostic,
            Capability: new FindMyCapabilityStatus(
                true,
                parsed.State == FindMyResponseState.Empty ? "No Find My Devices" : "Find My Connected",
                string.Empty,
                FindMyProtocol.ICloudFindMyUrl,
                parsed.State),
            FetchedAt: DateTimeOffset.Now);
    }
}
