using System.Net.Http;

namespace Nectar.WinUI.Services;

/// <summary>Requests carrying a paired server credential must stay at the configured endpoint.</summary>
internal static class PairedServerTransport
{
    internal static HttpClient Create(TimeSpan timeout) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }) { Timeout = timeout };
}
