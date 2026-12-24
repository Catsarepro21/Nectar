using System.Text.Json;

namespace Nectar.WinUI.Services;

public enum FindMyResponseState
{
    Success = 0,
    Empty = 1,
    DataNullUnavailable = 2,
    Unsupported = 3,
    AuthFailed = 4,
    NetworkError = 5,
    Timeout = 6,
    InvalidFormat = 7
}

public enum FindMyFreshness
{
    Online = 0,
    Stale = 1,
    Offline = 2,
    Unknown = 3
}

public sealed record FindMyDevice(
    string Id,
    string Name,
    string Model,
    bool IsItem,
    double? Latitude,
    double? Longitude,
    double? AccuracyMeters,
    double? BatteryLevel,
    string BatteryStatus,
    string LocationLabel,
    DateTimeOffset? LastSeen,
    bool IsOnline,
    FindMyFreshness Freshness = FindMyFreshness.Unknown);

public sealed record FindMyCapabilityStatus(
    bool IsSupported,
    string Headline,
    string Guidance,
    string FallbackUrl = FindMyProtocol.ICloudFindMyUrl,
    FindMyResponseState State = FindMyResponseState.Success);

public sealed record FindMyParsedResponse(
    FindMyResponseState State,
    List<FindMyDevice> Devices,
    List<FindMyDevice> Items,
    string Diagnostic);

public sealed record FindMyFetchResult(
    bool Ok,
    IReadOnlyList<FindMyDevice> Devices,
    IReadOnlyList<FindMyDevice> Items,
    string StatusMessage,
    FindMyCapabilityStatus Capability,
    DateTimeOffset FetchedAt);

/// <summary>
/// Platform-neutral Find My JSON parser, freshness &amp; capability classifier, and
/// selection rebinding helpers shared by FindMyService and xUnit tests.
/// Distinguishes data:null (Mac cache unavailable) from genuinely empty lists, never
/// fabricates devices, and never persists location history.
/// </summary>
public static class FindMyProtocol
{
    public const string ICloudFindMyUrl = "https://www.icloud.com/find";
    public static readonly TimeSpan RefreshRequestTimeout = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan FetchRequestTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan OnlineFreshnessThreshold = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan StaleFreshnessThreshold = TimeSpan.FromHours(6);

    public static (List<FindMyDevice> Devices, List<FindMyDevice> Items) ParseDevicesJson(string? json)
    {
        var res = ParseDevicesResponse(json);
        return (res.Devices, res.Items);
    }

    public static FindMyParsedResponse ParseDevicesResponse(string? json, DateTimeOffset? nowOverride = null)
    {
        var devices = new List<FindMyDevice>();
        var items = new List<FindMyDevice>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return new FindMyParsedResponse(
                FindMyResponseState.DataNullUnavailable,
                devices,
                items,
                "BlueBubbles returned an empty response body.");
        }

        DateTimeOffset now = nowOverride ?? DateTimeOffset.Now;
        JsonDocument? parsedDoc = TryParseJson(json);
        if (parsedDoc is null) return new FindMyParsedResponse(FindMyResponseState.InvalidFormat, devices, items, "BlueBubbles returned malformed JSON for Find My.");
        using var doc = parsedDoc;
        JsonElement listElem;

        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            listElem = doc.RootElement;
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            if (!doc.RootElement.TryGetProperty("data", out var dataElem))
            {
                return new FindMyParsedResponse(
                    FindMyResponseState.DataNullUnavailable,
                    devices,
                    items,
                    "BlueBubbles response omitted the 'data' field (Find My cache unavailable on Mac).");
            }
            if (dataElem.ValueKind == JsonValueKind.Null)
            {
                string serverMsg = GetString(doc.RootElement, "message")
                    ?? "BlueBubbles returned data: null — macOS Find My cache (Devices.data / Items.data) is unavailable on your Mac.";
                serverMsg += " On macOS Sonoma, open Apple's Find My app once on your Mac and ensure both Devices.data and Items.data exist in ~/Library/Caches/com.apple.findmy.fmipcore/.";
                return new FindMyParsedResponse(
                    FindMyResponseState.DataNullUnavailable,
                    devices,
                    items,
                    serverMsg);
            }
            if (dataElem.ValueKind != JsonValueKind.Array)
            {
                return new FindMyParsedResponse(
                    FindMyResponseState.InvalidFormat,
                    devices,
                    items,
                    "BlueBubbles returned an unexpected Find My payload format.");
            }
            listElem = dataElem;
        }
        else
        {
            return new FindMyParsedResponse(
                FindMyResponseState.DataNullUnavailable,
                devices,
                items,
                "Unexpected Find My JSON root.");
        }

        foreach (var el in listElem.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var parsed = ParseSingleEntry(el, now);
            if (parsed is null) continue;
            if (parsed.IsItem) items.Add(parsed);
            else devices.Add(parsed);
        }

        if (devices.Count == 0 && items.Count == 0)
        {
            return new FindMyParsedResponse(
                FindMyResponseState.Empty,
                devices,
                items,
                "Connected — server returned an empty Find My device list.");
        }

        return new FindMyParsedResponse(
            FindMyResponseState.Success,
            devices,
            items,
            $"Loaded {devices.Count} device(s) and {items.Count} item(s).");
    }

    /// <summary>
    /// Always rebinds the currently selected device to the fresh record from the latest
    /// refresh so coordinates, battery, accuracy, and Open-in-Maps never go stale.
    /// </summary>
    public static FindMyDevice? RebindSelectedDevice(string? previousSelectedId, IReadOnlyList<FindMyDevice> latest)
    {
        if (latest is null || latest.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(previousSelectedId))
        {
            var fresh = latest.FirstOrDefault(d => string.Equals(d.Id, previousSelectedId, StringComparison.OrdinalIgnoreCase));
            if (fresh is not null) return fresh;
        }
        return latest[0];
    }

    public static FindMyFreshness ClassifyFreshness(DateTimeOffset? lastSeen, bool hasCoordinates, DateTimeOffset now)
    {
        if (!hasCoordinates || lastSeen is null) return FindMyFreshness.Unknown;
        TimeSpan age = now - lastSeen.Value;
        if (age <= OnlineFreshnessThreshold) return FindMyFreshness.Online;
        if (age <= StaleFreshnessThreshold) return FindMyFreshness.Stale;
        return FindMyFreshness.Offline;
    }

    public static string GetDeviceGlyph(FindMyDevice dev)
    {
        if (dev.IsItem) return "\uE8EC"; // Tag/Item
        string m = $"{dev.Model} {dev.Name}".ToLowerInvariant();
        if (m.Contains("iphone")) return "\uE8EA";
        if (m.Contains("ipad")) return "\uE70A";
        if (m.Contains("macbook") || m.Contains("mac")) return "\uE7F8";
        if (m.Contains("watch")) return "\uE916";
        if (m.Contains("airpod") || m.Contains("beats")) return "\uE7F6";
        return "\uE707";
    }

    private static FindMyDevice? ParseSingleEntry(JsonElement el, DateTimeOffset now)
    {
        string id = GetString(el, "id")
            ?? GetString(el, "identifier")
            ?? GetString(el, "serialNumber")
            ?? GetString(el, "baUUID")
            ?? string.Empty;

        string name = GetString(el, "name")
            ?? GetString(el, "deviceDisplayName")
            ?? GetString(el, "rawDeviceModel")
            ?? string.Empty;

        if (string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(name))
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(name)) name = id;
        if (string.IsNullOrWhiteSpace(id)) id = name;

        string model = GetString(el, "deviceDisplayName")
            ?? GetString(el, "modelDisplayName")
            ?? GetString(el, "deviceClass")
            ?? GetString(el, "productType")
            ?? string.Empty;

        bool isItem = DetectIsItem(el, model);

        double? lat = null;
        double? lon = null;
        double? acc = null;
        DateTimeOffset? lastSeen = null;
        string locationLabel = string.Empty;

        if (el.TryGetProperty("location", out var loc) && loc.ValueKind == JsonValueKind.Object)
        {
            lat = GetDouble(loc, "latitude");
            lon = GetDouble(loc, "longitude");
            acc = GetDouble(loc, "horizontalAccuracy") ?? GetDouble(loc, "accuracy");
            long? ts = GetInt64(loc, "timeStamp") ?? GetInt64(loc, "timestamp");
            if (ts is > 0)
            {
                lastSeen = ts.Value > 10_000_000_000L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(ts.Value).ToLocalTime()
                    : DateTimeOffset.FromUnixTimeSeconds(ts.Value).ToLocalTime();
            }
            locationLabel = GetString(loc, "label") ?? GetString(loc, "positionType") ?? string.Empty;
        }
        else
        {
            lat = GetDouble(el, "latitude");
            lon = GetDouble(el, "longitude");
            acc = GetDouble(el, "horizontalAccuracy") ?? GetDouble(el, "accuracy");
        }

        if (el.TryGetProperty("address", out var addr) && addr.ValueKind == JsonValueKind.Object)
        {
            string formatted = GetString(addr, "formattedAddressLines")
                ?? GetString(addr, "mapItemFullAddress")
                ?? GetString(addr, "locality")
                ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(formatted))
            {
                locationLabel = formatted;
            }
        }
        else if (string.IsNullOrWhiteSpace(locationLabel))
        {
            locationLabel = GetString(el, "address") ?? string.Empty;
        }

        if (lastSeen is null)
        {
            long? fallbackTs = GetInt64(el, "lastSeen") ?? GetInt64(el, "dateUpdated");
            if (fallbackTs is > 0)
            {
                lastSeen = fallbackTs.Value > 10_000_000_000L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(fallbackTs.Value).ToLocalTime()
                    : DateTimeOffset.FromUnixTimeSeconds(fallbackTs.Value).ToLocalTime();
            }
        }

        double? battery = GetDouble(el, "batteryLevel");
        if (battery is > 1.0 and <= 100.0)
        {
            battery /= 100.0;
        }
        if (battery is < 0 or > 1.0)
        {
            battery = null;
        }

        string batteryStatus = GetString(el, "batteryStatus") ?? "Unknown";
        bool hasCoords = lat.HasValue && lon.HasValue;
        bool locationIsOld = el.TryGetProperty("location", out var locObj) && locObj.ValueKind == JsonValueKind.Object
            && locObj.TryGetProperty("isOld", out var isOldProp) && isOldProp.ValueKind == JsonValueKind.True;
        string? serverDeviceStatus = GetString(el, "deviceStatus");
        bool explicitOffline = string.Equals(serverDeviceStatus, "203", StringComparison.OrdinalIgnoreCase)
            || string.Equals(serverDeviceStatus, "offline", StringComparison.OrdinalIgnoreCase)
            || (el.TryGetProperty("isOnline", out var ioFalse) && ioFalse.ValueKind == JsonValueKind.False);
        bool explicitOnline = string.Equals(serverDeviceStatus, "200", StringComparison.OrdinalIgnoreCase)
            || string.Equals(serverDeviceStatus, "online", StringComparison.OrdinalIgnoreCase)
            || (el.TryGetProperty("isOnline", out var ioTrue) && ioTrue.ValueKind == JsonValueKind.True);

        var freshness = ClassifyFreshness(lastSeen, hasCoords, now);
        if (explicitOffline)
        {
            freshness = FindMyFreshness.Offline;
        }
        else if (locationIsOld && freshness == FindMyFreshness.Online)
        {
            freshness = FindMyFreshness.Stale;
        }
        bool isOnline = !explicitOffline && !locationIsOld && (explicitOnline || freshness == FindMyFreshness.Online);

        return new FindMyDevice(
            id,
            name,
            model,
            isItem,
            lat,
            lon,
            acc,
            battery,
            batteryStatus,
            locationLabel,
            lastSeen,
            isOnline,
            freshness);
    }

    private static bool DetectIsItem(JsonElement el, string model)
    {
        if (el.TryGetProperty("isItem", out var ii) && ii.ValueKind == JsonValueKind.True) return true;
        if (el.TryGetProperty("role", out var role) && role.ValueKind == JsonValueKind.Object) return true;
        if (el.TryGetProperty("serialNumber", out _) && el.TryGetProperty("productIdentifier", out _)) return true;
        string lowerModel = model.ToLowerInvariant();
        return lowerModel.Contains("airtag")
            || lowerModel.Contains("beacon")
            || lowerModel.Contains("accessory")
            || lowerModel.Contains("wallet");
    }

    public static FindMyCapabilityStatus EvaluateCapabilityError(int httpStatusCode, string? responseBody)
    {
        string body = (responseBody ?? string.Empty).Trim();
        string lower = body.ToLowerInvariant();

        if (httpStatusCode == 401 || httpStatusCode == 403)
        {
            return new FindMyCapabilityStatus(
                false,
                "BlueBubbles authentication failed",
                "Verify your BlueBubbles server password in Nectar Settings.",
                ICloudFindMyUrl,
                FindMyResponseState.AuthFailed);
        }

        if (httpStatusCode == 404 || httpStatusCode == 405 || httpStatusCode == 501 ||
            lower.Contains("not supported") || lower.Contains("private api") || lower.Contains("findmy"))
        {
            return new FindMyCapabilityStatus(
                false,
                "Find My API unavailable on this Mac server",
                "BlueBubbles Find My endpoints require a supported macOS Find My helper / Private API setup. You can open iCloud Find My in your browser as a fallback.",
                ICloudFindMyUrl,
                FindMyResponseState.Unsupported);
        }

        return new FindMyCapabilityStatus(
            false,
            $"Find My server returned HTTP {httpStatusCode}",
            "Ensure your Mac server is reachable over Tailscale and BlueBubbles is running, or open iCloud Find My directly.",
            ICloudFindMyUrl,
            FindMyResponseState.NetworkError);
    }

    public static string BuildGoogleMapsUrl(double latitude, double longitude) =>
        $"https://www.google.com/maps/search/?api=1&query={latitude.ToString("F6", System.Globalization.CultureInfo.InvariantCulture)},{longitude.ToString("F6", System.Globalization.CultureInfo.InvariantCulture)}";

    public static string FormatRelativeLastSeen(DateTimeOffset? lastSeen, DateTimeOffset now)
    {
        if (lastSeen is null) return "Location time unavailable";
        TimeSpan age = now - lastSeen.Value;
        if (age < TimeSpan.FromMinutes(1)) return "Just now";
        if (age < TimeSpan.FromHours(1)) return $"{(int)age.TotalMinutes}m ago";
        if (age < TimeSpan.FromDays(1)) return $"{(int)age.TotalHours}h ago";
        return $"{(int)age.TotalDays}d ago";
    }

    private static string? GetString(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.String) return v.GetString();
        if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > 0)
        {
            var parts = new List<string>();
            foreach (var p in v.EnumerateArray())
            {
                if (p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString()))
                {
                    parts.Add(p.GetString()!.Trim());
                }
            }
            return parts.Count > 0 ? string.Join(", ", parts) : null;
        }
        return null;
    }

    private static double? GetDouble(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && !double.IsNaN(d) && !double.IsInfinity(d))
            return d;
        return null;
    }

    private static JsonDocument? TryParseJson(string json) { try { return JsonDocument.Parse(json); } catch { return null; } }

    private static long? GetInt64(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long l)) return l;
        return null;
    }
}
