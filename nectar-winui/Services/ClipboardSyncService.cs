using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Nectar.WinUI.Interop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Nectar.WinUI.Services;

/// <summary>
/// Event-driven Windows &lt;-&gt; macOS Universal Clipboard bridge over LAN / Tailscale.
/// Completely dormant (zero sockets, zero timers, zero CPU) until Enabled + PeerUrl + Secret are configured.
/// </summary>
public sealed class ClipboardSyncService : IDisposable
{
    public const int DefaultListenPort = 52917;
    public const int MaxPayloadBytes = 10 * 1024 * 1024; // 10 MB cap
    public const long MaxTimestampSkewSeconds = 90;

    private const string ExcludeFromMonitorFormat = "ExcludeClipboardContentFromMonitorProcessing";
    private const string CanIncludeInHistoryFormat = "CanIncludeInClipboardHistory";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(5)
    };


    private readonly object _sync = new();
    private readonly Dictionary<string, DateTimeOffset> _seenReplaySigs = new(StringComparer.Ordinal);
    private CancellationTokenSource? _listenerCts;
    private TcpListener? _listener;
    private DispatcherQueue? _uiDispatcher;
    private bool _clipboardHooked;

    private string _lastRemoteHash = string.Empty;
    private DateTimeOffset _lastRemoteAt = DateTimeOffset.MinValue;
    private string _lastPushedHash = string.Empty;

    public bool Enabled { get; private set; }
    public string PeerUrl { get; private set; } = string.Empty;
    public int ListenPort { get; private set; } = DefaultListenPort;
    public string SharedSecret { get; private set; } = string.Empty;
    public string StatusMessage { get; private set; } = "Dormant (not configured)";

    public event EventHandler<string>? RemoteClipboardApplied;
    public event EventHandler? StatusChanged;

    private static string SecretFilePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Nectar",
            "clipsync.dpapi");

    public void Initialize(DispatcherQueue uiDispatcher)
    {
        _uiDispatcher = uiDispatcher;
        LoadSecretFromDpapi();
        if (Enabled)
        {
            StartListenerAndHook();
        }
    }

    public void Configure(bool enabled, string? peerUrl, int listenPort, string? sharedSecret, bool persistSecret = true)
    {
        string cleanUrl = NormalizePeerUrl(peerUrl);
        int port = listenPort is >= 1024 and <= 65535 ? listenPort : DefaultListenPort;

        if (sharedSecret is null && string.IsNullOrEmpty(SharedSecret))
        {
            LoadSecretFromDpapi();
        }

        lock (_sync)
        {
            Enabled = enabled;
            PeerUrl = cleanUrl;
            ListenPort = port;
            if (sharedSecret is not null)
            {
                SharedSecret = sharedSecret.Trim();
            }
        }

        if (persistSecret && sharedSecret is not null)
        {
            SaveSecretToDpapi(SharedSecret);
        }

        StopListener();
        if (Enabled && !string.IsNullOrEmpty(SharedSecret))
        {
            StartListenerAndHook();
        }
        else
        {
            SetStatus(Enabled ? "Set shared secret to enable sync" : "Dormant (disabled)");
        }
    }

    public static string GenerateSharedSecret() => ClipboardSyncProtocol.GenerateSharedSecret();
    public static string NormalizePeerUrl(string? url) => ClipboardSyncProtocol.NormalizePeerUrl(url);
    public static string ComputePayloadHash(byte[] payload) => ClipboardSyncProtocol.ComputePayloadHash(payload);
    public static string ComputeHmacSignature(string secret, string timestampSeconds, byte[] payload) => ClipboardSyncProtocol.ComputeHmacSignature(secret, timestampSeconds, payload);
    public static bool VerifyHmacSignature(string secret, string? timestampHeader, string? signatureHeader, byte[] payload, DateTimeOffset nowUtc) => ClipboardSyncProtocol.VerifyHmacSignature(secret, timestampHeader, signatureHeader, payload, nowUtc);

    public async Task<(bool Ok, string Message)> TestConnectionAsync()
    {
        string url;
        string secret;
        lock (_sync)
        {
            url = PeerUrl;
            secret = SharedSecret;
        }

        if (string.IsNullOrEmpty(url)) return (false, "Enter Mac peer URL first");
        if (string.IsNullOrEmpty(secret)) return (false, "Set shared secret first");

        try
        {
            string ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            string sig = ComputeHmacSignature(secret, ts, []);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{url}/health");
            req.Headers.TryAddWithoutValidation("X-Nectar-Ts", ts);
            req.Headers.TryAddWithoutValidation("X-Nectar-Sig", sig);

            using var resp = await Http.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                SetStatus($"Connected to {url}");
                return (true, $"Connected ({(int)resp.StatusCode})");
            }
            return (false, $"Peer returned HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            return (false, $"Unreachable: {ex.Message}");
        }
    }

    private void StartListenerAndHook()
    {
        try
        {
            if (!_clipboardHooked)
            {
                Clipboard.ContentChanged += OnLocalClipboardChanged;
                _clipboardHooked = true;
            }
        }
        catch { }

        try
        {
            _listenerCts = new CancellationTokenSource();
            var ct = _listenerCts.Token;
            var listener = new TcpListener(IPAddress.Any, ListenPort);
            listener.ExclusiveAddressUse = true;
            listener.Start();
            _listener = listener;
            SetStatus($"Listening on :{ListenPort}");

            _ = Task.Run(() => AcceptLoopAsync(listener, ct), ct);
        }
        catch (Exception ex)
        {
            SetStatus($"Listener error: {ex.Message}");
            Win32InteropHelper.Log($"ClipboardSyncService StartListener error: {ex.Message}");
        }
    }

    private void StopListener()
    {
        try { _listenerCts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        _listenerCts?.Dispose();
        _listenerCts = null;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                client?.Dispose();
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using var stream = client.GetStream();

                // Read HTTP headers up to \r\n\r\n (cap 16 KB)
                using var headerMs = new MemoryStream();
                byte[] buf = new byte[4096];
                int headerEndIndex = -1;

                while (headerMs.Length < 16384)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct);
                    if (n <= 0) return;
                    headerMs.Write(buf, 0, n);
                    headerEndIndex = FindHeaderEnd(headerMs.GetBuffer(), (int)headerMs.Length);
                    if (headerEndIndex >= 0) break;
                }

                if (headerEndIndex < 0)
                {
                    await WriteHttpResponseAsync(stream, 400, "Bad Request", "{\"ok\":false}", ct);
                    return;
                }

                byte[] raw = headerMs.GetBuffer();
                int totalRead = (int)headerMs.Length;
                string headerText = Encoding.ASCII.GetString(raw, 0, headerEndIndex);
                string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0)
                {
                    await WriteHttpResponseAsync(stream, 400, "Bad Request", "{\"ok\":false}", ct);
                    return;
                }

                string[] reqLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (reqLine.Length < 2)
                {
                    await WriteHttpResponseAsync(stream, 400, "Bad Request", "{\"ok\":false}", ct);
                    return;
                }

                string method = reqLine[0].ToUpperInvariant();
                string path = reqLine[1];
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon > 0)
                    {
                        headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                    }
                }

                if (headers.ContainsKey("Transfer-Encoding"))
                {
                    await WriteHttpResponseAsync(stream, 501, "Not Implemented", "{\"ok\":false,\"error\":\"chunked_unsupported\"}", ct);
                    return;
                }

                int contentLength = 0;
                if (headers.TryGetValue("Content-Length", out string? clStr))
                {
                    if (!int.TryParse(clStr, out contentLength))
                    {
                        await WriteHttpResponseAsync(stream, 400, "Bad Request", "{\"ok\":false,\"error\":\"invalid_content_length\"}", ct);
                        return;
                    }
                }

                if (contentLength < 0 || contentLength > MaxPayloadBytes)
                {
                    await WriteHttpResponseAsync(stream, 413, "Payload Too Large", "{\"ok\":false}", ct);
                    return;
                }

                int bodyStart = headerEndIndex + 4;
                int alreadyReadBody = Math.Max(0, totalRead - bodyStart);
                byte[] body = new byte[contentLength];
                if (alreadyReadBody > 0 && contentLength > 0)
                {
                    int copyLen = Math.Min(alreadyReadBody, contentLength);
                    System.Buffer.BlockCopy(raw, bodyStart, body, 0, copyLen);
                }

                int bodyOffset = Math.Min(alreadyReadBody, contentLength);
                while (bodyOffset < contentLength)
                {
                    int n = await stream.ReadAsync(body.AsMemory(bodyOffset, contentLength - bodyOffset), ct);
                    if (n <= 0) break;
                    bodyOffset += n;
                }

                if (bodyOffset < contentLength)
                {
                    await WriteHttpResponseAsync(stream, 400, "Bad Request", "{\"ok\":false,\"error\":\"truncated_body\"}", ct);
                    return;
                }

                string secret;
                lock (_sync) secret = SharedSecret;

                headers.TryGetValue("X-Nectar-Ts", out string? ts);
                headers.TryGetValue("X-Nectar-Sig", out string? sig);

                var nowUtc = DateTimeOffset.UtcNow;
                if (!VerifyHmacSignature(secret, ts, sig, body, nowUtc))
                {
                    await WriteHttpResponseAsync(stream, 401, "Unauthorized", "{\"ok\":false,\"error\":\"invalid_signature\"}", ct);
                    return;
                }

                // Bounded replay cache for mutating /clip requests within the ±90s HMAC skew window
                if (method == "POST" && (path == "/clip" || path.StartsWith("/remote/", StringComparison.Ordinal)) && !string.IsNullOrEmpty(ts) && !string.IsNullOrEmpty(sig))
                {
                    string replayKey = $"{ts}:{sig.ToLowerInvariant()}";
                    bool isReplay = false;
                    lock (_sync)
                    {
                        var cutoff = nowUtc.AddSeconds(-(ClipboardSyncProtocol.MaxTimestampSkewSeconds * 2));
                        if (_seenReplaySigs.Count > 64)
                        {
                            var expired = _seenReplaySigs.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList();
                            foreach (var k in expired) _seenReplaySigs.Remove(k);
                        }
                        if (_seenReplaySigs.ContainsKey(replayKey))
                        {
                            isReplay = true;
                        }
                        else
                        {
                            _seenReplaySigs[replayKey] = nowUtc;
                        }
                    }
                    if (isReplay)
                    {
                        await WriteHttpResponseAsync(stream, 200, "OK", "{\"ok\":true,\"replayed\":true}", ct);
                        return;
                    }
                }

                if (method == "GET" && path == "/health")
                {
                    string json = JsonSerializer.Serialize(new { ok = true, host = Environment.MachineName });
                    await WriteHttpResponseAsync(stream, 200, "OK", json, ct);
                    return;
                }

                if (method == "POST" && path == "/clip")
                {
                    headers.TryGetValue("X-Nectar-Type", out string? clipType);
                    clipType = string.IsNullOrWhiteSpace(clipType) ? "text/plain" : clipType.Trim().ToLowerInvariant();
                    await ApplyRemoteClipboardAsync(clipType, body);
                    await WriteHttpResponseAsync(stream, 200, "OK", "{\"ok\":true}", ct);
                    return;
                }

                // Authenticated Tailscale Remote Control endpoints (zero UDP broadcast, survives Windows Sleep/Resume)
                if (method == "POST" && path == "/remote/media")
                {
                    string action = Encoding.UTF8.GetString(body).Trim().ToLowerInvariant();
                    if (action is "next") _ = App.Media.SkipNextAsync();
                    else if (action is "prev" or "previous") _ = App.Media.SkipPreviousAsync();
                    else _ = App.Media.TogglePlayPauseAsync();
                    await WriteHttpResponseAsync(stream, 200, "OK", "{\"ok\":true,\"action\":\"media\"}", ct);
                    return;
                }

                if (method == "POST" && path == "/remote/lock")
                {
                    Win32InteropHelper.LockWorkStation();
                    await WriteHttpResponseAsync(stream, 200, "OK", "{\"ok\":true,\"action\":\"lock\"}", ct);
                    return;
                }

                if (method == "POST" && path == "/remote/keepawake")
                {
                    string mode = Encoding.UTF8.GetString(body).Trim().ToLowerInvariant();
                    if (mode is "off" or "0") App.KeepAwake.Disable();
                    else if (mode is "30") App.KeepAwake.Enable(KeepAwakeDuration.Minutes30);
                    else if (mode is "60" or "1h") App.KeepAwake.Enable(KeepAwakeDuration.Hours1);
                    else if (mode is "120" or "2h") App.KeepAwake.Enable(KeepAwakeDuration.Hours2);
                    else if (mode is "240" or "4h") App.KeepAwake.Enable(KeepAwakeDuration.Hours4);
                    else App.KeepAwake.Enable(KeepAwakeDuration.Indefinite);
                    await WriteHttpResponseAsync(stream, 200, "OK", "{\"ok\":true,\"action\":\"keepawake\"}", ct);
                    return;
                }

                await WriteHttpResponseAsync(stream, 404, "Not Found", "{\"ok\":false}", ct);
            }
            catch { }
        }
    }

    private static int FindHeaderEnd(byte[] buf, int len)
    {
        for (int i = 0; i <= len - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static async Task WriteHttpResponseAsync(NetworkStream stream, int code, string reason, string jsonBody, CancellationToken ct)
    {
        byte[] bodyBytes = Encoding.UTF8.GetBytes(jsonBody);
        string head = $"HTTP/1.1 {code} {reason}\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
        byte[] headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes, ct);
        await stream.WriteAsync(bodyBytes, ct);
        await stream.FlushAsync(ct);
    }

    private Task ApplyRemoteClipboardAsync(string clipType, byte[] payload)
    {
        if (payload.Length == 0 || _uiDispatcher is null) return Task.CompletedTask;

        string hash = ComputePayloadHash(payload);
        lock (_sync)
        {
            _lastRemoteHash = hash;
            _lastRemoteAt = DateTimeOffset.UtcNow;
        }

        var tcs = new TaskCompletionSource();
        bool enqueued = _uiDispatcher.TryEnqueue(async () =>
        {
            try
            {
                var pkg = new DataPackage();
                if (clipType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    var ras = new InMemoryRandomAccessStream();
                    using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
                    {
                        writer.WriteBytes(payload);
                        await writer.StoreAsync();
                        writer.DetachStream();
                    }
                    ras.Seek(0);
                    pkg.SetBitmap(RandomAccessStreamReference.CreateFromStream(ras));
                    Clipboard.SetContent(pkg);
                    Clipboard.Flush();
                    RemoteClipboardApplied?.Invoke(this, "Image synced from Mac");
                }
                else
                {
                    string text = Encoding.UTF8.GetString(payload);
                    if (!string.IsNullOrEmpty(text))
                    {
                        pkg.SetText(text);
                        Clipboard.SetContent(pkg);
                        Clipboard.Flush();
                        RemoteClipboardApplied?.Invoke(this, "Text synced from Mac");
                    }
                }
            }
            catch (Exception ex)
            {
                Win32InteropHelper.Log($"ClipboardSyncService ApplyRemote error: {ex.Message}");
            }
            finally
            {
                tcs.TrySetResult();
            }
        });

        if (!enqueued) tcs.TrySetResult();
        return tcs.Task;
    }

    private async void OnLocalClipboardChanged(object? sender, object e)
    {
        string peerUrl;
        string secret;
        bool enabled;
        lock (_sync)
        {
            enabled = Enabled;
            peerUrl = PeerUrl;
            secret = SharedSecret;
        }
        if (!enabled || string.IsNullOrEmpty(peerUrl) || string.IsNullOrEmpty(secret)) return;

        try
        {
            var view = Clipboard.GetContent();
            if (view is null) return;

            // Respect OS & password manager privacy flags (1Password, etc.)
            if (view.Contains(ExcludeFromMonitorFormat)) return;
            if (view.Contains(CanIncludeInHistoryFormat))
            {
                try
                {
                    object? flag = await view.GetDataAsync(CanIncludeInHistoryFormat);
                    if (flag is int i && i == 0) return;
                    if (flag is uint u && u == 0) return;
                    if (flag is bool b && !b) return;
                }
                catch { }
            }

            string? clipType = null;
            byte[]? payload = null;

            if (view.Contains(StandardDataFormats.Text))
            {
                string txt = await view.GetTextAsync();
                if (!string.IsNullOrEmpty(txt))
                {
                    clipType = "text/plain";
                    payload = Encoding.UTF8.GetBytes(txt);
                }
            }
            else if (view.Contains(StandardDataFormats.Bitmap))
            {
                var bmpRef = await view.GetBitmapAsync();
                if (bmpRef is not null)
                {
                    using var stream = await bmpRef.OpenReadAsync();
                    var decoder = await BitmapDecoder.CreateAsync(stream);
                    using var softwareBitmap = await decoder.GetSoftwareBitmapAsync();
                    using var pngStream = new InMemoryRandomAccessStream();
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, pngStream);
                    encoder.SetSoftwareBitmap(softwareBitmap);
                    await encoder.FlushAsync();
                    pngStream.Seek(0);
                    if (pngStream.Size <= MaxPayloadBytes)
                    {
                        byte[] bytes = new byte[pngStream.Size];
                        using var reader = new DataReader(pngStream.GetInputStreamAt(0));
                        await reader.LoadAsync((uint)pngStream.Size);
                        reader.ReadBytes(bytes);
                        clipType = "image/png";
                        payload = bytes;
                    }
                }
            }

            if (clipType is null || payload is null || payload.Length == 0 || payload.Length > MaxPayloadBytes) return;

            string hash = ComputePayloadHash(payload);
            lock (_sync)
            {
                // Suppress echo loop if this exact payload just arrived from Mac
                if (hash == _lastRemoteHash && (DateTimeOffset.UtcNow - _lastRemoteAt).TotalSeconds < 12)
                {
                    return;
                }
                if (hash == _lastPushedHash) return;
            }

            string ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            string sig = ComputeHmacSignature(secret, ts, payload);

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{peerUrl}/clip")
            {
                Content = new ByteArrayContent(payload)
            };
            req.Headers.TryAddWithoutValidation("X-Nectar-Ts", ts);
            req.Headers.TryAddWithoutValidation("X-Nectar-Sig", sig);
            req.Headers.TryAddWithoutValidation("X-Nectar-Type", clipType);
            req.Headers.TryAddWithoutValidation("X-Nectar-Hash", hash);

            using var resp = await Http.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                lock (_sync) _lastPushedHash = hash;
            }
            else
            {
                Win32InteropHelper.Log($"ClipboardSyncService push returned HTTP {(int)resp.StatusCode}");
            }
        }
        catch { }
    }

    private void LoadSecretFromDpapi()
    {
        try
        {
            if (!File.Exists(SecretFilePath)) return;
            string protectedB64 = File.ReadAllText(SecretFilePath, Encoding.UTF8).Trim();
            string? plain = Win32InteropHelper.UnprotectSecret(protectedB64);
            if (!string.IsNullOrEmpty(plain))
            {
                lock (_sync)
                {
                    SharedSecret = plain;
                }
            }
        }
        catch { }
    }

    private static void SaveSecretToDpapi(string secret)
    {
        try
        {
            string? dir = Path.GetDirectoryName(SecretFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (string.IsNullOrEmpty(secret))
            {
                if (File.Exists(SecretFilePath)) File.Delete(SecretFilePath);
                return;
            }
            string? protectedB64 = Win32InteropHelper.ProtectSecret(secret);
            if (!string.IsNullOrEmpty(protectedB64))
            {
                File.WriteAllText(SecretFilePath, protectedB64, Encoding.UTF8);
            }
        }
        catch { }
    }

    private void SetStatus(string status)
    {
        StatusMessage = status;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        StopListener();
        if (_clipboardHooked)
        {
            try { Clipboard.ContentChanged -= OnLocalClipboardChanged; } catch { }
            _clipboardHooked = false;
        }
    }
}
