using System.Net.Http;
using System.Text.Json;

namespace Nectar.WinUI.Services;

public sealed record WeatherSnapshot(
    bool IsLoaded,
    int TempFahrenheit,
    string Condition,
    string Location,
    string Glyph);

public sealed class WeatherService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };
    private DateTimeOffset _lastUpdated = DateTimeOffset.MinValue;

    public WeatherSnapshot Current { get; private set; } = new(false, 72, "Offline", "Local Weather", "\uE706");

    public event EventHandler<WeatherSnapshot>? WeatherChanged;

    public async Task RefreshAsync(bool force = false)
    {
        if (!force && Current.IsLoaded && DateTimeOffset.UtcNow - _lastUpdated < TimeSpan.FromMinutes(15))
        {
            return;
        }

        try
        {
            (double lat, double lon, string city) = await ResolveCoordinatesAsync();
            string url = $"https://api.open-meteo.com/v1/forecast?latitude={lat:F4}&longitude={lon:F4}&current=temperature_2m,weather_code&temperature_unit=fahrenheit";
            using var resp = await Http.GetAsync(url);
            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync();

            using var doc = JsonDocument.Parse(json);
            var current = doc.RootElement.GetProperty("current");
            int tempF = (int)Math.Round(current.GetProperty("temperature_2m").GetDouble());
            int code = current.GetProperty("weather_code").GetInt32();
            (string condition, string glyph) = MapWmoCode(code);

            Current = new WeatherSnapshot(true, tempF, condition, city, glyph);
            _lastUpdated = DateTimeOffset.UtcNow;
            WeatherChanged?.Invoke(this, Current);
        }
        catch
        {
            // Keep last valid or graceful offline fallback without crashing
            if (!Current.IsLoaded)
            {
                Current = new WeatherSnapshot(false, 72, "Unavailable", "Offline", "\uE753");
                WeatherChanged?.Invoke(this, Current);
            }
        }
    }

    private static async Task<(double Lat, double Lon, string City)> ResolveCoordinatesAsync()
    {
        try
        {
            using var resp = await Http.GetAsync("https://ipwho.is/");
            if (resp.IsSuccessStatusCode)
            {
                string json = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("success", out var ok) && ok.GetBoolean())
                {
                    double lat = doc.RootElement.GetProperty("latitude").GetDouble();
                    double lon = doc.RootElement.GetProperty("longitude").GetDouble();
                    string city = doc.RootElement.TryGetProperty("city", out var c) && !string.IsNullOrWhiteSpace(c.GetString())
                        ? c.GetString()!
                        : "Local Weather";
                    return (lat, lon, city);
                }
            }
        }
        catch
        {
        }

        // Graceful fallback coordinates (Raleigh/Morrisville area) if IP lookup is blocked
        return (35.8235, -78.8256, "Local Weather");
    }

    private static (string Condition, string Glyph) MapWmoCode(int code) => code switch
    {
        0 => ("Clear", "\uE706"),
        1 or 2 => ("Partly Cloudy", "\uE753"),
        3 => ("Overcast", "\uE753"),
        45 or 48 => ("Foggy", "\uE753"),
        51 or 53 or 55 or 61 or 63 or 65 or 80 or 81 or 82 => ("Rain", "\uE9C4"),
        71 or 73 or 75 or 77 or 85 or 86 => ("Snow", "\uE9C8"),
        95 or 96 or 99 => ("Thunderstorm", "\uE9C6"),
        _ => ("Fair", "\uE706"),
    };
}
