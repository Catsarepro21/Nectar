using System.Net.Http;
using System.Text.Json;

namespace Nectar.WinUI.Services;

public sealed record WeatherSnapshot(
    bool IsLoaded,
    int TempFahrenheit,
    int FeelsLikeF,
    int HighF,
    int LowF,
    string Condition,
    string Location,
    string Glyph,
    int HumidityPercent = -1,
    int WindMph = -1,
    double UvIndex = -1.0,
    string Sunrise = "",
    string Sunset = "");

public sealed class WeatherService : IDisposable
{
    private static readonly HttpClient DefaultHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }) { Timeout = TimeSpan.FromSeconds(6) };
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Timer? _autoRefreshTimer;
    private readonly HttpClient _http;
    private DateTimeOffset _lastUpdated = DateTimeOffset.MinValue;
    private (double Lat, double Lon, string City, DateTimeOffset ResolvedAtUtc)? _cachedCoords;

    public WeatherService() : this(DefaultHttp, true) { }

    internal WeatherService(HttpClient http, bool automaticRefresh)
    {
        _http = http;
        if (!automaticRefresh) return;
        // RAM-only lazy 30-minute auto-refresh (retries in 2m if initial boot was offline; zero disk I/O)
        _autoRefreshTimer = new Timer(
            _ => _ = RefreshAsync(force: false),
            null,
            TimeSpan.FromMinutes(2),
            TimeSpan.FromMinutes(30));
    }

    public WeatherSnapshot Current { get; private set; } = new(false, 0, 0, 0, 0, "Loading...", "Local Weather", "\uE706");

    public event EventHandler<WeatherSnapshot>? WeatherChanged;

    public static int ConvertFahrenheitToCelsius(int tempF) =>
        (int)Math.Round((tempF - 32) * 5.0 / 9.0);

    public static string FormatTemp(int tempF, bool useCelsius, bool includeUnit = true)
    {
        int val = useCelsius ? ConvertFahrenheitToCelsius(tempF) : tempF;
        return includeUnit ? $"{val}°{(useCelsius ? "C" : "F")}" : $"{val}°";
    }

    public async Task RefreshAsync(bool force = false)
    {
        if (!force && Current.IsLoaded && DateTimeOffset.UtcNow - _lastUpdated < TimeSpan.FromMinutes(15))
        {
            return;
        }

        if (!await _refreshGate.WaitAsync(0)) return;
        try
        {
            double lat, lon;
            string city;
            if (!force && _cachedCoords is { } cached && DateTimeOffset.UtcNow - cached.ResolvedAtUtc < TimeSpan.FromHours(6))
            {
                lat = cached.Lat;
                lon = cached.Lon;
                city = cached.City;
            }
            else
            {
                var coordinates = await ResolveCoordinatesAsync();
                if (coordinates is not { } location) throw new HttpRequestException("Weather location unavailable.");
                (lat, lon, city) = location;
                if (!double.IsFinite(lat) || !double.IsFinite(lon) || Math.Abs(lat) > 90 || Math.Abs(lon) > 180)
                    throw new InvalidDataException("Invalid forecast coordinates.");
                _cachedCoords = (lat, lon, city, DateTimeOffset.UtcNow);
            }

            string url = FormattableString.Invariant($"https://api.open-meteo.com/v1/forecast?latitude={lat:F4}&longitude={lon:F4}&current=temperature_2m,apparent_temperature,relative_humidity_2m,wind_speed_10m,uv_index,weather_code,is_day&daily=temperature_2m_max,temperature_2m_min,sunrise,sunset&timezone=auto&forecast_days=1&temperature_unit=fahrenheit&wind_speed_unit=mph");
            using var resp = await _http.GetAsync(url);
            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync();

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("current", out var current) ||
                !current.TryGetProperty("temperature_2m", out var tempEl) || !tempEl.TryGetDouble(out double measuredTemperature))
                throw new InvalidDataException("Forecast is missing the current temperature.");
            int tempF = (int)Math.Round(measuredTemperature);
            int feelsF = current.TryGetProperty("apparent_temperature", out var appEl)
                ? (int)Math.Round(appEl.GetDouble())
                : tempF;
            int humidity = current.TryGetProperty("relative_humidity_2m", out var humEl) ? (int)Math.Round(humEl.GetDouble()) : -1;
            int windMph = current.TryGetProperty("wind_speed_10m", out var windEl) ? (int)Math.Round(windEl.GetDouble()) : -1;
            double uv = current.TryGetProperty("uv_index", out var uvEl) ? Math.Round(uvEl.GetDouble(), 1) : -1.0;
            int code = current.TryGetProperty("weather_code", out var codeEl) ? codeEl.GetInt32() : 0;
            bool isDay = !current.TryGetProperty("is_day", out var dayEl) || dayEl.GetInt32() == 1;

            int highF = tempF;
            int lowF = tempF;
            string sunrise = string.Empty;
            string sunset = string.Empty;
            if (doc.RootElement.TryGetProperty("daily", out var daily))
            {
                if (daily.TryGetProperty("temperature_2m_max", out var hiArr) && hiArr.GetArrayLength() > 0)
                    highF = (int)Math.Round(hiArr[0].GetDouble());
                if (daily.TryGetProperty("temperature_2m_min", out var loArr) && loArr.GetArrayLength() > 0)
                    lowF = (int)Math.Round(loArr[0].GetDouble());
                if (daily.TryGetProperty("sunrise", out var srArr) && srArr.GetArrayLength() > 0)
                    sunrise = srArr[0].GetString() ?? string.Empty;
                if (daily.TryGetProperty("sunset", out var ssArr) && ssArr.GetArrayLength() > 0)
                    sunset = ssArr[0].GetString() ?? string.Empty;
            }

            (string condition, string glyph) = MapWmoCode(code, isDay);

            Current = new WeatherSnapshot(true, tempF, feelsF, highF, lowF, condition, city, glyph, humidity, windMph, uv, sunrise, sunset);
            _lastUpdated = DateTimeOffset.UtcNow;
            WeatherChanged?.Invoke(this, Current);
        }
        catch
        {
            if (Current.IsLoaded)
            {
                if (!Current.Condition.EndsWith(" (cached)", StringComparison.Ordinal))
                    Current = Current with { Condition = Current.Condition + " (cached)" };
                WeatherChanged?.Invoke(this, Current);
            }
            else
            {
                bool isNight = DateTime.Now.Hour < 6 || DateTime.Now.Hour >= 19;
                Current = new WeatherSnapshot(false, 0, 0, 0, 0, "Unavailable", "Offline", isNight ? "\uE708" : "\uE753");
                WeatherChanged?.Invoke(this, Current);
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<(double Lat, double Lon, string City)?> ResolveCoordinatesAsync()
    {
        try
        {
            using var resp = await _http.GetAsync("https://ipwho.is/");
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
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
        catch { }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://ipapi.co/json/");
            req.Headers.UserAgent.ParseAdd("NectarWinUI/1.0");
            using var resp = await _http.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                if (doc.RootElement.TryGetProperty("latitude", out var latEl) &&
                    doc.RootElement.TryGetProperty("longitude", out var lonEl))
                {
                    string city = doc.RootElement.TryGetProperty("city", out var c) && !string.IsNullOrWhiteSpace(c.GetString())
                        ? c.GetString()!
                        : "Local Weather";
                    return (latEl.GetDouble(), lonEl.GetDouble(), city);
                }
            }
        }
        catch { }

        return null;
    }

    private static (string Condition, string Glyph) MapWmoCode(int code, bool isDay) => code switch
    {
        0 => ("Clear", isDay ? "\uE706" : "\uE708"),
        1 or 2 => ("Partly Cloudy", isDay ? "\uE753" : "\uE708"),
        3 => ("Overcast", "\uE753"),
        45 or 48 => ("Foggy", "\uE753"),
        51 or 53 or 55 or 61 or 63 or 65 or 80 or 81 or 82 => ("Rain", "\uE9C4"),
        71 or 73 or 75 or 77 or 85 or 86 => ("Snow", "\uE9C8"),
        95 or 96 or 99 => ("Thunderstorm", "\uE9C6"),
        _ => ("Fair", isDay ? "\uE706" : "\uE708"),
    };

    public void Dispose()
    {
        _autoRefreshTimer?.Dispose();
    }
}
