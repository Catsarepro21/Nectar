using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class ReleaseReadinessTests
{
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void SearchFitsSmallSecondaryMonitorAtEachScale(double scale)
    {
        var b = PalettePlacement.Fit(-1280, 20, 0, 700, (int)(640 * scale), (int)(496 * scale), 590, 8);
        Assert.True(b.X >= -1280 && b.Y >= 20);
        Assert.True(b.X + b.Width <= 0 && b.Y + b.Height <= 700);
        Assert.True(b.Width > 0 && b.Height > 0);
    }

    [Fact]
    public async Task WeatherWithoutLocationDoesNotRequestFabricatedForecast()
    {
        using var handler = new FixtureHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var http = new HttpClient(handler);
        using var weather = new WeatherService(http, false);
        await weather.RefreshAsync();
        Assert.False(weather.Current.IsLoaded);
        Assert.Equal("Offline", weather.Current.Location);
        Assert.Equal(2, handler.Uris.Count);
        Assert.All(handler.Uris, u => Assert.Equal("https", u.Scheme));
        Assert.DoesNotContain(handler.Uris, u => u.Host.Contains("open-meteo"));
    }

    [Fact]
    public async Task WeatherRetainsLastSnapshotOfflineAndRefreshesAfterReconnect()
    {
        bool offline = false;
        int temperature = 71;
        using var handler = new FixtureHandler(request =>
        {
            if (offline) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            string json = request.RequestUri!.Host == "ipwho.is"
                ? """{"success":true,"latitude":35.0,"longitude":-78.0,"city":"Fixture City"}"""
                : System.Text.Json.JsonSerializer.Serialize(new { current = new { temperature_2m = temperature, weather_code = 0, is_day = 1 } });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        });
        using var http = new HttpClient(handler);
        using var weather = new WeatherService(http, false);
        await weather.RefreshAsync(force: true);
        Assert.True(weather.Current.IsLoaded);
        Assert.Equal(71, weather.Current.TempFahrenheit);
        Assert.Equal("Fixture City", weather.Current.Location);
        offline = true;
        await weather.RefreshAsync(force: true);
        await weather.RefreshAsync(force: true);
        Assert.True(weather.Current.IsLoaded);
        Assert.Equal(71, weather.Current.TempFahrenheit);
        Assert.EndsWith(" (cached)", weather.Current.Condition);
        Assert.DoesNotContain("(cached) (cached)", weather.Current.Condition);
        offline = false;
        temperature = 74;
        await weather.RefreshAsync(force: true);
        Assert.Equal(74, weather.Current.TempFahrenheit);
        Assert.DoesNotContain("(cached)", weather.Current.Condition);
    }

    [Fact]
    public async Task AgentPipeRejectsOversizedCarriageReturns()
    {
        using var s = new MemoryStream(Encoding.UTF8.GetBytes(new string('\r', 8192) + "{\"agent\":\"ok\"}\n"));
        Assert.Null(await AgentHookService.ReadBoundedLineAsync(s, 8192, CancellationToken.None));
    }

    [Fact]
    public async Task AgentPipeParsesOrdinaryLine()
    {
        using var s = new MemoryStream(Encoding.UTF8.GetBytes("{\"agent\":\"ok\"}\r\n"));
        Assert.Equal("{\"agent\":\"ok\"}", await AgentHookService.ReadBoundedLineAsync(s, 8192, CancellationToken.None));
    }

    [Fact]
    public async Task PairedServerDoesNotFollowRedirectWithPrivatePayload()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync(deadline.Token);
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 }) { }
            byte[] redirect = Encoding.ASCII.GetBytes($"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{port}/other\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(redirect, deadline.Token);
        });
        using var client = PairedServerTransport.Create(TimeSpan.FromSeconds(5));
        using var response = await client.GetAsync($"http://127.0.0.1:{port}/private?password=fixture", deadline.Token);
        await server;
        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.False(listener.Pending());
    }

    private sealed class FixtureHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Uris { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Uris.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }
}
