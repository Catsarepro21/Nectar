using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Nectar.NekoDropBridge;

internal static class Program
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMilliseconds(900) };
    private static string _endpoint = "http://127.0.0.1:49271/nekodrop/state";
    private static string _serviceState = "ready";
    private static string _networkState = "unknown";

    public static async Task<int> Main()
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = Encoding.UTF8;

        // Blocking ReadLineAsync yields 0% idle CPU between NekoDrop JSON-line events.
        while (true)
        {
            string? line = await Console.In.ReadLineAsync();
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string type = root.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String
                    ? tEl.GetString() ?? string.Empty
                    : string.Empty;

                if (type.Equals("quit", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                if (type.Equals("config", StringComparison.OrdinalIgnoreCase))
                {
                    if (root.TryGetProperty("port", out var pEl) && pEl.TryGetInt32(out int port) && port is > 1023 and < 65536)
                    {
                        _endpoint = $"http://127.0.0.1:{port}/nekodrop/state";
                    }
                    continue;
                }

                if (type.Equals("service_state", StringComparison.OrdinalIgnoreCase))
                {
                    if (root.TryGetProperty("state", out var sEl) && sEl.ValueKind == JsonValueKind.String)
                    {
                        _serviceState = Sanitize(sEl.GetString(), "ready");
                    }
                    await ForwardSnapshotAsync();
                    continue;
                }

                if (type.Equals("network", StringComparison.OrdinalIgnoreCase))
                {
                    if (root.TryGetProperty("state", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                    {
                        _networkState = Sanitize(nEl.GetString(), "unknown");
                    }
                    else if (root.TryGetProperty("online", out var oEl) && (oEl.ValueKind is JsonValueKind.True or JsonValueKind.False))
                    {
                        _networkState = oEl.GetBoolean() ? "online" : "offline";
                    }
                    await ForwardSnapshotAsync();
                }
            }
            catch
            {
                // Ignore malformed event lines without terminating the bridge process.
            }
        }

        return 0;
    }

    private static string Sanitize(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        string trimmed = value.Trim();
        return trimmed.Length > 48 ? trimmed[..48] : trimmed;
    }

    private static async Task ForwardSnapshotAsync()
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                api = 3,
                plugin = "com.catsarepro.nectar-bridge",
                serviceState = _serviceState,
                networkState = _networkState,
                timestampUtc = DateTimeOffset.UtcNow.ToString("O")
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var _ = await Http.PostAsync(_endpoint, content);
        }
        catch
        {
            // Nectar may not be running; silently ignore transient loopback failures.
        }
    }
}
