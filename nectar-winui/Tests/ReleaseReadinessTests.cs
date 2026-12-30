using System.Net;
using System.Net.Http;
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
