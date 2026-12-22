using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Nectar.WinUI.Services;

public sealed record AdGuardStatus(
    bool ProtectionEnabled,
    string Version,
    string Detail);

/// <summary>
/// Strictly on-demand AdGuard Home HTTP API client (e.g. Raspberry Pi over Tailscale).
/// Dormant until configured — zero background polling, zero idle network/disk I/O.
/// </summary>
public static class AdGuardHomeService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };

    public static string NormalizeBaseUrl(string? rawUrl)
    {
        string trimmed = (rawUrl ?? string.Empty).Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(trimmed)) return string.Empty;
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed;
        }
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.GetLeftPart(UriPartial.Authority).TrimEnd('/')
            : string.Empty;
    }

    public static string BuildProtectionPayload(bool enabled, int durationMinutes = 0)
    {
        if (!enabled && durationMinutes > 0)
        {
            long durationMs = durationMinutes * 60L * 1000L;
            return JsonSerializer.Serialize(new { enabled = false, duration = durationMs });
        }
        return JsonSerializer.Serialize(new { enabled });
    }

    public static AdGuardStatus? ParseStatusJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            bool enabled = root.TryGetProperty("protection_enabled", out var pEl) && pEl.ValueKind == JsonValueKind.True;
            string version = root.TryGetProperty("version", out var vEl) && vEl.ValueKind == JsonValueKind.String
                ? (vEl.GetString() ?? string.Empty).Trim()
                : string.Empty;
            string detail = enabled
                ? (string.IsNullOrEmpty(version) ? "Protection Active" : $"Protection Active · {version}")
                : "Protection Paused";
            return new AdGuardStatus(enabled, version, detail);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<(bool Ok, AdGuardStatus? Status, string Message)> GetStatusAsync(string? rawUrl, string? username, string? password)
    {
        string baseUrl = NormalizeBaseUrl(rawUrl);
        if (string.IsNullOrEmpty(baseUrl))
            return (false, null, "Set AdGuard Home URL in Settings first");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/control/status");
            ApplyBasicAuth(req, username, password);
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
                return (false, null, $"AdGuard HTTP {(int)resp.StatusCode}");
            string body = await resp.Content.ReadAsStringAsync();
            var status = ParseStatusJson(body);
            return status is not null
                ? (true, status, status.Detail)
                : (false, null, "Unexpected AdGuard response");
        }
        catch (Exception ex)
        {
            return (false, null, $"AdGuard unreachable: {ex.Message}");
        }
    }

    public static async Task<(bool Ok, string Message)> SetProtectionAsync(
        string? rawUrl,
        string? username,
        string? password,
        bool enabled,
        int pauseMinutes = 0)
    {
        string baseUrl = NormalizeBaseUrl(rawUrl);
        if (string.IsNullOrEmpty(baseUrl))
            return (false, "Set AdGuard Home URL in Settings first");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/control/protection")
            {
                Content = new StringContent(BuildProtectionPayload(enabled, pauseMinutes), Encoding.UTF8, "application/json")
            };
            ApplyBasicAuth(req, username, password);
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
                return (false, $"AdGuard HTTP {(int)resp.StatusCode}");

            return enabled
                ? (true, "AdGuard Home protection re-enabled")
                : (true, pauseMinutes > 0 ? $"AdGuard paused for {pauseMinutes} min" : "AdGuard protection paused");
        }
        catch (Exception ex)
        {
            return (false, $"AdGuard request failed: {ex.Message}");
        }
    }

    private static void ApplyBasicAuth(HttpRequestMessage req, string? username, string? password)
    {
        if (string.IsNullOrWhiteSpace(username)) return;
        string token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username.Trim()}:{password ?? string.Empty}"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
    }
}
